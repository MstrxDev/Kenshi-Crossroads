// Kenshi: Crossroads C11 assignment 4. GPL-3.0-or-later. Compiled into the unmodified MeitouClient game project at build time.
// The multiplayer session as the player lives it (docs/c11-session-lifecycle.md).
//   - One connection at a time (the control and the state channel), with a heartbeat both ways (PlayWire.PingKind): a lost connection is noticed
//     within the heartbeat silence even when the network stack is never told (a cable pulled, a laptop asleep, a router gone).
//   - A lost connection does not end the session. The world stays on screen, gated and frozen: nothing local takes the host's place and orders are
//     refused. The client reconnects on its own; the host's committed checkpoint is loaded again through the game's own load path after the same
//     verification as a join, and only if it does not go behind the durable facts this game already holds (ReplicaLineage.CheckRejoin).
//   - Leaving on purpose (Disconnect to the main menu, Exit to desktop) tells the host (`leave`): the seat is free at once and the character stays in
//     the world under the world's rules.
//   - From the main menu the player rejoins the last world, or joins another from an invitation file, without restarting the game.
// The client still establishes no gameplay outcome: every join, rejoin and reconnect takes the host's committed checkpoint, then the host's frames.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Simulation;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    /// <summary>The session's connection as the player sees it.</summary>
    enum LinkState { Frontend, Joining, Connected, Lost, Leaving }

    /// <summary>
    /// A Crossroads invitation: the kit's <c>crossroads-lan-invitation-1</c> file, or the launcher's environment. Where the host is, which seat it
    /// gives, and (from a file) the host's base game data, which this PC must have too.
    /// </summary>
    sealed record Invitation(string[] Hosts, int Port, string Seat, string Code, Guid World, string Kit, string? File, (string File, long Bytes, string Sha256)[] KenshiData,
        DateTime? Created)
    {
        public string Label => (World == Guid.Empty ? "the shared world" : "world " + World.ToString()[..8]) + ", Player " + Seat;
        public string Where => string.Join(" or ", Hosts) + ":" + Port;
        public bool SameSeat(Invitation other) => other.Seat == Seat && other.Code == Code && (other.World == World || other.World == Guid.Empty || World == Guid.Empty);
    }

    /// <summary>One connection to the host: both channels, when the host was last heard, when it was last pinged.</summary>
    sealed class Connection(int number, TcpClient control, TcpClient stream, string address)
    {
        public readonly int Number = number;
        public readonly TcpClient Control = control, Stream = stream;
        public readonly string Address = address;
        long heard = Stopwatch.GetTimestamp(), pinged = Stopwatch.GetTimestamp();
        int closed;
        public bool Closed => Volatile.Read(ref closed) != 0;
        public void Heard() => Volatile.Write(ref heard, Stopwatch.GetTimestamp());
        public double Silent => Stopwatch.GetElapsedTime(Volatile.Read(ref heard)).TotalSeconds;
        public bool PingDue()
        {
            if (Stopwatch.GetElapsedTime(Volatile.Read(ref pinged)).TotalSeconds < PlayWire.PingSeconds) return false;
            Volatile.Write(ref pinged, Stopwatch.GetTimestamp());
            return true;
        }
        /// <summary>Closes both channels; true for the call that closed them.</summary>
        public bool Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return false;
            try { Control.Dispose(); } catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
            try { Stream.Dispose(); } catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
            // C11 A7, test-only (GSL6): a pause after the channels are closed, before the caller goes on, so the readers they wake run first. With the
            // cause recorded before the close (ConnectionEnded) it changes nothing; with the close first, a reader's "reset" would always win.
            if (TestCloseDelayMs > 0) Thread.Sleep(TestCloseDelayMs);
            return true;
        }
    }

    /// <summary>Test-only: CROSSROADS_TEST_CLOSE_DELAY_MS (see Connection.Close); 0 in every game.</summary>
    static readonly int TestCloseDelayMs = int.TryParse(Environment.GetEnvironmentVariable("CROSSROADS_TEST_CLOSE_DELAY_MS"), out int ms) ? Math.Clamp(ms, 0, 2000) : 0;

    /// <summary>A completed handshake: the connection, the host's answer, and its committed checkpoint, verified against what the host stated.</summary>
    sealed record Handshake(Connection Connection, Response Joined, QualificationRecovered Recovered, DurableFact[] Receipts, double VerifyMs);

    const string InvitationFormat = "crossroads-lan-invitation-1", SessionFormat = "crossroads-session-1", SessionFile = "crossroads-session.json";
    const double ConnectSeconds = 5, AnswerSeconds = 15, CheckpointSeconds = 90, ReconnectMinutes = 5, SeatWaitSeconds = 30;
    /// <summary>Frames held at most between ticks (3 s). The tick plays out at most MaxBuffered of them; beyond this, the oldest are dropped on arrival.</summary>
    const int MaxQueuedFrames = 90;

    /// <summary>This game is a Crossroads client (CROSSROADS_CLIENT_DIR is set): the module's patches are in place, joined or not.</summary>
    static bool active;
    static volatile LinkState link = LinkState.Frontend;
    static Connection? connection;            // under Gate: the connection the session uses now
    static Invitation? invitation;            // what the current or last session joined with
    static string? linkReason, linkDetail;    // why the session is not connected, as a code and in plain words
    static string? linkStatus;                // what the reconnection is waiting for (unreachable, seat-taken)
    static bool joinedOnce, reconnecting, disengagePending;
    static int connectionCount, reconnectAttempts, joinsThisProcess;
    static long lostAt, queueDropped;
    static string profileDir = "";
    static readonly ManualResetEventSlim LeftAnswer = new(false);
    static Thread? keepAlive;
    /// <summary>Work for the game thread (message boxes, the main menu), taken once per drawn frame.</summary>
    static readonly ConcurrentQueue<Action<Meitou.Game.PlayerInterface>> UiActions = new();

    static bool Connected => link == LinkState.Connected;

    #region Join

    /// <summary>The launcher's invitation (CROSSROADS_HOST, CROSSROADS_INVITE, CROSSROADS_SEAT); the world is learnt from the host.</summary>
    static Invitation FromEnvironment(string host)
    {
        int colon = host.LastIndexOf(':');
        string file = Environment.GetEnvironmentVariable("CROSSROADS_INVITATION_FILE") ?? "";
        // The launcher has checked the file it names; read it again only for its world (and the other addresses it lists).
        Invitation? read = null;
        if (file.Length > 0) try { read = ReadInvitation(file); } catch (Exception e) when (e is IOException or JsonException or JoinRefused or UnauthorizedAccessException or InvalidOperationException) { }
        string address = host[..colon];
        return new Invitation(read is null ? [address] : [address, .. read.Hosts.Where(h => h != address)], int.Parse(host[(colon + 1)..]),
            Environment.GetEnvironmentVariable("CROSSROADS_SEAT") is { Length: > 0 } seat ? seat : "A", Environment.GetEnvironmentVariable("CROSSROADS_INVITE") ?? "",
            read?.World ?? Guid.Empty, BuildIdentity.Current, file.Length > 0 ? file : null, [], read?.Created);
    }

    /// <summary>
    /// The launcher's join, inside the module initializer, before the game opens its window: the verified checkpoint is written as the save folder the
    /// game was told to load (--load).
    /// </summary>
    static void Join(Invitation inv, string saveFolder)
    {
        var h = Shake(inv);
        var st = h.Joined.State!;
        var watch = Stopwatch.StartNew();
        if (Directory.Exists(saveFolder)) Directory.Delete(saveFolder, true);
        h.Recovered.Save.Write(saveFolder);
        lock (Gate)
        {
            session = h.Joined.Session; state = st; worldId = st.World; seatName = inv.Seat;
            ownNumber = QualificationPerson.Parse(session!.Person)?.Number ?? throw new IOException("Seat has no person");
            lineage = new ReplicaLineage(worldId, st.Execution, st.Revision, h.Receipts); joinedOnce = true;
            invitation = inv with { World = st.World }; connection = h.Connection; link = LinkState.Connected; joinsThisProcess++;
        }
        Log(new { k = "joined", utc = DateTime.UtcNow, via = "launcher", session = session!.Id, seat = session.Player, person = session.Person, character = session.Character ?? "Live", format = h.Recovered.Checkpoint.Version,
            world = worldId, execution = st.Execution, revision = st.Revision, digest = st.Digest, receipts = h.Receipts.Length, characters = h.Recovered.Save.Characters.Count(), saveFolder,
            connection = h.Connection.Number, address = h.Connection.Address, verifyMs = Math.Round(h.VerifyMs, 1), writeMs = Math.Round(watch.Elapsed.TotalMilliseconds, 1) });
        Notice($"Crossroads: joined at durable revision {st.Revision}");
        // C11 A3: a seat without a living character joins to watch.
        Seats(st.Seats);
        OwnCharacter(session.Character, null, "joined");
        SaveSession("joined");
        Attach(h.Connection);
    }

    /// <summary>
    /// Connects to the invitation's host (each address in turn while none answers), says hello with the seat's invitation, and takes the committed
    /// checkpoint: container checksum and invariants, digest, revision and receipt chain must be what the host stated. Synchronous: it also runs in
    /// the module initializer, where a pool thread entering this assembly would wait for it to finish.
    /// </summary>
    static Handshake Shake(Invitation inv)
    {
        Exception? last = null;
        foreach (string address in inv.Hosts)
        {
            TcpClient? control = null, stream = null;
            bool answered = false;
            try
            {
                control = Dial(address, inv.Port);
                // C11 A6: the hello states this game's build and authoritative game data; the host refuses either if it is not its own.
                var hello = new Request(Wire.Version, "hello", Guid.NewGuid(), Player: inv.Seat, JoinCode: inv.Code, Build: BuildIdentity.Current, Data: ClientDataIdentity());
                control.ReceiveTimeout = (int)(AnswerSeconds * 1000);
                control.GetStream().Write(System.Text.Encoding.UTF8.GetBytes(Wire.Encode(hello) + (char)10));
                var joined = Wire.Decode<Response>(ReadLineNow(control.GetStream()));
                answered = true;
                if (joined.Status == GameDataIdentity.BuildMismatchStatus)
                    throw new JoinRefused("version", $"This game is Crossroads build {BuildIdentity.Current}, the host runs build {BuildIdentity.Stated(joined.Detail)}");
                if (joined.Status == GameDataIdentity.MismatchStatus)
                    throw new JoinRefused("kenshi-data", "The host refused this game's Kenshi game data: " + (joined.Detail ?? "it differs from the host's"));
                if (joined.Status != "Current" || joined.Session is null || joined.State is null)
                    throw new JoinRefused(joined.Status switch { "JoinDenied" => "invitation", "PlayerAlreadyConnected" => "seat-taken", "UnsupportedVersion" => "version", _ => "other" },
                        "Join refused: " + joined.Status);
                // C11 assignment 2: a client joins only a host of its own build (a kit's id, or "dev" for workspace builds).
                string hostBuild = BuildIdentity.Stated(joined.Detail);
                if (hostBuild != BuildIdentity.Current)
                    throw new JoinRefused("version", $"This game is Crossroads build {BuildIdentity.Current}, the host runs build {hostBuild}");
                if (inv.World != Guid.Empty && joined.State.World != inv.World)
                    throw new JoinRefused("world", $"The host at {address} runs another world ({joined.State.World.ToString()[..8]}) than this invitation's ({inv.World.ToString()[..8]})");
                stream = Dial(address, inv.Port + 1);
                stream.ReceiveTimeout = (int)(CheckpointSeconds * 1000);
                stream.GetStream().Write(joined.Session.Id.ToByteArray());
                var first = PlayWire.Read(stream.GetStream()) ?? throw new IOException("No checkpoint from the host");
                if (first.Type != PlayWire.CheckpointMessage) throw new IOException("Expected the committed checkpoint first");
                // Verify what was given before the game sees it: container checksum and invariants, digest, revision and the receipt chain.
                var watch = Stopwatch.StartNew();
                var recovered = Decode(first.Payload, joined.State.World);
                var receipts = Facts(recovered.Checkpoint.Receipts);
                if (recovered.Digest != joined.State.Digest || recovered.Checkpoint.Revision != joined.State.Revision || !receipts.SequenceEqual(Facts(joined.State.Receipts)))
                    throw new JoinRefused("checkpoint", "The checkpoint does not match the host's stated digest, revision or receipt chain");
                control.ReceiveTimeout = 0; stream.ReceiveTimeout = 0;
                return new(new Connection(Interlocked.Increment(ref connectionCount), control, stream, address), joined, recovered, receipts, watch.Elapsed.TotalMilliseconds);
            }
            catch (Exception e) when (e is SocketException or IOException or JoinRefused or JsonException or InvalidDataException)
            {
                control?.Dispose(); stream?.Dispose();
                // The host answered: its answer stands, no other address is asked.
                if (e is JoinRefused) throw;
                if (answered) { Log(new { k = "join-error", error = e.Message }); throw new JoinRefused("other", "The connection to the host failed during the join: " + PlainError.Of(e)); }
                last = e;
            }
        }
        throw new JoinRefused("unreachable", $"The host could not be reached at {inv.Where}" + (last is null ? "" : " (" + last.Message + ")"));
    }

    static TcpClient Dial(string address, int port)
    {
        var client = new TcpClient();
        try
        {
            var pending = client.BeginConnect(address, port, null, null);
            if (!pending.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(ConnectSeconds))) throw new SocketException((int)SocketError.TimedOut);
            client.EndConnect(pending);
            client.NoDelay = true;
            // The operating system's keepalive as well, behind the heartbeat.
            try { Wire.EnableLanKeepAlive(client.Client); } catch (SocketException) { }
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    /// <summary>The connection's two readers, and the heartbeat (one for the whole game).</summary>
    static void Attach(Connection c)
    {
        new Thread(() => ReadFrames(c)) { IsBackground = true, Name = "crossroads-frames-" + c.Number }.Start();
        new Thread(() => ReadControl(c)) { IsBackground = true, Name = "crossroads-control-" + c.Number }.Start();
        if (Interlocked.CompareExchange(ref keepAlive, new Thread(KeepAlive) { IsBackground = true, Name = "crossroads-keepalive" }, null) is null) keepAlive!.Start();
    }

    static bool Current(Connection c) { lock (Gate) return ReferenceEquals(connection, c); }

    /// <summary>
    /// A join or reconnection made from inside the game (on a worker): the session takes the new connection, and the checkpoint is loaded through the
    /// game's own load path by the same steps as a rollback's resync (ReplicaResync.cs), then verified before anything is applied. A rejoin of the
    /// world this game was in must not go behind the durable facts it holds. False when the session did not take it (refused, or the player left or
    /// cancelled meanwhile; the connection is closed then).
    /// </summary>
    static bool HandOver(Handshake h, Invitation inv, string via)
    {
        var st = h.Joined.State!; long revision = h.Recovered.Checkpoint.Revision;
        string? refusal = null; bool rejoin = false;
        lock (Gate)
        {
            bool wanted = via == "reconnect" ? link == LinkState.Lost : link == LinkState.Joining;
            if (!wanted) { h.Connection.Close(); return false; }
            rejoin = joinedOnce && lineage.World == st.World;
            if (rejoin) refusal = lineage.CheckRejoin(st.World, st.Execution, revision, h.Receipts);
            if (refusal is null)
            {
                lineage = rejoin ? lineage.Rejoined(st.Execution, revision, h.Receipts) : ReplicaLineage.Joining(st.World, st.Execution, revision, h.Receipts);
                joinedOnce = true; haltShown = false; joinsThisProcess++;
                session = h.Joined.Session; state = st; worldId = st.World; seatName = inv.Seat;
                ownNumber = QualificationPerson.Parse(session!.Person)?.Number ?? 0;
                invitation = inv with { World = st.World };
                connection = h.Connection; link = LinkState.Connected; linkReason = null; linkDetail = null; linkStatus = null;
                PendingOperations.Clear();
                // The hello's state is the host's statement of its durable state; the resync steps compare the checkpoint with it once more.
                resync = new Resync(new ResyncNotice(st.Execution, revision, 0, []), ++resyncs) { Recovered = h.Recovered, Kind = via, Stated = st };
                ownCharacter = "Live"; ownCharacterDetail = null; Volatile.Write(ref spectatorEpoch, 0);
                engaged = true; disengagePending = false;
            }
            else { link = via == "reconnect" ? LinkState.Lost : LinkState.Frontend; linkReason = "rollback"; linkDetail = refusal; }
        }
        if (refusal is not null)
        {
            h.Connection.Close();
            Log(new { k = "rejoin-refused", via, refusal, world = st.World, execution = st.Execution, revision, held = lineage.DurableRevision });
            SessionNotice("Crossroads: " + refusal);
            return false;
        }
        while (Frames.TryDequeue(out _)) { }
        while (Descriptions.TryDequeue(out _)) { }
        lock (OtherSeats) OtherSeats.Clear();
        Log(new { k = "joined", utc = DateTime.UtcNow, via, rejoin, session = session!.Id, seat = session.Player, person = session.Person, character = session.Character ?? "Live", format = h.Recovered.Checkpoint.Version,
            world = worldId, execution = st.Execution, revision = st.Revision, digest = st.Digest, receipts = h.Receipts.Length, characters = h.Recovered.Save.Characters.Count(),
            connection = h.Connection.Number, address = h.Connection.Address, verifyMs = Math.Round(h.VerifyMs, 1), attempts = reconnectAttempts });
        Seats(st.Seats);
        OwnCharacter(session.Character, null, via);
        SaveSession("joined");
        Attach(h.Connection);
        SessionNotice(via == "reconnect" ? $"Crossroads: reconnected. Loading the host's committed revision {revision}..." : $"Crossroads: joined {inv.Label}. Loading revision {revision}...");
        return true;
    }

    #endregion

    #region Channels

    static void ReadFrames(Connection c)
    {
        string reason = "closed";
        try
        {
            while (PlayWire.Read(c.Stream.GetStream()) is { } message)
            {
                c.Heard();
                if (!Current(c)) break;
                if (message.Type == PlayWire.FrameMessage)
                {
                    // Decoding refuses anything that is not a frame of this format. Whether it may be applied is decided on the tick, in order.
                    if (lineage.Phase == ReplicaPhase.Halted) continue;
                    Frames.Enqueue(PlayFrame.Decode(message.Payload));
                    // C11 A4: while nothing plays the frames out (a loading screen), the oldest go: the newest state wins, memory stays bounded.
                    while (Frames.Count > MaxQueuedFrames && Frames.TryDequeue(out _)) Interlocked.Increment(ref queueDropped);
                }
                else if (message.Type == PlayWire.DescriptionMessage)
                {
                    // C11: a body the tick asked for. Whether it is made is decided on the tick, against the frame applied then.
                    if (lineage.Phase != ReplicaPhase.Halted && Descriptions.Count < 512) Descriptions.Enqueue(PersonDescription.Decode(message.Payload));
                }
                // C11 A3: body states and loose-item lists; applied on the tick, against the frame applied then.
                else if (message.Type == PlayWire.BodyStateMessage) { if (lineage.Phase != ReplicaPhase.Halted && BodyStates.Count < 512) BodyStates.Enqueue(BodyState.Decode(message.Payload)); }
                else if (message.Type == PlayWire.GroundMessage) { if (lineage.Phase != ReplicaPhase.Halted && GroundLists.Count < 8) GroundLists.Enqueue(GroundList.Decode(message.Payload)); }
                else if (message.Type == PlayWire.ResyncMessage) BeginResync(ResyncNotice.Decode(message.Payload));
                else if (message.Type == PlayWire.CheckpointMessage) Halt("the host sent a checkpoint without saying which execution it belongs to");
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { reason = "reset"; }
        Log(new { k = "stream-closed", connection = c.Number, reason, closedHere = c.Closed });
        ConnectionEnded(c, reason, null);
    }

    static void ReadControl(Connection c)
    {
        string reason = "closed"; string? detail = null;
        try
        {
            while (Wire.ReadLine(c.Control.GetStream()).GetAwaiter().GetResult() is { } line)
            {
                c.Heard();
                var response = Wire.Decode<Response>(line);
                if (response.Kind == PlayWire.PongKind) continue;
                if (response.Kind == "result" && response.Status == PlayWire.LeftStatus) { LeftAnswer.Set(); continue; }
                if (response.Kind == PlayWire.ClosingKind)
                {
                    // C11 A4: the host is shutting down on purpose: said in plain words, not as a lost connection.
                    reason = "host-closed"; detail = response.Detail;
                    Log(new { k = "host-closing", connection = c.Number, detail });
                    break;
                }
                if (!Current(c)) break;
                string? contradiction = null;
                lock (Gate)
                {
                    if (response.State is not null) state = response.State;
                    bool provisional = PlayWire.Provisional(response.Kind);
                    if (!provisional) PendingOperations.Remove(response.RequestId);
                    // Durable facts are taken only from final answers. A provisional admission or arrival acknowledges nothing.
                    if (!provisional && response.State is { } stated)
                        contradiction = lineage.Acknowledge(stated.Revision, Facts(stated.Receipts));
                }
                Log(new { k = "host", kind = response.Kind, status = response.Status, request = response.RequestId, revision = response.State?.Revision, execution = response.State?.Execution,
                    receipt = response.Receipt?.Operation, receiptRevision = response.Receipt?.Revision, detail = response.Detail, ht = appliedHostTick });
                if (contradiction is not null) { Halt(contradiction); continue; }
                // C11 A3: every state lists the seats: this seat's character, and the other player's.
                Seats(response.State?.Seats);
                if (response.State?.Seats?.FirstOrDefault(x => x.Player == seatName) is { } mine)
                    OwnCharacter(mine.Character, response.Kind == PlayWire.SeatKind ? response.Detail : null, response.Kind);
                if (response.Kind == PlayWire.SeatKind) continue;
                if (response.Kind == PlayWire.AdmittedKind) Notice($"Order admitted (provisional). Durable revision {response.State?.Revision}, live tick {appliedHostTick}");
                else if (response.Kind == PlayWire.ArrivedKind) Notice("Arrived (provisional): waiting for the other player's movement before the joint commit");
                else if (response.Kind == "accepted" && response.Receipt is { } other && other.Person != session!.Person) Notice($"The other player's move was committed at durable revision {other.Revision}");
                else if (response.Kind == "result" && response.Receipt is { } receipt && response.Status is "Accepted" or "RecoveredAccepted")
                    Notice($"{response.Status}: committed at durable revision {receipt.Revision}");
                else if (response.Kind == "result") Notice($"Order {response.Status}" + (response.Detail is { } d ? ": " + d : ""));
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or JsonException) { reason = "reset"; }
        ConnectionEnded(c, reason, detail);
    }

    /// <summary>A request on the session's control channel; an IOException when there is no connection.</summary>
    static void Send(Request request)
    {
        Connection? c; lock (Gate) c = connection;
        if (c is null || c.Closed) throw new IOException("not connected to the host");
        SendOn(c, request);
    }

    static void SendOn(Connection c, Request request)
    {
        lock (c.Control) Wire.WriteLine(c.Control.GetStream(), Wire.Encode(request)).GetAwaiter().GetResult();
    }

    /// <summary>A read-only request on the session's state channel (bodies, body states, the ground list); dropped when not connected.</summary>
    static void SendState(byte type, byte[] payload)
    {
        Connection? c; lock (Gate) c = connection;
        if (c is null || c.Closed) return;
        try { lock (c.Stream) PlayWire.Write(c.Stream.GetStream(), type, payload); }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>The heartbeat: a ping every PingSeconds on the session's connection; silence beyond the limit ends it.</summary>
    static void KeepAlive()
    {
        double silence = PlayWire.Silence();
        while (true)
        {
            Thread.Sleep(250);
            Connection? c; Guid id;
            lock (Gate) { c = connection; id = session?.Id ?? Guid.Empty; }
            if (c is null || c.Closed || id == Guid.Empty) continue;
            if (c.Silent > silence) { ConnectionEnded(c, "silent", $"nothing was heard from the host for {silence:0} seconds"); continue; }
            if (!c.PingDue()) continue;
            try { SendOn(c, new Request(Wire.Version, PlayWire.PingKind, Guid.NewGuid(), Session: id)); }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { ConnectionEnded(c, "reset", null); }
        }
    }

    #endregion

    #region Loss and reconnection

    /// <summary>
    /// A connection ended: closed by the host, reset, silent, or the host shut down. If it was the session's, the session is now Lost: the world stays
    /// on screen, gated, orders are refused, and the client reconnects on its own (unless the view was halted on a contradiction).
    /// </summary>
    static void ConnectionEnded(Connection c, string reason, string? detail)
    {
        // C11 A7: the cause is recorded before the channels are closed. Closing them first woke the readers, whose exceptions ("reset") could reach
        // the record ahead of the cause that closed them: the heartbeat's silence, so a silent network loss was reported to the player and saved as
        // a reset (GSL6, run 20261127-072720: reason "reset" at 10.1 s of silence, the stream reader's row "closedHere"). A reader that fails because
        // the channels were closed here now finds the connection ended already: a consequence, never the cause.
        bool cause;
        lock (Gate)
        {
            cause = ReferenceEquals(connection, c) && link == LinkState.Connected;   // not an old connection, nor one the player closed on purpose
            if (ReferenceEquals(connection, c)) connection = null;
            if (cause)
            {
                link = LinkState.Lost; linkReason = reason; linkDetail = detail; linkStatus = null; lostAt = Stopwatch.GetTimestamp();
                InvalidateCommands("connection-lost");
                resync = null;   // a reload in progress is abandoned: reconnecting brings the committed checkpoint again
            }
        }
        c.Close();
        if (!cause) return;
        while (Frames.TryDequeue(out _)) { }
        Log(new { k = "connection-lost", utc = DateTime.UtcNow, reason, detail, connection = c.Number, silentSeconds = Math.Round(c.Silent, 1), ht = appliedHostTick, revision = lineage.Revision,
            durable = lineage.DurableRevision, phase = lineage.Phase.ToString() });
        SessionNotice(LinkText());
        SaveSession(reason);
        if (lineage.Phase != ReplicaPhase.Halted) StartReconnecting();
    }

    static void StartReconnecting()
    {
        lock (Gate)
        {
            if (reconnecting || link != LinkState.Lost || invitation is null) return;
            reconnecting = true; reconnectAttempts = 0; linkStatus = null;
        }
        new Thread(ReconnectLoop) { IsBackground = true, Name = "crossroads-reconnect" }.Start();
    }

    /// <summary>
    /// Reconnects with the session's invitation until it works, the host refuses for good, or ReconnectMinutes pass (then the Esc menu's RECONNECT
    /// starts again). A seat still held by the old connection is freed by the host's heartbeat; until then the host answers PlayerAlreadyConnected.
    /// </summary>
    static void ReconnectLoop()
    {
        var started = Stopwatch.StartNew();
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                Thread.Sleep(TimeSpan.FromSeconds(attempt <= 2 ? 1 : Math.Min(5, attempt - 1)));
                Invitation? inv;
                lock (Gate) { if (link != LinkState.Lost) return; inv = invitation; reconnectAttempts = attempt; }
                if (inv is null) return;
                if (started.Elapsed.TotalMinutes > ReconnectMinutes)
                {
                    lock (Gate) linkStatus = "gave-up";
                    Log(new { k = "reconnect-stopped", attempts = attempt - 1, minutes = ReconnectMinutes });
                    SessionNotice(LinkText());
                    return;
                }
                try
                {
                    var h = Shake(inv);
                    HandOver(h, inv, "reconnect");
                    return;
                }
                catch (JoinRefused r) when (r.Reason is "unreachable" or "seat-taken" or "other" or "checkpoint")
                {
                    lock (Gate) linkStatus = r.Reason;
                    if (attempt <= 3 || attempt % 10 == 0) Log(new { k = "reconnect-failed", attempt, reason = r.Reason, message = r.Message });
                }
                catch (JoinRefused r)
                {
                    lock (Gate) { if (link != LinkState.Lost) return; linkReason = "refused"; linkStatus = r.Reason; linkDetail = Plain(r.Reason, r.Message, inv); }
                    Log(new { k = "reconnect-refused", attempt, reason = r.Reason, message = r.Message });
                    SessionNotice(LinkText());
                    return;
                }
            }
        }
        finally { lock (Gate) reconnecting = false; }
    }

    /// <summary>The Esc menu's RECONNECT: after the automatic attempts stopped, a refusal, or a halted view.</summary>
    static void ReconnectNow()
    {
        lock (Gate)
        {
            if (link is LinkState.Connected && lineage.Phase != ReplicaPhase.Halted) return;
            if (link is LinkState.Connected) { connection?.Close(); connection = null; }
            if (link is not (LinkState.Lost or LinkState.Connected)) return;
            link = LinkState.Lost; linkStatus = null;
            if (linkReason is null or "refused") linkReason = "player";
        }
        Log(new { k = "reconnect-requested", phase = lineage.Phase.ToString() });
        StartReconnecting();
    }

    #endregion

    #region Leaving

    /// <summary>
    /// The player leaves on purpose: the host is told (`leave`), so the seat is free at once; the character stays in the world. Then the main menu
    /// (the replica world stays gated until the game has replaced it) or the end of the game. Game thread.
    /// </summary>
    static void Leave(string then)
    {
        Connection? c; Guid id;
        lock (Gate)
        {
            c = connection; connection = null; id = session?.Id ?? Guid.Empty;
            link = LinkState.Leaving; linkReason = "left"; linkDetail = null; linkStatus = null; resync = null; disengagePending = true;
            InvalidateCommands("left");
        }
        while (Frames.TryDequeue(out _)) { }
        Log(new { k = "leaving", utc = DateTime.UtcNow, then, connection = c?.Number, revision = lineage.Revision });
        SaveSession("left");
        void Tell()
        {
            bool told = false;
            if (c is not null && id != Guid.Empty)
            {
                LeftAnswer.Reset();
                try { SendOn(c, new Request(Wire.Version, PlayWire.LeaveKind, Guid.NewGuid(), Session: id)); told = LeftAnswer.Wait(TimeSpan.FromSeconds(2)); }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
                c.Close();
            }
            Log(new { k = "left", then, connection = c?.Number, acknowledged = told });
        }
        if (then == "exit") Tell();
        else new Thread(Tell) { IsBackground = true, Name = "crossroads-leave" }.Start();
        lock (Gate) link = LinkState.Frontend;
    }

    /// <summary>The process is ending (the window closed): the host is told, without waiting long.</summary>
    static void LeaveOnExit()
    {
        Connection? c; Guid id;
        lock (Gate) { c = connection; connection = null; id = session?.Id ?? Guid.Empty; }
        if (c is null || id == Guid.Empty) return;
        try { SendOn(c, new Request(Wire.Version, PlayWire.LeaveKind, Guid.NewGuid(), Session: id)); LeftAnswer.Wait(TimeSpan.FromMilliseconds(500)); }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        c.Close();
    }

    #endregion

    #region Joining from the main menu

    /// <summary>A join from the title (REJOIN or JOIN WORLD): connects on a worker; the title says what happens. Game thread.</summary>
    static void BeginJoin(Invitation inv, string via)
    {
        lock (Gate)
        {
            if (link is LinkState.Joining or LinkState.Connected or LinkState.Leaving) return;
            link = LinkState.Joining; linkReason = null; linkDetail = null; linkStatus = null;
        }
        menuStatus = null;   // C11 A5: the menu's last status (a host starting, say) is about what led here
        Log(new { k = "join-requested", utc = DateTime.UtcNow, via, world = inv.World, seat = inv.Seat, hosts = inv.Hosts, port = inv.Port, file = inv.File });
        UiActions.Enqueue(p => ShowJoining(p, inv, "Connecting to the host at " + inv.Where + "..."));
        new Thread(() => JoinWorker(inv, via)) { IsBackground = true, Name = "crossroads-join" }.Start();
    }

    static void JoinWorker(Invitation inv, string via)
    {
        var started = Stopwatch.StartNew();
        try
        {
            string[] differences = KenshiDifferences(inv);
            if (differences.Length > 0)
                throw new JoinRefused("kenshi-data", "This PC's Kenshi game data is not the same as the host's: " + string.Join("; ", differences));
            while (true)
            {
                lock (Gate) if (link != LinkState.Joining) return;   // cancelled
                try
                {
                    var h = Shake(inv);
                    if (HandOver(h, inv, via)) UiActions.Enqueue(CloseJoining);
                    else
                    {
                        string? why; lock (Gate) why = linkReason == "rollback" ? linkDetail : null;
                        if (why is not null) UiActions.Enqueue(p => { CloseJoining(p); p.MessageBox("COULD NOT JOIN", "The host's world is older than the one this game was in: " + why); });
                    }
                    return;
                }
                catch (JoinRefused r) when (r.Reason == "seat-taken" && started.Elapsed.TotalSeconds < SeatWaitSeconds)
                {
                    // After a lost connection the host holds the seat until its heartbeat frees it.
                    UiActions.Enqueue(p => ShowJoining(p, inv, "Waiting for the host to free your seat (your last connection ended without saying goodbye)..."));
                    Thread.Sleep(2000);
                }
            }
        }
        catch (JoinRefused r)
        {
            string text = Plain(r.Reason, r.Message, inv);
            lock (Gate) { if (link != LinkState.Joining) return; link = LinkState.Frontend; linkReason = r.Reason; linkDetail = text; }
            Log(new { k = "join-refused", via, reason = r.Reason, message = r.Message });
            UiActions.Enqueue(p => { CloseJoining(p); p.MessageBox("COULD NOT JOIN", text); });
        }
    }

    /// <summary>The refusal in plain words: what happened and what to do.</summary>
    static string Plain(string reason, string message, Invitation inv) => reason switch
    {
        "unreachable" => $"The host could not be reached at {inv.Where}. Check that the host's world is running and that both PCs are on the same network, then try again.",
        "invitation" => $"The host did not accept this invitation for Player {inv.Seat}. The world may have been made again since: ask the host for a new invitation.",
        "seat-taken" => $"Player {inv.Seat} is already connected to this world. Close the other game window for this player, or wait a few seconds and try again.",
        "version" => message + ". Use the same Crossroads kit as the host.",
        "world" => message + ". Ask the host for a new invitation.",
        "checkpoint" => "The world the host sent did not pass verification, so it was not loaded. Try again.",
        "kenshi-data" => message + ". Both PCs need the same Kenshi version with unmodified base game files.",
        "rollback" => message,
        _ => message,
    };

    #endregion

    #region Invitations and the last world

    /// <summary>Reads and checks an invitation file by the kit's rules (Read-InvitationFile in Crossroads.Kit.psm1).</summary>
    static Invitation ReadInvitation(string file)
    {
        if (new FileInfo(file).Length > InvitationCode.MaxChars) throw new JoinRefused("invitation-file", Path.GetFileName(file) + " is not a Crossroads invitation (it is far too large)");
        return ParseInvitation(File.ReadAllText(file), Path.GetFileName(file), file);
    }

    /// <summary>
    /// C11 A5: an invitation's JSON, from a file or a pasted invitation code, checked by the same rules (Read-InvitationFile in Crossroads.Kit.psm1).
    /// The text is untrusted: only the fields below are read, each checked; nothing in it is followed or run.
    /// </summary>
    static Invitation ParseInvitation(string json, string name, string? file)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 }).RootElement; }
        catch (JsonException) { throw new JoinRefused("invitation-file", name + " is not a Crossroads invitation (it may be damaged or edited)"); }
        JoinRefused Bad() => new("invitation-file", name + " is not a Crossroads invitation (it may be damaged or edited)");
        string Str(string field) => root.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Bad();
        if (root.ValueKind != JsonValueKind.Object || Str("format") != InvitationFormat) throw Bad();
        string seat = Str("seat"), code = Str("code"), kit = Str("kit");
        if (seat is not ("A" or "B") || code.Length != 32 || !code.All(Uri.IsHexDigit) || code.Any(char.IsLower)) throw Bad();
        if (!Guid.TryParse(Str("world"), out var world)) throw Bad();
        if (!root.TryGetProperty("port", out var p) || !p.TryGetInt32(out int port) || port < 1024 || port > 65534) throw Bad();
        if (!root.TryGetProperty("hosts", out var h)) throw Bad();
        string[] hosts; (string File, long Bytes, string Sha256)[] files;
        try
        {
            hosts = h.ValueKind == JsonValueKind.Array ? [.. h.EnumerateArray().Take(9).Select(x => x.GetString() ?? "")] : [h.GetString() ?? ""];
            if (hosts.Length is 0 or > 8 || hosts.Any(x => x != "127.0.0.1" && !PrivateIPv4(x))) throw Bad();
            if (!root.TryGetProperty("kenshiData", out var data)) throw Bad();
            files = [.. (data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : Enumerable.Repeat(data, data.ValueKind == JsonValueKind.Object ? 1 : 0)).Take(9)
                .Select(d => (d.GetProperty("file").GetString() ?? "", d.GetProperty("bytes").GetInt64(), d.GetProperty("sha256").GetString() ?? ""))];
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException) { throw Bad(); }
        // C11 A5: only the base game files the kit compares, by name (never a path), each with a SHA-256: an invitation cannot make this game read
        // any other file.
        if (files.Length > KenshiDataFiles.Length || files.Any(f => !KenshiDataFiles.Contains(f.File) || f.Bytes < 0 || f.Sha256.Length != 64 || !f.Sha256.All(Uri.IsHexDigit)))
            throw Bad();
        if (kit != BuildIdentity.Current)
            throw new JoinRefused("version", $"{name} was made by Crossroads kit {kit}, but this game is kit {BuildIdentity.Current}");
        DateTime? created = root.TryGetProperty("created", out var c) && c.ValueKind == JsonValueKind.String && DateTime.TryParse(c.GetString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : null;
        return new Invitation(hosts, port, seat, code, world, kit, file, files, created);
    }

    static bool PrivateIPv4(string text)
    {
        if (!System.Net.IPAddress.TryParse(text, out var a) || a.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = a.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 192 && b[1] == 168;
    }

    /// <summary>
    /// The invitation files this game can see: the folders the launcher names (CROSSROADS_INVITATIONS: the kit folder, its invitations folder,
    /// Downloads and the Desktop), newest first; and the files that could not be used, with why.
    /// </summary>
    static (List<Invitation> Usable, List<string> Problems) FindInvitations()
    {
        var usable = new List<Invitation>(); var problems = new List<string>();
        var folders = (Environment.GetEnvironmentVariable("CROSSROADS_INVITATIONS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string file in folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.crossroads-invite.json")).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { var inv = ReadInvitation(file); if (!usable.Any(u => u.SameSeat(inv) && u.World == inv.World)) usable.Add(inv); }
            catch (JoinRefused r) { problems.Add(r.Message); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or FormatException)
            { problems.Add(Path.GetFileName(file) + ": " + (e is InvalidOperationException or KeyNotFoundException or FormatException ? "not a valid invitation file" : PlainError.Of(e))); }
        }
        return ([.. usable.OrderByDescending(i => i.Created ?? DateTime.MinValue)], problems);
    }

    /// <summary>What the main menu remembers of the last session (in the profile folder): the invitation, the last revision, how it ended.</summary>
    sealed record SessionRecord(string Format, string[] Hosts, int Port, string Seat, string Code, Guid World, string Kit, string? File, long Revision, string Character, string Ended, DateTime At);

    static void SaveSession(string ended)
    {
        Invitation? inv; long revision; string character;
        lock (Gate) { inv = invitation; revision = joinedOnce ? lineage.DurableRevision : 0; character = ownCharacter; }
        if (inv is null || inv.World == Guid.Empty || profileDir.Length == 0) return;
        try
        {
            Directory.CreateDirectory(profileDir);
            var record = new SessionRecord(SessionFormat, inv.Hosts, inv.Port, inv.Seat, inv.Code, inv.World, inv.Kit, inv.File, revision, character, ended, DateTime.UtcNow);
            string file = Path.Combine(profileDir, SessionFile), temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record));
            File.Move(temp, file, overwrite: true);
            lock (Gate) { lastSession = record; lastSessionRead = true; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(new { k = "session-record-failed", error = e.Message }); }
    }

    static SessionRecord? lastSession; static bool lastSessionRead;

    /// <summary>The profile's record of the last session (read once; kept up to date by SaveSession).</summary>
    static SessionRecord? LastSession()
    {
        lock (Gate) if (lastSessionRead) return lastSession;
        SessionRecord? found = null;
        try
        {
            string file = Path.Combine(profileDir, SessionFile);
            if (profileDir.Length > 0 && File.Exists(file) && JsonSerializer.Deserialize<SessionRecord>(File.ReadAllText(file)) is { Format: SessionFormat } r
                && r.Kit == BuildIdentity.Current && r.World != Guid.Empty) found = r;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        lock (Gate) { lastSession = found; lastSessionRead = true; }
        return found;
    }

    /// <summary>The world the main menu offers to rejoin: this game's last session, else the profile's record of the last one.</summary>
    static Invitation? LastWorld()
    {
        lock (Gate) if (invitation is { World: var w } inv && w != Guid.Empty) return inv;
        return LastSession() is { } r ? new Invitation(r.Hosts, r.Port, r.Seat, r.Code, r.World, r.Kit, r.File, [], null) : null;
    }

    /// <summary>
    /// C11 A6: this game's authoritative game data for the hello (GameDataIdentity): the base files and the load order. In the menu the game data
    /// is loaded and its files are used; a join at start-up runs before Meitou reads its options, so the order is made as Meitou will make it: from
    /// the mods.cfg its command line names (the kit's own, empty one), else the installation's.
    /// </summary>
    static string ClientDataIdentity()
    {
        string? root = Environment.GetEnvironmentVariable("KENSHI_PATH") is { Length: > 0 } k ? k : gameHost?.Install.Root;
        if (root is null) return "";
        if (gameHost?.Player.Frontend.GameData is { } loaded) return GameDataIdentity.Of(root, loaded.Files);
        string[] args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, "--mods-cfg");
        if (at >= 0 && at + 1 < args.Length) Meitou.Content.ModList.UseModsCfg(args[at + 1]);   // the same call Meitou makes with this option
        return GameDataIdentity.Of(root, Meitou.Data.LoadOrder.FromInstall(Meitou.Content.GameInstall.Open(root)).Entries.Select(e => e.Name));
    }

    // Base game data checked once per file in this game: size and SHA-256, as the launcher does (Get-KenshiFingerprint).
    static readonly Dictionary<string, (long Bytes, string Sha256)> Fingerprints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How this PC's base game data differs from the invitation's (the launcher's own check, made here for invitations chosen in the game).</summary>
    static string[] KenshiDifferences(Invitation inv)
    {
        if (inv.KenshiData.Length == 0) return [];
        string? kenshi = Environment.GetEnvironmentVariable("KENSHI_PATH") is { Length: > 0 } k ? k : gameHost?.Install.Root;
        if (kenshi is null) return [];
        var differences = new List<string>();
        foreach (var (name, bytes, sha) in inv.KenshiData)
        {
            string path = Path.Combine(kenshi, "data", name);
            if (!File.Exists(path)) { differences.Add(name + " is missing on this PC"); continue; }
            (long Bytes, string Sha256) mine;
            lock (Fingerprints)
                if (!Fingerprints.TryGetValue(path, out mine))
                {
                    using var file = File.OpenRead(path);
                    mine = Fingerprints[path] = (file.Length, Convert.ToHexString(SHA256.HashData(file)));
                }
            if (!mine.Sha256.Equals(sha, StringComparison.OrdinalIgnoreCase)) differences.Add($"{name} differs (host: {bytes} bytes, this PC: {mine.Bytes} bytes)");
        }
        return [.. differences];
    }

    #endregion
}

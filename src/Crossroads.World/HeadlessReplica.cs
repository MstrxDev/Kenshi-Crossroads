// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later.
// A headless replica for the lifecycle checks (docs/c11-npc-lifecycle.md): the replica side of lifecycle replication without the game's renderer.
// It subscribes to a host's state channel with a seat's session (the seat itself stays with whoever holds it), verifies and loads the committed
// checkpoint into a world of the same engine (never ticked: nothing in it moves or decides on its own), and applies the host's frames with the
// same lineage rules (ReplicaLineage), the same reconciliation (LifecycleReconciler) and the same engine calls (ReplicaBodies) as the Meitou
// client module. The checkpoint's NPC platoons are never made here (the world is not activated), so every NPC body comes from a host description,
// as on a client, whose own population making is disabled for people (ReplicaClient). It writes its evidence as JSON lines on stdout.
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Numerics;
using Crossroads.Protocol;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

sealed class HeadlessReplica(WorldContent content, Guid worldId, Guid execution, Guid session, string seat) : IDisposable
{
    readonly LifecycleReconciler reconciler = new();
    readonly ReplicaBodies.Squads squads = new();
    readonly Dictionary<string, RaceData?> races = new(StringComparer.Ordinal);
    readonly Dictionary<string, BodyPartTemplate?> parts = new(StringComparer.Ordinal);
    readonly CharacterAssembly assembly = new(content.Data);
    readonly Queue<(byte Type, byte[] Payload)> inbox = new();
    readonly object gate = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    TcpClient? socket;
    LiveWorld? replica;
    ReplicaLineage lineage = null!;
    bool closed;
    long frames, made, killed, removed, refusedMakes, conflicts, asks, askedPersons, converged, divergent, samples;
    long lastFrameTick = -1;
    // C11 A6 closure (HJ): the replica's placements, by the client's rule (a body given host state before, shown more than the placement distance
    // from where it stood in one applied frame): the host tick of the frame applied before, and the persons given host state in this execution.
    long appliedFrameTick = -1, snaps;
    readonly HashSet<ulong> shown = [];
    // Evidence: per person, the causes this replica made or removed its body for.
    readonly Dictionary<ulong, List<string>> history = [];

    static void Log(object line) => Console.WriteLine(Wire.Encode(line));

    public void Run(int port, CancellationToken stop)
    {
        ReplicaBodies.CheckReplica();
        socket = new TcpClient(); socket.Connect("127.0.0.1", port + 1); socket.NoDelay = true;
        var net = socket.GetStream();
        net.Write(session.ToByteArray());
        var first = PlayWire.Read(net) ?? throw new IOException("No checkpoint from the host");
        if (first.Type != PlayWire.CheckpointMessage) throw new IOException("Expected the committed checkpoint first");
        var recovered = Decode(first.Payload);
        Load(recovered, execution, "joined");
        lineage = new ReplicaLineage(worldId, execution, recovered.Checkpoint.Revision, Facts(recovered.Checkpoint.Receipts));
        new Thread(() =>
        {
            try { while (PlayWire.Read(net) is { } m) lock (gate) inbox.Enqueue((m.Type, m.Payload)); }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
            lock (gate) closed = true;
        }) { IsBackground = true, Name = "replica-stream" }.Start();

        while (!stop.IsCancellationRequested)
        {
            List<(byte Type, byte[] Payload)> batch; bool ended;
            lock (gate) { batch = [.. inbox]; inbox.Clear(); ended = closed; }
            PlayFrame? newest = null;
            foreach (var (type, payload) in batch)
            {
                if (type == PlayWire.FrameMessage)
                {
                    var frame = PlayFrame.Decode(payload);
                    if (lineage.Admit(frame.World, frame.Execution, frame.Revision, frame.Tick) == FrameVerdict.Apply) newest = frame;
                }
                else if (type == PlayWire.DescriptionMessage) reconciler.Offer(PersonDescription.Decode(payload), clock.Elapsed.TotalSeconds);
                else if (type == PlayWire.ResyncMessage) { newest = null; bodyStates.Clear(); groundLists.Clear(); Resync(ResyncNotice.Decode(payload)); }
                else if (type == PlayWire.BodyStateMessage) bodyStates.Add(BodyState.Decode(payload));
                else if (type == PlayWire.GroundMessage) groundLists.Add(GroundList.Decode(payload));
            }
            if (newest is not null) { Apply(newest); Coop(newest); }
            if (ended && batch.Count == 0) { Log(new { kind = "replica-stream-closed", seat, frames }); return; }
            Thread.Sleep(15);
        }
    }

    static DurableFact[] Facts(IEnumerable<QualificationReceipt> receipts) => [.. receipts.Select(r => new DurableFact(r.Operation.Id, r.AcceptedRevision, r.PayloadHash))];

    QualificationRecovered Decode(byte[] brotli)
    {
        using var raw = new MemoryStream();
        using (var zip = new BrotliStream(new MemoryStream(brotli), CompressionMode.Decompress)) zip.CopyTo(raw);
        return QualificationContainer.Decode(raw.ToArray(), worldId);
    }

    void Load(QualificationRecovered recovered, Guid newExecution, string why)
    {
        replica?.Dispose();
        var watch = Stopwatch.StartNew();
        replica = LiveWorld.FromSave(content, recovered.Save, 1, activate: false);
        reconciler.Reset(newExecution); squads.Clear(); lastFrameTick = -1; appliedFrameTick = -1; shown.Clear();
        var bodies = ReplicaBodies.Bodies(replica.World, worldId);
        Log(new { kind = "replica-loaded", why, seat, revision = recovered.Checkpoint.Revision, execution = newExecution, ms = Math.Round(watch.Elapsed.TotalMilliseconds),
            bodies = bodies.Count, players = bodies.Count(b => b.Player), watermark = replica.World.QualificationNext });
    }

    void Resync(ResyncNotice notice)
    {
        lineage.BeginResync();
        var recovered = Decode(notice.Container);
        if (lineage.AcceptCheckpoint(recovered.Checkpoint.World, notice.Execution, recovered.Checkpoint.Revision, Facts(recovered.Checkpoint.Receipts)) is { } refusal)
            throw new IOException("Resync refused: " + refusal);
        Load(recovered, notice.Execution, "resync");
        lineage.Resume();
    }

    void Apply(PlayFrame frame)
    {
        var w = replica!.World; var table = w.Characters;
        frames++;
        // Movement: the frame's state into both buffers (the world is never ticked).
        var bodies = ReplicaBodies.Bodies(w, worldId);
        var bySlot = bodies.ToDictionary(b => b.Number, b => b.Slot);
        foreach (var p in frame.People)
            if (bySlot.TryGetValue(p.Number, out int s) && !ReplicaBodies.IsDead(table.Cold(s)!))
            {
                ref var hot = ref table.Next[s];
                var before = hot.Position;
                hot.Position = p.Position; hot.Yaw = p.Yaw; hot.Velocity = p.Velocity; hot.Goal = p.Goal; hot.Task = p.Task; hot.Mode = p.Mode;
                ReplicaBodies.SetPrevious(table, s, hot);
                float step = Vector3.Distance(before, p.Position);
                if (!shown.Add(p.Number) && appliedFrameTick >= 0 && step > HostSteps.Distance && ++snaps <= 50)
                    Log(new { kind = "replica-snap", seat, exec = frame.Execution, ht = frame.Tick, after = appliedFrameTick, person = p.Number, step,
                        from = new[] { before.X, before.Y, before.Z }, to = new[] { p.Position.X, p.Position.Y, p.Position.Z } });
            }
        appliedFrameTick = frame.Tick;
        var plan = reconciler.Decide(frame, ReplicaBodies.Bodies(w, worldId), clock.Elapsed.TotalSeconds);
        foreach (var c in plan.Conflicts) { conflicts++; if (conflicts <= 50) Log(new { kind = "replica-conflict", seat, ht = frame.Tick, what = c }); }
        foreach (var (body, cause) in plan.Remove)
            if (ReplicaBodies.Remove(w, body)) { removed++; Note(body.Number, "removed:" + cause); Log(new { kind = "replica-removed", seat, ht = frame.Tick, person = body.Number, cause, dead = body.Dead }); }
        foreach (var (body, person) in plan.Kill)
            if (ReplicaBodies.Kill(w, body.Slot)) { killed++; Note(body.Number, "died"); Log(new { kind = "replica-killed", seat, ht = frame.Tick, person = body.Number, cause = reconciler.CauseOf(body.Number) }); }
        var notes = new List<string>();
        foreach (var (description, person, cause) in plan.Make)
        {
            reconciler.Used(description.Number);
            var id = ReplicaBodies.Make(w, content.Data, assembly, worldId, description, person, squads, races, parts, notes, out string? refusal);
            if (id is not { } body) { refusedMakes++; Log(new { kind = "replica-make-refused", seat, ht = frame.Tick, person = description.Number, refusal }); continue; }
            made++; Note(description.Number, "made:" + cause);
            bool dead = ReplicaBodies.IsDead(table.Cold(body.Slot)!);
            if (person.Life == Lifecycle.Dead && !dead) { ReplicaBodies.Kill(w, body.Slot); dead = true; }
            Log(new { kind = "replica-made", seat, ht = frame.Tick, person = description.Number, cause, name = table.Cold(body.Slot)!.Name, dead, describedAt = description.Tick,
                at = new[] { person.Position.X, person.Position.Y, person.Position.Z }, platoon = description.PlatoonName, bytes = description.Platoon.Length });
        }
        foreach (var chunk in plan.Ask)
        {
            asks++; askedPersons += chunk.Length;
            try { lock (socket!) PlayWire.Write(socket.GetStream(), PlayWire.DescribeMessage, new DescribeRequest(chunk).Encode()); }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }
        // A sample at each host tick that passes a multiple of 30, with the persons at each that passes a multiple of 300: the same host moments on
        // every replica (within the frames each one was not sent), so that replicas' samples can be compared.
        if (lastFrameTick < 0 || frame.Tick / 30 != lastFrameTick / 30)
        {
            bool persons = lastFrameTick < 0 || frame.Tick / 300 != lastFrameTick / 300;
            lastFrameTick = frame.Tick; Sample(frame, persons);
        }
    }

    // C11 A3: the body states and loose-item lists that arrived, applied with the same engine calls as the Meitou client module (CoopBodies); the
    // persons and the ground whose digest still differs from the frame's are asked for again (at most every 60 host ticks each).
    readonly List<BodyState> bodyStates = [];
    readonly List<GroundList> groundLists = [];
    readonly Dictionary<ulong, long> bodyAskedAt = [];
    long groundAskedAt = -1000, bodyApplied, bodyDiffers, groundApplied, coopSamples, bodyEqualSamples, groundEqualSamples;

    readonly Dictionary<ulong, long> hitSeen = [];

    void Coop(PlayFrame frame)
    {
        var w = replica!.World; var table = w.Characters;
        foreach (var f in frame.FighterList)
            if (f.HitAge >= 0 && hitSeen.GetValueOrDefault(f.Number, -1) != frame.Tick - f.HitAge)
            {
                hitSeen[f.Number] = frame.Tick - f.HitAge;
                Log(new { kind = "replica-hit", seat, person = f.Number, hostTick = frame.Tick - f.HitAge, ht = frame.Tick, part = f.HitPart });
            }
        var bySlot = ReplicaBodies.Bodies(w, worldId).GroupBy(b => b.Number).ToDictionary(g => g.Key, g => g.First().Slot);
        var notes = new List<string>();
        // Applied once the frame of the body state's host tick has been applied (as on a client: ReplicaCoop.CoopSlowWorld).
        var due = bodyStates.Where(b => b.Person.Execution == frame.Execution && b.Person.Tick <= frame.Tick).ToList();
        bodyStates.RemoveAll(b => b.Person.Execution != frame.Execution || b.Person.Tick <= frame.Tick);
        foreach (var body in due)
        {
            if (!bySlot.TryGetValue(body.Person.Number, out int s)) continue;
            if (!CoopBodies.ApplyBody(w, content.Data, assembly, worldId, s, body, races, parts, notes, out string? refusal))
            { Log(new { kind = "replica-body-refused", seat, ht = frame.Tick, person = body.Person.Number, refusal }); continue; }
            bodyApplied++;
            uint mine = BodyDigest.Of(table.Cold(s));
            if (mine != body.Digest && bodyDiffers++ < 30)
                Log(new { kind = "replica-body-differs", seat, ht = frame.Tick, person = body.Person.Number, host = body.Digest, mine, exact = BodyDigest.Exact(table.Cold(s)!) });
            Log(new { kind = "replica-body", seat, ht = frame.Tick, describedAt = body.Person.Tick, person = body.Person.Number, digest = body.Digest, equal = mine == body.Digest, exact = BodyDigest.Exact(table.Cold(s)!) });
        }
        foreach (var list in groundLists)
        {
            if (list.Execution != frame.Execution) continue;
            var (taken, madeItems, refusedItems) = CoopBodies.ReconcileGround(w, content.Data, list, (at, margin) => frame.Inside(at, margin), 200);
            groundApplied++;
            Log(new { kind = "replica-ground", seat, ht = frame.Tick, items = list.Items.Length, taken, made = madeItems, refused = refusedItems });
        }
        groundLists.Clear();
        var ask = new List<ulong>(); int unequal = 0;
        foreach (var p in frame.People)
        {
            if (p.Body == 0 || !bySlot.TryGetValue(p.Number, out int s) || BodyDigest.Of(table.Cold(s)) == p.Body) continue;
            unequal++;
            if (frame.Tick - bodyAskedAt.GetValueOrDefault(p.Number, -1000) >= 60 && ask.Count < PlayWire.MaxDescribe) { ask.Add(p.Number); bodyAskedAt[p.Number] = frame.Tick; }
        }
        bool groundEqual = GroundList.DigestOf(CoopBodies.GroundOf(w, at => frame.Inside(at))) == frame.Ground;
        try
        {
            if (ask.Count > 0) lock (socket!) PlayWire.Write(socket.GetStream(), PlayWire.BodyAskMessage, new DescribeRequest([.. ask]).Encode());
            if (!groundEqual && frame.Tick - groundAskedAt >= 60) { groundAskedAt = frame.Tick; lock (socket!) PlayWire.Write(socket.GetStream(), PlayWire.GroundAskMessage, []); }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        if (frame.Tick % 30 == 0)
        {
            coopSamples++; if (unequal == 0) bodyEqualSamples++; if (groundEqual) groundEqualSamples++;
            Log(new { kind = "replica-coop", seat, ht = frame.Tick, people = frame.People.Length, bodyUnequal = unequal, groundEqual, groundItems = frame.GroundCount, fighters = frame.FighterList.Length,
                bodyApplied, bodyDiffers, groundApplied, coopSamples, bodyEqualSamples, groundEqualSamples });
        }
    }

    void Note(ulong number, string what)
    {
        if (!history.TryGetValue(number, out var list)) history[number] = list = [];
        list.Add(what);
    }

    // Roster equality: inside the interest (by the reconciler's margin), the persons with a body here are exactly the frame's persons, each with the
    // frame's life state, each with one body; positions of the living equal the frame's.
    void Sample(PlayFrame frame, bool persons)
    {
        var w = replica!.World; var bodies = ReplicaBodies.Bodies(w, worldId);
        var listed = frame.People.ToDictionary(p => p.Number);
        var inside = bodies.Where(b => frame.Inside(b.At, LifecycleReconciler.Margin)).ToList();
        int missing = frame.People.Count(p => !bodies.Any(b => b.Number == p.Number));
        int extra = inside.Count(b => !listed.ContainsKey(b.Number));
        int lifeDiffers = bodies.Count(b => listed.TryGetValue(b.Number, out var p) && (p.Life == Lifecycle.Dead) != b.Dead);
        int duplicates = bodies.GroupBy(b => b.Number).Count(g => g.Count() > 1);
        float maxOff = bodies.Where(b => !b.Dead && listed.ContainsKey(b.Number)).Select(b => Vector3.Distance(b.At, listed[b.Number].Position)).DefaultIfEmpty(0).Max();
        bool equal = missing == 0 && extra == 0 && lifeDiffers == 0 && duplicates == 0;
        samples++; if (equal) converged++; else divergent++;
        Log(new { kind = "replica-roster", seat, ht = frame.Tick, execution = frame.Execution, listed = frame.People.Length, listedDead = frame.People.Count(p => p.Life == Lifecycle.Dead),
            bodies = bodies.Count, insideBodies = inside.Count, missing, extra, lifeDiffers, duplicates, maxOff, equal, outside = bodies.Count - inside.Count,
            frames, made, killed, removed, refusedMakes, conflicts, asks, askedPersons, descriptions = reconciler.DescriptionsOffered, descriptionsRefused = reconciler.DescriptionsRefused,
            events = reconciler.EventsSeen, samples, converged, divergent, watermark = w.QualificationNext,
            // Every 300 host ticks: the persons with a body inside the interest here, with their life state (1 dead), and the frame's, for comparison across replicas.
            people = persons ? inside.OrderBy(b => b.Number).Select(b => new[] { b.Number, b.Dead ? 1UL : 0UL }).ToArray() : null,
            framePeople = persons ? frame.People.OrderBy(p => p.Number).Select(p => new[] { p.Number, (ulong)p.Life }).ToArray() : null,
            refused = new { stale = lineage.Refused(FrameVerdict.StaleTick),
                pastExecution = lineage.Refused(FrameVerdict.PastExecution), unknownExecution = lineage.Refused(FrameVerdict.UnknownExecution), wrongWorld = lineage.Refused(FrameVerdict.WrongWorld),
                revision = lineage.Refused(FrameVerdict.RevisionRegressed), resyncing = lineage.Refused(FrameVerdict.Resyncing) } });
    }

    public void Dispose() { socket?.Dispose(); replica?.Dispose(); }
}

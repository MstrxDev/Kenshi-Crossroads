// Kenshi: Crossroads C11 assignment 4: the multiplayer session lifecycle (docs/c11-session-lifecycle.md). GPL-3.0-or-later.
//   SL   headless, a real Kenshi world: the heartbeat; a silent session and a silently black-holed network path released after the heartbeat silence
//        (the seat freed, its state subscription ended, the character and seat kept); a request under a stale session; no duplicate or competing
//        session; leaving on purpose; a host shut down on purpose tells its players first; a host killed; restarts on the same port; play goes on.
//   GSL  two real Meitou clients: player A joins through the launcher's path (behind a relay that can black-hole the network), player B starts on the
//        main menu and joins from an invitation file (JOIN WORLD); the Esc menu offers no local save or load and pauses nothing; local saves and loads
//        are refused; Disconnect to the main menu and REJOIN without restarting the game; a silent network loss reconnects on its own while B plays
//        on; the host shut down and restarted, then killed and restarted, and both clients reconnect by themselves; B's character dies and B rejoins to
//        watch; B quits to the desktop; A goes through the menus three times more.
// Single PC, loopback: not physical multi-machine play.
using System.Diagnostics;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using static Crossroads.Play.Tests.TwoClients;

namespace Crossroads.Play.Tests;

static class SessionLifecycle
{
    internal static readonly Vector2[] Directions = [new(1, 0), new(0, 1), new(-1, 0), new(0, -1), new(0.7f, 0.7f), new(-0.7f, -0.7f), new(0.7f, -0.7f), new(-0.7f, 0.7f)];
    internal static Guid SessionOf(JsonElement l) =>
        l.TryGetProperty("session", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("id", out var id) ? id.GetGuid()
        : l.TryGetProperty("session", out var g) && g.ValueKind == JsonValueKind.String ? g.GetGuid() : Guid.Empty;
    internal static string SeatOf(JsonElement l) => l.TryGetProperty("session", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("player", out var p) ? p.GetString() ?? "" : "";
    static PersonState? Find(WorldState st, ulong n) => st.People.FirstOrDefault(p => p.Person.EndsWith(":" + n, StringComparison.Ordinal));

    /// <summary>A walk of about <paramref name="length"/> units in the first direction the engine completes; its final answer.</summary>
    internal static Response? Walk(Control c, ulong person, float length = 180, double seconds = 60)
    {
        Response? last = null;
        foreach (var dir in Directions)
        {
            var st = c.State();
            if (Find(st, person) is not { } me) return null;
            var move = new Request(Wire.Version, "move", Guid.NewGuid(), Guid.NewGuid(), me.Binding, new(me.Position.X + dir.X * length, me.Position.Y, me.Position.Z + dir.Y * length),
                Session: c.Session!.Id, Revision: st.Revision);
            c.Send(move);
            last = c.Final(move.RequestId, seconds);
            if (last?.Status is "Accepted" or "RecoveredAccepted" or "Deceased" or "Incapacitated") return last;
        }
        return last;
    }

    public static void Run(Suite s)
    {
        string name = s.Clone("sl"); int port = s.NextPort();
        ulong nA = Seating.NumberA;
        HostProcess Start(string tag) => new(s.Paths, name, port, Path.Combine(s.OutDir, $"{name}-{tag}-host.log"), env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1" });
        var host = Start("1");
        var controls = new List<IDisposable>();
        Relay? relay = null;
        T Keep<T>(T d) where T : IDisposable { controls.Add(d); return d; }
        JsonElement? LeftOf(Guid session, double seconds) => CoopScene.Await(() => host.Logged("player-left"), l => SessionOf(l) == session, seconds);
        double silence = PlayWire.SilenceSeconds;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("SL1 host", false, host.Errors); return; }
            var b = Keep(new Control(port)); var stB = b.Hello(s.Instance.InviteB, "B").State!;
            var a = Keep(new Control(port)); var helloA = a.Hello(s.Instance.Invite, "A");
            var disk0 = s.Paths.Evidence(name);

            // ---- SL1: the heartbeat ----
            Thread.Sleep(7000);
            int pongsA = a.Pongs, pongsB = b.Pongs;
            s.Check("SL1 heartbeat: each joined session pings every 2 s and the host answers each ping; a session that keeps pinging keeps its seat",
                pongsA >= 2 && pongsB >= 2 && host.Logged("player-left").Length == 0 && !a.Closed && !b.Closed,
                $"pongs in about 7 s: A {pongsA}, B {pongsB}; no seat freed");

            // ---- SL2: a session that falls silent, and a connection that never says hello ----
            using var mute = new TcpClient(); mute.Connect("127.0.0.1", port);
            var watch = Stopwatch.StartNew();
            a.Silence();
            var leftA = LeftOf(a.Session!.Id, silence + 15);
            // C11 A5 correction: the host's silence starts at the session's last message (its last ping can be up to one ping interval before
            // Silence()); the bound is checked from there. (Run 20261126-013010 freed the seat 8.1 s after Silence(), within the heartbeat's rule.)
            double released = a.SinceLastSent, afterSilence = watch.Elapsed.TotalSeconds;
            var preHello = CoopScene.Await(() => host.Logged("connection-timeout"), _ => true, 10);
            Thread.Sleep(500);
            var afterTimeout = b.State();
            var a2 = Keep(new Control(port)); var helloA2 = a2.Hello(s.Instance.Invite, "A");
            s.Check("SL2 a joined session that falls silent is released after the heartbeat silence: its seat is free again, its character and its seat stay in the world, nothing durable changes; a connection that never says hello is closed too",
                leftA is { } la && CoopScene.Str(la, "reason") == "timeout" && released >= silence - 0.5 && released <= silence + 4 && a.Closed
                    && Find(afterTimeout, nA) is not null && afterTimeout.Seats?.FirstOrDefault(x => x.Player == "A")?.Character == "Live" && afterTimeout.Revision == disk0.Revision
                    && helloA2.Status == "Current" && helloA2.Session!.Person == helloA.Session!.Person && preHello is not null,
                $"seat A freed {released:0.0} s after its last message ({afterSilence:0.0} s after its pings stopped; reason {(leftA is { } l2 ? CoopScene.Str(l2, "reason") : "none")}), the silent socket closed by the host: {a.Closed}; "
                    + $"A's character still in the world: {Find(afterTimeout, nA) is not null}, seat {afterTimeout.Seats?.FirstOrDefault(x => x.Player == "A")?.Character}; revision {afterTimeout.Revision} (was {disk0.Revision}); "
                    + $"the same invitation joins again: {helloA2.Status}, same person; a connection without hello closed: {preHello is not null}");

            // ---- SL3: a network path that goes away without a word (both directions black-holed) ----
            a2.Dispose();
            LeftOf(a2.Session!.Id, 10);
            relay = new Relay(s.NextPort(), port);
            var a3 = Keep(new Control(relay.Port)); var helloA3 = a3.Hello(s.Instance.Invite, "A");
            using (var stream3 = new StateStream(relay.Port, a3.Session!.Id))
            {
                Thread.Sleep(3000);
                int frozen = relay.BlackHole();
                watch.Restart();
                var leftA3 = LeftOf(a3.Session!.Id, silence + 15);
                double released3 = watch.Elapsed.TotalSeconds;
                var closed3 = CoopScene.Await(() => host.Logged("state-closed"), l => SessionOf(l) == a3.Session!.Id, 5);
                bool untold = !a3.Closed;
                var a4p = Keep(new Control(port)); var helloA4 = a4p.Hello(s.Instance.Invite, "A");
                var stale = a4p.Ask(new Request(Wire.Version, "state", Guid.NewGuid(), Session: a3.Session!.Id));
                s.Check("SL3 a network path black-holed in both directions: the host frees the seat after the heartbeat silence and ends that session's state subscription; the seat joins again; a request under the old session is refused",
                    helloA3.Status == "Current" && frozen >= 2 && leftA3 is { } l3 && CoopScene.Str(l3, "reason") == "timeout" && released3 >= silence - 2.5 && released3 <= silence + 4
                        && closed3 is not null && untold && helloA4.Status == "Current" && stale.Status == "StaleSession",
                    $"{frozen} relayed connections black-holed; seat freed after {released3:0.0} s (reason {(leftA3 is { } x3 ? CoopScene.Str(x3, "reason") : "none")}); state subscription ended: {closed3 is not null}; "
                        + $"the client side was told nothing: {untold}; rejoin: {helloA4.Status}; old session's request: {stale.Status}");

                // ---- SL4: no duplicate or competing session ----
                var a5 = Keep(new Control(port));
                var dup = a5.Ask(Control.HelloRequest(s.Instance.Invite, "A"));
                var wrongCode = a5.Ask(Control.HelloRequest(new string('0', 32), "A"));
                var crossed = a5.Ask(Control.HelloRequest(s.Instance.InviteB, "A"));
                // C11 A6: the authority's own build and game-data checks (a right invitation, but another build, other data, or none stated).
                int joinsBefore = host.Logged("player-joined").Count();
                var otherBuild = a5.Ask(Control.HelloRequest(s.Instance.InviteB, "B", build: "c11lan-0000000"));
                var noBuild = a5.Ask(new Request(Wire.Version, "hello", Guid.NewGuid(), Player: "B", JoinCode: s.Instance.InviteB));
                string changed = Control.TestDataIdentity.Replace("rebirth.mod:", "rebirth.mod:1:", StringComparison.Ordinal);
                var otherData = a5.Ask(Control.HelloRequest(s.Instance.InviteB, "B", data: changed));
                var moddedData = a5.Ask(Control.HelloRequest(s.Instance.InviteB, "B", data: Control.TestDataIdentity + "|SomeMod.mod"));
                var refusedLog = host.Logged("hello-refused").ToArray();
                bool nobodySeated = host.Logged("player-joined").Count() == joinsBefore;
                s.Check("SL4b the host itself refuses a game of another build or with other game data, even with a right invitation, before a seat is taken; the refusal says why",
                    otherBuild.Status == GameDataIdentity.BuildMismatchStatus && BuildIdentity.Stated(otherBuild.Detail) == BuildIdentity.Current
                        && noBuild.Status == GameDataIdentity.BuildMismatchStatus
                        && otherData.Status == GameDataIdentity.MismatchStatus && (otherData.Detail ?? "").Contains("rebirth.mod differs", StringComparison.Ordinal)
                        && moddedData.Status == GameDataIdentity.MismatchStatus && (moddedData.Detail ?? "").Contains("without mods", StringComparison.Ordinal)
                        && refusedLog.Length >= 4 && nobodySeated,
                    $"another build: {otherBuild.Status} ({otherBuild.Detail}); none stated: {noBuild.Status}; a changed rebirth.mod: {otherData.Status} ({otherData.Detail}); "
                        + $"a mod in the load order: {moddedData.Status} ({moddedData.Detail}); refusals logged {refusedLog.Length}; seated: {!nobodySeated}");
                using var oldSub = new TcpClient(); oldSub.Connect("127.0.0.1", port + 1); oldSub.ReceiveTimeout = 5000;
                oldSub.GetStream().Write(a3.Session!.Id.ToByteArray());
                int got; try { got = oldSub.GetStream().Read(new byte[16]); } catch (IOException) { got = -1; }
                int joinsA = host.Logged("player-joined").Count(l => SeatOf(l) == "A"), leftsA = host.Logged("player-left").Count(l => SeatOf(l) == "A");
                s.Check("SL4 no duplicate or competing session: a seat held by a live session is not given to a second connection; a wrong or another seat's invitation is refused; a stale session gets no state; seat A has exactly one session",
                    dup.Status == "PlayerAlreadyConnected" && wrongCode.Status == "JoinDenied" && crossed.Status == "JoinDenied" && got <= 0 && joinsA - leftsA == 1,
                    $"second hello for seat A: {dup.Status}; wrong code: {wrongCode.Status}; seat B's code for seat A: {crossed.Status}; state subscription under the stale session: {(got <= 0 ? "closed without a checkpoint" : got + " bytes")}; "
                        + $"seat A joined {joinsA} times, left {leftsA} times");

                // ---- SL5: leaving on purpose ----
                using var stream4 = new StateStream(port, a4p.Session!.Id);
                Thread.Sleep(1000);
                watch.Restart();
                var leave = a4p.Ask(new Request(Wire.Version, PlayWire.LeaveKind, Guid.NewGuid(), Session: a4p.Session!.Id), 5);
                var leftA4 = LeftOf(a4p.Session!.Id, 5);
                double leftAfter = watch.Elapsed.TotalSeconds;
                var closed4 = CoopScene.Await(() => host.Logged("state-closed"), l => SessionOf(l) == a4p.Session!.Id, 5);
                var a6 = Keep(new Control(port)); var helloA6 = a6.Hello(s.Instance.Invite, "A");
                var st6 = a6.State();
                s.Check("SL5 leaving on purpose: answered Left, the seat is free at once and the session's state subscription ends; the character stays in the world; nothing durable changes",
                    leave.Status == PlayWire.LeftStatus && leftA4 is { } l4 && CoopScene.Str(l4, "reason") == "left" && leftAfter < 2 && closed4 is not null && helloA6.Status == "Current"
                        && Find(st6, nA) is not null && st6.Revision == disk0.Revision,
                    $"leave: {leave.Status}; seat freed after {leftAfter:0.00} s (reason {(leftA4 is { } x4 ? CoopScene.Str(x4, "reason") : "none")}); state subscription ended: {closed4 is not null}; "
                        + $"joined again at once: {helloA6.Status}; A's character in the world: {Find(st6, nA) is not null}; revision {st6.Revision}");

                // ---- SL6: the host shut down on purpose tells its players first ----
                var peopleBefore = st6.People.Select(p => p.Person).Order().ToArray();
                s.Stop(host);
                var seenA = a6.Seen(1); var seenB = b.Seen(1);
                var closing = host.Logged("closing").FirstOrDefault();
                var disk1 = s.Paths.Evidence(name);
                var stoppedLefts = host.Logged("player-left").Where(l => CoopScene.Str(l, "reason") == "host-stopped").Select(SeatOf).ToArray();
                s.Check("SL6 a host shut down on purpose tells every joined player first ('closing'), then closes; the committed world is unchanged",
                    seenA.Any(t => t.Kind == PlayWire.ClosingKind) && seenB.Any(t => t.Kind == PlayWire.ClosingKind) && host.Exited && host.ExitCode == 0 && closing.ValueKind == JsonValueKind.Object
                        && closing.GetProperty("told").GetInt32() == 2 && a6.Closed && b.Closed && disk1.Revision == disk0.Revision && disk1.Digest == disk0.Digest,
                    $"closing notice: A {seenA.Any(t => t.Kind == PlayWire.ClosingKind)}, B {seenB.Any(t => t.Kind == PlayWire.ClosingKind)}, host told {(closing.ValueKind == JsonValueKind.Object ? closing.GetProperty("told").GetInt32() : -1)}; "
                        + $"host exit code {(host.Exited ? host.ExitCode : -1)}; seats closed as host-stopped: {string.Join(",", stoppedLefts)}; revision {disk1.Revision}, digest {disk1.Digest[..12]} unchanged");

                // ---- SL7: restarts on the same port; a host killed without a word ----
                host.Dispose();
                host = Start("2");
                var listening2 = host.Wait("listening", 240);
                var a7 = Keep(new Control(port)); var h7 = a7.Hello(s.Instance.Invite, "A");
                var b7 = Keep(new Control(port)); var hb7 = b7.Hello(s.Instance.InviteB, "B");
                var people7 = h7.State?.People.Select(p => p.Person).Order().ToArray() ?? [];
                Thread.Sleep(1500);
                host.Kill();
                var gone = Stopwatch.StartNew();
                while (gone.Elapsed.TotalSeconds < 10 && !(a7.Closed && b7.Closed)) Thread.Sleep(100);
                bool killedSeen = a7.Closed && b7.Closed && !a7.Seen(0.2).Any(t => t.Kind == PlayWire.ClosingKind);
                host.Dispose();
                host = Start("3");
                var listening3 = host.Wait("listening", 240);
                var a8 = Keep(new Control(port)); var h8 = a8.Hello(s.Instance.Invite, "A");
                var b8 = Keep(new Control(port)); var hb8 = b8.Hello(s.Instance.InviteB, "B");
                var disk2 = s.Paths.Evidence(name);
                s.Check("SL7 the host restarts on the same port and both seats join again at the committed revision with the same characters; a killed host is seen at once as a closed connection, not a shutdown",
                    listening2 is not null && h7.Status == "Current" && hb7.Status == "Current" && h7.State!.Revision == disk1.Revision && people7.SequenceEqual(peopleBefore) && killedSeen
                        && listening3 is not null && h8.Status == "Current" && hb8.Status == "Current" && h8.State!.Revision == disk2.Revision && h8.State.Execution != h7.State.Execution,
                    $"restart: A {h7.Status}, B {hb7.Status} at revision {h7.State?.Revision}, {people7.Length} persons, the same as before: {people7.SequenceEqual(peopleBefore)}; killed: both connections closed without a closing notice: {killedSeen}; "
                        + $"restart after the kill: A {h8.Status}, B {hb8.Status} at revision {h8.State?.Revision}, new execution");

                // ---- SL8: play goes on ----
                var walkB = Walk(b8, Seating.NumberB); var walkA = Walk(a8, nA);
                var disk3 = s.Paths.Evidence(name);
                s.Check("SL8 after every release, leave, shutdown and kill, both seats still play: their moves commit",
                    walkB?.Status == "Accepted" && walkA?.Status == "Accepted" && disk3.Revision > disk2.Revision,
                    $"B's walk {walkB?.Status}, A's walk {walkA?.Status}; revision {disk2.Revision} -> {disk3.Revision}");
            }
        }
        finally
        {
            foreach (var c in controls) c.Dispose();
            relay?.Dispose();
            if (!host.Exited) s.Stop(host);
            host.Dispose();
        }
    }
}

/// <summary>GSL: the session lifecycle on two real Meitou clients.</summary>
static class GraphicalSession
{
    static long L(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : -1;
    static string S(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    static bool B(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static bool Live(GameClient g) => g.Session() is { } st && S(st, "link") == "Connected" && S(st, "phase") == "Live";
    static string Text(JsonElement? reply) => reply is { } r && r.TryGetProperty("data", out var d) ? d.ToString() : "";

    /// <summary>Esc menu, LEAVE WORLD, then a button of its message box (ButtonA: DISCONNECT, ButtonB: QUIT); the screen reached.</summary>
    static string? LeaveWorld(GameClient g, string button, string expect, double seconds = 90)
    {
        g.Send("crossroads-esc", 10);
        if (g.WaitScreen("menu", 10) is null) return "no menu";
        g.Send("ui-click --id menu/ExitGameButton", 10);
        if (g.WaitScreen("message", 10) is null) return "no message box";
        g.Send($"ui-click --id message/{button}", 10);
        if (expect == "exit") return g.WaitExit(seconds) ? "exit" : "running";
        return g.WaitScreen(expect, seconds) is null ? g.Screen() : expect;
    }

    /// <summary>The labels of the ui-tree's widgets whose id starts with the prefix ("menu/": the Esc menu's buttons).</summary>
    static string[] Labels(string tree, string prefix)
    {
        try
        {
            using var doc = JsonDocument.Parse(tree);
            return doc.RootElement.ValueKind != JsonValueKind.Array ? [] : [.. doc.RootElement.EnumerateArray()
                .Where(x => x.TryGetProperty("id", out var id) && (id.GetString() ?? "").StartsWith(prefix, StringComparison.Ordinal))
                .Select(x => (x.GetProperty("id").GetString() ?? "")[prefix.Length..] + "=" + (x.TryGetProperty("label", out var l) ? l.GetString() : ""))];
        }
        catch (JsonException) { return []; }
    }

    /// <summary>The client's own time of a session line (its utc field).</summary>
    static DateTime? At(JsonElement? e) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty("utc", out var u) && u.TryGetDateTime(out var t) ? t.ToUniversalTime() : null;
    static double Since(DateTime from, JsonElement? e) => At(e) is { } t ? Math.Round((t - from).TotalSeconds, 1) : -1;

    /// <summary>Seconds from <paramref name="from"/> until the test saw the host listening (recorded by WaitListening).</summary>
    static readonly Dictionary<HostProcess, DateTime> Listened = [];
    static double ListenedAt(HostProcess host, DateTime from) => Listened.TryGetValue(host, out var t) ? Math.Round((t - from).TotalSeconds, 1) : -1;
    static JsonElement? WaitListening(HostProcess host)
    {
        var l = host.Wait("listening", 240);
        if (l is not null) Listened[host] = DateTime.UtcNow;
        return l;
    }

    /// <summary>The first line of a kind (and evidence kind) logged after the first <paramref name="before"/> ones: the new one, not an older one.</summary>
    static JsonElement? NewLine(GameClient g, string kind, string fieldKind, int before, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds && !g.Exited)
        {
            var all = g.Log(kind).Where(l => S(l, "kind") == fieldKind).ToArray();
            if (all.Length > before) return all[before];
            Thread.Sleep(200);
        }
        return null;
    }

    static int Count(GameClient g, string kind, string? fieldKind = null) => g.Log(kind).Count(l => fieldKind is null || S(l, "kind") == fieldKind);

    public static void Run(Suite s)
    {
        string name = s.Clone("gsl"); int port = s.NextPort(), relayPort = s.NextPort();
        var inst = s.Instance; ulong nA = Seating.NumberA, nB = Seating.NumberB;
        string invitations = Path.Combine(s.OutDir, "gsl-invitations");
        Directory.CreateDirectory(invitations);
        File.WriteAllText(Path.Combine(invitations, "Player-B.crossroads-invite.json"), JsonSerializer.Serialize(new
        {
            format = "crossroads-lan-invitation-1", kit = "dev", world = inst.World, seat = "B", code = inst.InviteB, hosts = new[] { "127.0.0.1" }, port,
            kenshiData = Array.Empty<object>(), created = DateTime.UtcNow.ToString("o"),
        }));
        File.WriteAllText(Path.Combine(invitations, "Damaged.crossroads-invite.json"), "{ this is not an invitation");
        string meitouSaves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou", "save");
        HostProcess Start(string tag) => new(s.Paths, name, port, Path.Combine(s.OutDir, $"{name}-{tag}-host.log"), env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1" });
        var host = Start("1");
        var relay = new Relay(relayPort, port);
        GameClient? gameA = null, gameB = null;
        var shots = new List<string>();
        void Shot(GameClient g, string n) { string f = Path.Combine(s.OutDir, n + ".png"); shots.Add(f); g.Send("screenshot " + f, 20); }
        double silence = PlayWire.SilenceSeconds;
        var timing = new Dictionary<string, object?>();
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("GSL1 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            string dirA = Path.Combine(s.OutDir, "clientS-A"), dirB = Path.Combine(s.OutDir, "clientS-B");
            // Player A: the launcher's path (an invitation to join at once), through the relay. Player B: starts on the main menu.
            // C11 A7: client A pauses 300 ms after closing a connection (test-only), so GSL6 finds a cause recorded after the close every time, not by
            // chance (the run that found it: 20261127-072720).
            gameA = new GameClient(s.Paths, dirA, relayPort, inst.Invite, true, ("CROSSROADS_SEAT", "A"), ("CROSSROADS_PROFILE", dirA), ("CROSSROADS_INVITATIONS", invitations),
                ("CROSSROADS_TEST_CLOSE_DELAY_MS", "300"));
            gameB = GameClient.OnMainMenu(s.Paths, dirB, ("CROSSROADS_PROFILE", dirB), ("CROSSROADS_INVITATIONS", invitations));
            var bootA = gameA.Boot(); var bootB = gameB.Boot(300, "title");
            if (bootA is null || bootB is null) { s.Check("GSL1 boot", false, $"A reached the world: {bootA is not null}; B reached the main menu: {bootB is not null}"); return; }
            Shot(gameB, "gsl-B-main-menu");
            var watch = Stopwatch.StartNew();
            // C11 A5: JOIN WORLD is on the Crossroads main menu's MULTIPLAYER page; its invitation files row opens the A4 chooser.
            gameB.Open("Multiplayer", "Join"); gameB.Click("Files");
            Thread.Sleep(700);
            var chooser = gameB.Log("join-chooser").LastOrDefault();
            gameB.Send("ui-click --id message/ButtonA", 10);
            var joinedB = gameB.WaitLog("rejoin-complete", 180, l => S(l, "kind") == "title-join");
            var worldB = gameB.WaitScreen("world", 60);
            timing["gsl.joinFromMenuSeconds"] = At(gameB.Log("join-requested").LastOrDefault()) is { } jr ? Since(jr, joinedB) : -1;
            var A = new Player(gameA, "A", nA, nB); var Bp = new Player(gameB, "B", nB, nA);
            gameA.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0); gameB.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
            Thread.Sleep(3000);
            var joinB = gameB.Log("joined").LastOrDefault();
            s.Check("GSL1 player A joins through the launcher's path; player B starts on the main menu and joins from the invitation file with JOIN WORLD, without a launcher; both are live",
                gameB.Log("frontend").Length == 1 && Has(chooser) && L(chooser, "of") == 1 && L(chooser, "problems") == 1 && joinedB is { } jb && jb.GetProperty("ownOff").GetSingle() <= 0.05f
                    && worldB is not null && S(joinB, "via") == "title-join" && Live(gameA) && Live(gameB) && S(gameA.Log("joined").FirstOrDefault(), "via") == "launcher",
                $"B on the main menu; JOIN WORLD offered {L(chooser, "of")} invitation ({L(chooser, "problems")} damaged file not offered); joined and live {timing["gsl.joinFromMenuSeconds"]} s after JOIN (client clock), "
                    + $"own character {(joinedB is { } j1 ? j1.GetProperty("ownOff").GetSingle() : -1):0.###} units from the host's; A joined via {S(gameA.Log("joined").FirstOrDefault(), "via")}");

            // ---- GSL2: the Esc menu in a shared world ----
            var before = gameA.Session();
            gameA.Send("crossroads-esc", 10);
            var menuOpen = gameA.WaitScreen("menu", 10);
            string tree = Text(gameA.Send("ui-tree", 10));
            Shot(gameA, "gsl-A-esc-menu");
            int resultsB = Bp.Results();
            var ownB = Bp.Own();
            var opB = Has(ownB) && Bp.Body(nB) is { } bodyB ? Bp.Order(bodyB, ownB.GetProperty("x").GetSingle() + 160, ownB.GetProperty("z").GetSingle()) : null;
            var resultB = opB is null ? null : Bp.Result(resultsB, 90);
            Thread.Sleep(2000);
            var during = gameA.Session();
            gameA.Send("crossroads-esc", 10);
            var menuClosed = gameA.WaitScreen("world", 10);
            long framesPlayed = during is { } d2 && before is { } b2 ? L(d2, "frames") - L(b2, "frames") : -1;
            s.Check("GSL2 the Esc menu in a shared world: RESUME, OPTIONS and LEAVE WORLD; no SAVE GAME, LOAD GAME or NEW GAME; it pauses nothing: the host's frames keep being played out (the queue stays bounded) while B's move commits behind it",
                menuOpen is not null && tree.Contains("menu/ExitGameButton") && tree.Contains("menu/ResumeButton") && tree.Contains("menu/OptionsButton")
                    && !tree.Contains("menu/SaveGameButton") && !tree.Contains("menu/LoadGameButton") && !tree.Contains("menu/NewGameButton")
                    && resultB is { } rb && S(rb, "status") == "Accepted" && framesPlayed > 150 && during is { } du && !B(du, "paused") && !B(du, "requestedPause") && B(du, "menu") && L(du, "queued") <= 90
                    && menuClosed is not null,
                $"menu buttons: {string.Join(", ", Labels(tree, "menu/"))}; "
                    + $"B's move {S(resultB, "status")}; while A's menu was open A played {framesPlayed} host frames, paused {B(during, "paused")}, queue {L(during ?? default, "queued")}; menu closed with Esc: {menuClosed is not null}");

            // ---- GSL3: local saving and loading are refused in a shared world ----
            int refusedBefore = gameA.Log("local-save-refused").Length; int epochsBefore = A.Epoch();
            gameA.Send("quicksave gsl-local", 10); Thread.Sleep(1500);
            gameA.Send("quickload gsl-local", 10); Thread.Sleep(1500);
            var refused = gameA.Log("local-save-refused").Skip(refusedBefore).Select(l => S(l, "what")).ToArray();
            s.Check("GSL3 quicksave and quickload in a shared world are refused with a notice; no local save is written and no other world is loaded",
                refused.Contains("save") && refused.Contains("load") && !Directory.Exists(Path.Combine(meitouSaves, "gsl-local")) && A.Epoch() == epochsBefore && Live(gameA),
                $"refused: {string.Join(", ", refused)}; save folder written: {Directory.Exists(Path.Combine(meitouSaves, "gsl-local"))}; world instance unchanged: {A.Epoch() == epochsBefore}; still live: {Live(gameA)}");

            // ---- GSL4: Disconnect to the main menu ----
            watch.Restart();
            int leftBefore = host.Logged("player-left").Length;
            string? reached = LeaveWorld(gameA, "ButtonA", "title");
            var leftA = CoopScene.Await(() => host.Logged("player-left").Skip(leftBefore).ToArray(), l => SessionLifecycle.SeatOf(l) == "A", 15);
            var ackA = gameA.WaitLog("left", 10); var disengaged = gameA.WaitLog("disengaged", 30);
            timing["gsl.disconnectSeconds"] = At(gameA.Log("leaving").LastOrDefault()) is { } lv ? Since(lv, disengaged) : -1;
            Thread.Sleep(2000);
            string bodyOnB = Text(gameB.Send($"crossroads-id {nA}", 10));
            Shot(gameA, "gsl-A-main-menu-rejoin");
            s.Check("GSL4 Disconnect to the main menu: the host is told and frees the seat at once; the game shows the main menu (not restarted); A's character stays in the world and B still sees it",
                reached == "title" && leftA is { } la && CoopScene.Str(la, "reason") == "left" && B(ackA, "acknowledged") && disengaged is not null && !gameA.Exited && bodyOnB.Contains("c:"),
                $"screen reached: {reached}, main menu's world {timing["gsl.disconnectSeconds"]} s after DISCONNECT (client clock); host: {(leftA is { } x ? CoopScene.Str(x, "reason") : "no player-left")}; leave acknowledged: {B(ackA, "acknowledged")}; "
                    + $"module let go of the world: {disengaged is not null}; A's body on B's client: {bodyOnB}");

            // ---- GSL5: REJOIN from the main menu ----
            watch.Restart();
            gameA.Open("Multiplayer", "Rejoin");   // C11 A5: REJOIN WORLD on the main menu's MULTIPLAYER page
            var rejoinA = gameA.WaitLog("rejoin-complete", 180, l => S(l, "kind") == "title-rejoin");
            var worldA = gameA.WaitScreen("world", 60);
            timing["gsl.rejoinSeconds"] = At(gameA.Log("join-requested").LastOrDefault()) is { } rq ? Since(rq, rejoinA) : -1;
            gameA.WaitLog("own", 30, l => L(l, "epoch") == A.Epoch());
            Thread.Sleep(2000);
            int resultsA = A.Results(); var ownA = A.Own();
            var opA = Has(ownA) && A.Body(nA) is { } bodyA ? A.Order(bodyA, ownA.GetProperty("x").GetSingle() - 160, ownA.GetProperty("z").GetSingle()) : null;
            var resultA = opA is null ? null : A.Result(resultsA, 90);
            int joinsA = host.Logged("player-joined").Count(l => SessionLifecycle.SeatOf(l) == "A");
            s.Check("GSL5 REJOIN from the main menu, in the same game: the same seat and character at the host's position, one body, live again; A's next move commits",
                rejoinA is { } ra && ra.GetProperty("ownOff").GetSingle() <= 0.05f && worldA is not null && resultA is { } r5 && S(r5, "status") == "Accepted" && joinsA == 2
                    && B(gameA.Log("joined").LastOrDefault(), "rejoin") && Live(gameA),
                $"rejoined and live {timing["gsl.rejoinSeconds"]} s after REJOIN (client clock); own character {(rejoinA is { } r1 ? r1.GetProperty("ownOff").GetSingle() : -1):0.###} units from the host's; "
                    + $"A's move {S(resultA, "status")}; seat A joined {joinsA} times in this host");

            // ---- GSL6: a silent network loss, and back ----
            Thread.Sleep(2000);
            int lostBefore = gameA.Log("connection-lost").Length, reconBefore = Count(gameA, "rejoin-complete", "reconnect"), hostLeftBefore = host.Logged("player-left").Length;
            int frozen = relay.BlackHole();
            var frozenAt = DateTime.UtcNow;
            watch.Restart();
            var lostA = gameA.WaitLog("connection-lost", silence + 15, l => S(l, "reason") == "silent");
            double detected = watch.Elapsed.TotalSeconds;
            var timeoutA = CoopScene.Await(() => host.Logged("player-left").Skip(hostLeftBefore).ToArray(), l => SessionLifecycle.SeatOf(l) == "A", silence + 15);
            double releasedAt = timeoutA is not null ? watch.Elapsed.TotalSeconds : -1;
            // While A is cut off: A's orders are refused locally; B plays on.
            int offlineBefore = gameA.Log("order-offline").Length;
            if (A.Body(nA) is { } bodyA2 && Has(A.Own())) A.Order(bodyA2, A.Own().GetProperty("x").GetSingle() + 120, A.Own().GetProperty("z").GetSingle());
            int resultsB2 = Bp.Results(); var ownB2 = Bp.Own();
            var opB2 = Has(ownB2) && Bp.Body(nB) is { } bodyB2 ? Bp.Order(bodyB2, ownB2.GetProperty("x").GetSingle() - 160, ownB2.GetProperty("z").GetSingle()) : null;
            Shot(gameA, "gsl-A-reconnecting");
            var resultB2 = opB2 is null ? null : Bp.Result(resultsB2, 90);
            var reconA = NewLine(gameA, "rejoin-complete", "reconnect", reconBefore, 120);
            detected = Since(frozenAt, lostA);   // the client's own clock
            double reconnected = Since(frozenAt, reconA);
            timing["gsl.silentLoss"] = $"detected {detected:0.0} s, seat freed {releasedAt:0.0} s, live again {reconnected:0.0} s after the network went away (client clock)";
            s.Check("GSL6 a silent network loss (black-holed both ways): A notices within the heartbeat silence, the host frees the seat, A refuses orders meanwhile and reconnects by itself, verified and live again; B plays on throughout",
                frozen >= 2 && lostA is not null && detected >= silence - 1 && detected <= silence + 4 && timeoutA is { } ta && CoopScene.Str(ta, "reason") == "timeout" && releasedAt <= silence + 6
                    && gameA.Log("order-offline").Length > offlineBefore && resultB2 is { } rb2 && S(rb2, "status") == "Accepted" && reconA is { } rc && rc.GetProperty("ownOff").GetSingle() <= 0.05f && Live(gameA),
                $"{frozen} relayed connections black-holed; {timing["gsl.silentLoss"]}; A's orders while cut off refused locally: {gameA.Log("order-offline").Length - offlineBefore}; B's move meanwhile {S(resultB2, "status")}; "
                    + $"A's character after the reconnection {(reconA is { } r6 ? r6.GetProperty("ownOff").GetSingle() : -1):0.###} units from the host's");

            // ---- GSL7: the host shut down on purpose and started again ----
            int closingA0 = gameA.Log("host-closing").Length, closingB0 = gameB.Log("host-closing").Length;
            int reconA0 = Count(gameA, "rejoin-complete", "reconnect"), reconB0 = Count(gameB, "rejoin-complete", "reconnect");
            var executionBefore = S(gameA.Session(), "execution");
            s.Stop(host);
            var closedA = gameA.WaitLog("connection-lost", 15, l => S(l, "reason") == "host-closed"); var closedB = gameB.WaitLog("connection-lost", 15, l => S(l, "reason") == "host-closed");
            Thread.Sleep(1500);
            string lineB = S(gameB.Session(), "line");
            Shot(gameB, "gsl-B-host-closed");
            int hostExit = host.Exited ? host.ExitCode : -1;
            host.Dispose();
            watch.Restart(); var restartAt = DateTime.UtcNow;
            host = Start("2"); scene = new CoopScene(s, host);
            var listening2 = WaitListening(host);
            var backA = NewLine(gameA, "rejoin-complete", "reconnect", reconA0, 180);
            var backB = NewLine(gameB, "rejoin-complete", "reconnect", reconB0, 180);
            timing["gsl.hostRestartReconnectSeconds"] = $"host listening {ListenedAt(host, restartAt)} s after it was started; A live {Since(restartAt, backA)} s, B live {Since(restartAt, backB)} s (client clocks)";
            var disk = s.Paths.Evidence(name);
            var stA = gameA.Session();
            s.Check("GSL7 a host shut down on purpose: both players are told the host closed the world (not a lost connection); when the host starts again on its port both reconnect by themselves to the committed revision, live",
                gameA.Log("host-closing").Length > closingA0 && gameB.Log("host-closing").Length > closingB0 && closedA is not null && closedB is not null && lineB.Contains("host closed", StringComparison.OrdinalIgnoreCase)
                    && hostExit == 0 && listening2 is not null && backA is { } ba && ba.GetProperty("ownOff").GetSingle() <= 0.05f && backB is { } bb && bb.GetProperty("ownOff").GetSingle() <= 0.05f && L(stA ?? default, "durable") == disk.Revision && S(stA, "execution") != executionBefore
                    && Live(gameA) && Live(gameB),
                $"both told: A {closedA is not null}, B {closedB is not null}; B's status line: \"{lineB}\"; host exit code {hostExit}; {timing["gsl.hostRestartReconnectSeconds"]}, "
                    + $"at revision {L(stA ?? default, "durable")} (committed {disk.Revision}), new execution");

            // ---- GSL8: the host killed, and started again ----
            int reconA1 = Count(gameA, "rejoin-complete", "reconnect"), reconB1 = Count(gameB, "rejoin-complete", "reconnect");
            int closingA1 = gameA.Log("host-closing").Length;
            host.Kill();
            var killedA = gameA.WaitLog("connection-lost", 20, l => S(l, "reason") is "closed" or "reset" && gameA.Log("connection-lost").Length > 0);
            var killedB = gameB.WaitLog("connection-lost", 20, l => S(l, "reason") is "closed" or "reset");
            host.Dispose();
            watch.Restart(); var restart3At = DateTime.UtcNow;
            host = Start("3"); scene = new CoopScene(s, host);
            var listening3 = WaitListening(host);
            var againA = NewLine(gameA, "rejoin-complete", "reconnect", reconA1, 180);
            var againB = NewLine(gameB, "rejoin-complete", "reconnect", reconB1, 180);
            timing["gsl.hostKillReconnectSeconds"] = $"host listening {ListenedAt(host, restart3At)} s after it was started; A live {Since(restart3At, againA)} s, B live {Since(restart3At, againB)} s (client clocks)";
            s.Check("GSL8 a host killed without a word: both clients see the connection close at once, and reconnect by themselves when the host is back",
                killedA is not null && killedB is not null && gameA.Log("host-closing").Length == closingA1 && listening3 is not null
                    && againA is { } ga && ga.GetProperty("ownOff").GetSingle() <= 0.05f && againB is { } gb && gb.GetProperty("ownOff").GetSingle() <= 0.05f && Live(gameA) && Live(gameB),
                $"connection closed: A {S(killedA, "reason")}, B {S(killedB, "reason")}; no closing notice; {timing["gsl.hostKillReconnectSeconds"]}");

            // ---- GSL9: B's character dies; B leaves and rejoins to watch; A plays on ----
            Thread.Sleep(2000);
            var kill = scene.Command("kill", nB);
            var deadB = gameB.WaitLog("seat", 30, l => S(l, "character") is "Dead" or "Deceased");
            int resultsA9 = A.Results(); var ownA9 = A.Own();
            var opA9 = Has(ownA9) && A.Body(nA) is { } bodyA9 ? A.Order(bodyA9, ownA9.GetProperty("x").GetSingle() + 160, ownA9.GetProperty("z").GetSingle()) : null;
            var resultA9 = opA9 is null ? null : A.Result(resultsA9, 90);
            var deceasedB = gameB.WaitLog("seat", 30, l => S(l, "character") == "Deceased");
            string? reachedB = LeaveWorld(gameB, "ButtonA", "title");
            gameB.Open("Multiplayer");
            Shot(gameB, "gsl-B-main-menu-deceased");
            gameB.Click("Rejoin");
            var rejoinB = gameB.WaitLog("rejoin-complete", 180, l => S(l, "kind") == "title-rejoin");
            var worldB2 = gameB.WaitScreen("world", 60);
            var spectator = gameB.WaitLog("spectator-camera", 30);
            Thread.Sleep(2000);
            int admittedBefore = host.Logged("admitted").Length, characterlessBefore = gameB.Log("order-characterless").Length;
            string aOnB = Text(gameB.Send($"crossroads-id {nA}", 10));
            string idA = aOnB.Contains("c:") ? aOnB[aOnB.IndexOf("c:", StringComparison.Ordinal)..].Split('"', ' ', '}')[0] : "";
            if (idA.Length > 0) { gameB.Send("select " + idA, 10); Thread.Sleep(300); gameB.Send("order move 0 0", 10); Thread.Sleep(1500); }
            Shot(gameB, "gsl-B-watching");
            int resultsA10 = A.Results(); var ownA10 = A.Own();
            var opA10 = Has(ownA10) && A.Body(nA) is { } bodyA10 ? A.Order(bodyA10, ownA10.GetProperty("x").GetSingle() - 160, ownA10.GetProperty("z").GetSingle()) : null;
            var resultA10 = opA10 is null ? null : A.Result(resultsA10, 90);
            var joinedDead = gameB.Log("joined").LastOrDefault();
            s.Check("GSL9 B's character dies (committed); B leaves and rejoins from the main menu as a seat without a living character: it watches, its orders are refused and nothing is created; A plays on",
                kill.Status == "Done" && deadB is not null
                    && deceasedB is not null && S(resultA9, "status") == "Accepted" && reachedB == "title" && rejoinB is not null && worldB2 is not null && S(joinedDead, "character") == "Deceased"
                    && spectator is not null && gameB.Log("order-characterless").Length > characterlessBefore && gameB.Log("halted").Length == 0
                    && host.Logged("admitted").Count(l => CoopScene.Str(l, "seat") == "B") == 0 && S(resultA10, "status") == "Accepted",
                $"kill: {kill.Status}; B's seat {S(deadB, "character")} then {S(deceasedB, "character")} (A's commit {S(resultA9, "status")}); B left to {reachedB} and rejoined as {S(joinedDead, "character")}, watching from A's character: {spectator is not null}; "
                    + $"B's order refused: {gameB.Log("order-characterless").Length - characterlessBefore}; A's next move {S(resultA10, "status")}; rejoin verified: {rejoinB is not null}; halts on B: {gameB.Log("halted").Length}"
                    + (gameB.Log("halted").FirstOrDefault() is { ValueKind: JsonValueKind.Object } h9 ? $" ({S(h9, "reason")})" : ""));

            // ---- GSL10: Exit to desktop ----
            int leftBefore10 = host.Logged("player-left").Length;
            string? quit = LeaveWorld(gameB, "ButtonB", "exit", 30);
            var leftB = CoopScene.Await(() => host.Logged("player-left").Skip(leftBefore10).ToArray(), l => SessionLifecycle.SeatOf(l) == "B", 15);
            s.Check("GSL10 Exit to desktop from the Esc menu: the host is told (the seat is freed as 'left', not lost) and the game ends normally",
                quit == "exit" && gameB.ExitCode == 0 && leftB is { } lb && CoopScene.Str(lb, "reason") == "left",
                $"game ended: {quit}, exit code {gameB.ExitCode}; host: {(leftB is { } x10 ? CoopScene.Str(x10, "reason") : "no player-left")}");

            // ---- GSL11: the menus again and again ----
            var cycles = new List<string>();
            for (int i = 0; i < 3; i++)
            {
                int done = Count(gameA, "rejoin-complete", "title-rejoin");
                string? r = LeaveWorld(gameA, "ButtonA", "title");
                gameA.Open("Multiplayer", "Rejoin");
                var back = NewLine(gameA, "rejoin-complete", "title-rejoin", done, 180);
                var w = gameA.WaitScreen("world", 60);
                cycles.Add($"{r}->{(back is not null && w is not null ? "world" : "stuck")}");
            }
            Thread.Sleep(2000);
            var joinsA11 = host.Logged("player-joined").Count(l => SessionLifecycle.SeatOf(l) == "A");
            var leftsA11 = host.Logged("player-left").Count(l => SessionLifecycle.SeatOf(l) == "A");
            var authority = gameA.Log("authority");
            long violations = authority.Length > 0 ? authority.Max(x => L(x, "violations")) : -1;
            s.Check("GSL11 three more Disconnect / REJOIN cycles in the same game: each reaches the main menu and comes back live; seat A has exactly one session; no duplicate or refused join; no authority violation, no halt",
                cycles.All(c => c == "title->world") && joinsA11 - leftsA11 == 1 && gameA.Log("join-refused").Length == 0 && violations == 0 && gameA.Log("halted").Length == 0 && Live(gameA),
                $"cycles: {string.Join(", ", cycles)}; in this host seat A joined {joinsA11} and left {leftsA11} times; refused joins {gameA.Log("join-refused").Length}; authority violations {violations}; halts {gameA.Log("halted").Length}");

            s.Check("GSL12 screenshots written (main menu, Esc menu, rejoin card, reconnecting, host closed, watching)", shots.Count > 0 && shots.All(f => File.Exists(f) && new FileInfo(f).Length > 100_000),
                string.Join(", ", shots.Select(Path.GetFileName)));
            foreach (var (k, v) in timing) s.Measures[k] = v;
        }
        finally
        {
            gameA?.Quit(); gameA?.Dispose(); gameB?.Quit(); gameB?.Dispose();
            relay.Dispose();
            if (!host.Exited) s.Stop(host);
            host.Dispose();
        }
    }
}

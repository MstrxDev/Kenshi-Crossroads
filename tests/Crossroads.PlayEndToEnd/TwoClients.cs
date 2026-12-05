// Kenshi: Crossroads FG3 slice. GPL-3.0-or-later.
// Two real Meitou graphical clients on one host, each driven through Meitou's own agent channel: the same world and NPC population,
// each seat moving while the other stands, both at once, what each client's own world and animation system held of the other's walk,
// ownership at the interface, one client leaving and returning, a host restart, and a rollback that both clients recover from.
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;

namespace Crossroads.Play.Tests;

static class TwoClients
{
    internal static string I(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    internal static float F(JsonElement e, string name) => e.GetProperty(name).GetSingle();
    internal static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();
    internal static bool Has(JsonElement? e) => e is { ValueKind: JsonValueKind.Object };
    internal static bool Has(JsonElement e) => e.ValueKind == JsonValueKind.Object;
    internal static Vector3 Pos(JsonElement row) => new(F(row, "x"), F(row, "y"), F(row, "z"));
    static bool IsResult(JsonElement l) => l.GetProperty("kind").GetString() == "result";

    /// <summary>One seat's client: the process, its person number, and how many final answers it has had.</summary>
    internal sealed class Player(GameClient game, string seat, ulong number, ulong other)
    {
        public GameClient Game => game; public string Seat => seat; public ulong Number => number; public ulong Other => other;
        public JsonElement Own() => game.Log("applied").LastOrDefault();
        public JsonElement Peer() => game.Log("peer").LastOrDefault(p => p.GetProperty("n").GetUInt64() == other);
        public int Epoch() => game.Log("world").Length;
        public int Results() => game.Log("host").Count(IsResult);
        /// <summary>This client's id (c:slot.generation) for a person's body in its own world.</summary>
        public string? Body(ulong person)
        {
            var own = game.Log("own").LastOrDefault();
            if (!Has(own)) return null;
            foreach (var entry in own.GetProperty("squad").EnumerateArray())
                if (entry[0].GetUInt64() == person) return $"c:{entry[1].GetInt32()}.{entry[2].GetInt32()}";
            return null;
        }
        /// <summary>Selects, orders a move through the game's own order command, and returns the forwarded operation (null when nothing was forwarded).</summary>
        public Guid? Order(string select, float x, float z)
        {
            int before = game.Log("forwarded").Length;
            game.Send("select " + select);
            Thread.Sleep(250);   // the world applies a select on its next tick
            game.Send($"order move {I(x)} {I(z)}", 10);
            var until = Stopwatch.StartNew();
            while (until.Elapsed.TotalSeconds < 6)
            {
                var all = game.Log("forwarded");
                if (all.Length > before) return all[^1].GetProperty("operation").GetGuid();
                Thread.Sleep(100);
            }
            return null;
        }
        public JsonElement? Result(int before, double seconds = 120)
        {
            var until = Stopwatch.StartNew();
            while (until.Elapsed.TotalSeconds < seconds && !game.Exited)
            {
                var all = game.Log("host").Where(IsResult).ToArray();
                if (all.Length > before) return all[before];
                Thread.Sleep(200);
            }
            return null;
        }
    }

    /// <summary>Two orders as close together as the agent channels allow: both selections first, then the two order commands back to back.</summary>
    internal static (Guid? First, Guid? Second) Pair(Player first, float x1, float z1, Player second, float x2, float z2)
    {
        int f0 = first.Game.Log("forwarded").Length, s0 = second.Game.Log("forwarded").Length;
        first.Game.Send("select " + (first.Body(first.Number) ?? "--none")); second.Game.Send("select " + (second.Body(second.Number) ?? "--none"));
        Thread.Sleep(300);
        first.Game.Send($"order move {I(x1)} {I(z1)}", 10); second.Game.Send($"order move {I(x2)} {I(z2)}", 10);
        Guid? One(Player p, int before)
        {
            var until = Stopwatch.StartNew();
            while (until.Elapsed.TotalSeconds < 6)
            {
                var all = p.Game.Log("forwarded");
                if (all.Length > before) return all[^1].GetProperty("operation").GetGuid();
                Thread.Sleep(100);
            }
            return null;
        }
        return (One(first, f0), One(second, s0));
    }

    internal static JsonElement Arrived(HostProcess host, Guid? operation, double seconds = 30)
    {
        var until = Stopwatch.StartNew();
        while (operation is not null && until.Elapsed.TotalSeconds < seconds)
        {
            var hit = host.Logged("arrived").FirstOrDefault(a => a.GetProperty("operation").GetGuid() == operation);
            if (Has(hit)) return hit;
            Thread.Sleep(200);
        }
        return default;
    }

    /// <summary>How one client's world held one body during a host walk: tick-for-tick agreement, and the game's own locomotion animation.</summary>
    internal static (bool Ok, string Text, Graphical.Walk? Walk) Seen(JsonElement arrived, Player viewer, ulong person)
    {
        if (!Has(arrived)) return (false, "no host walk", null);
        string kind = person == viewer.Number ? "applied" : "peer";
        var walk = Graphical.Compare(arrived, viewer.Game, viewer.Epoch(), kind, person);
        long lastMoving = walk.Path.Where(p => p.Value[5] > 0).Select(p => p.Key).DefaultIfEmpty(walk.LastTick).Max();
        var rows = walk.Applied.Where(a => L(a, "ht") <= lastMoving && F(a, "speed") > 1).ToArray();
        int walking = rows.Count(a => Graphical.Locomotion(a) >= 0.5f);
        var later = viewer.Game.Log(kind).Where(a => a.GetProperty("n").GetUInt64() == person && a.GetProperty("epoch").GetInt32() == viewer.Epoch() && L(a, "ht") > walk.LastTick + 60).ToArray();
        bool rests = later.Length > 0 && later.All(a => Graphical.Locomotion(a) < 0.05f && F(a, "speed") == 0);
        bool ok = walk.Fresh >= walk.Path.Count * 0.85 && walk.Ordered && walk.WorstPosition <= 0.05f && walk.WorstYaw <= 0.001f && walk.WorstSpeed <= 0.01f && walk.MovingTicks >= 10
            && walking >= Math.Min(10, rows.Length * 0.6) && rows.Length >= 8 && rests && walk.MaxClientStep <= walk.MaxHostStep * 2.5f + 0.01f;
        return (ok, $"{walk.Fresh}/{walk.Path.Count} walk ticks applied in order, worst position {walk.WorstPosition:0.0000}, facing {walk.WorstYaw:0.0000}, speed {walk.WorstSpeed:0.000}; walking clips lead on {walking} of {rows.Length} moving ticks, "
            + $"gone afterwards: {rests}; largest step {walk.MaxClientStep:0.00} (host {walk.MaxHostStep:0.00})", walk);
    }

    /// <summary>The largest distance a body was from where it stood, on one client, over the host ticks of somebody else's walk.</summary>
    static float Stood(JsonElement arrived, Player viewer, ulong person)
    {
        if (!Has(arrived)) return float.NaN;
        var path = arrived.GetProperty("path").EnumerateArray().Select(p => (long)p[0].GetSingle()).ToArray();
        var rows = viewer.Game.Log(person == viewer.Number ? "applied" : "peer").Where(a => a.GetProperty("n").GetUInt64() == person && a.GetProperty("epoch").GetInt32() == viewer.Epoch()
            && L(a, "ht") >= path.Min() && L(a, "ht") <= path.Max()).ToArray();
        return rows.Length == 0 ? float.NaN : rows.Max(r => Vector3.Distance(Pos(r), Pos(rows[0])));
    }

    /// <summary>
    /// C11 A6 closure: every placement a client logged tied to the host's own one-tick step (PlacementMatch): the same person, the same execution,
    /// a step between the two frames the client applied, observed at consecutive ticks with every tick of the window observed by the host (its
    /// record now sees every engine tick, a commit's hold tick included), consistent with what the client showed, each step used once. Waits up to
    /// 10 s for the host's coverage statement to reach the last placement.
    /// </summary>
    internal static List<(Placement? P, PlacementVerdict Verdict, HostStepRow? Step, string Why)> Placements(JsonElement[] snaps, HostProcess host)
    {
        var ps = snaps.Select(Placement.Of).ToArray();
        long need = ps.Where(p => p is not null).Select(p => p!.Value.Ht).DefaultIfEmpty(-1).Max();
        for (int i = 0; i < 40 && need >= 0 && !host.Logged("host-steps").Any(l => l.GetProperty("lastTick").GetInt64() >= need); i++) Thread.Sleep(250);
        return PlacementMatch.Classify(ps, PlacementMatch.Steps(host), PlacementMatch.Coverage(host));
    }

    internal static bool HostMade(JsonElement[] snaps, HostProcess host) => Placements(snaps, host).All(v => v.Verdict == PlacementVerdict.Matched);

    /// <summary>
    /// No authority violation, live, and no placement the client made on its own: every placement (a body shown at a new spot without a walk) is
    /// a step the host's own world made in one tick (PlacementMatch), never a gap in what the client was sent.
    /// C11 A6: Meitou v0.23.2's walkers step down a 62-unit ledge in one tick (three Ninja Guards going to their guard node at The Hub, host ticks
    /// 1815, 2612 and 4107 of the play world); the previous pin's walkers made no such step in these scenes. The rule is GFX5's since FG5.
    /// </summary>
    internal static bool Clean(Player p, out string text, HostProcess host)
    {
        var a = p.Game.Authority(); var snaps = p.Game.Log("snap");
        var verdicts = Placements(snaps, host);
        bool hostMade = verdicts.All(v => v.Verdict == PlacementVerdict.Matched);
        text = Has(a) ? $"{p.Seat}: violations {L(a!.Value, "violations")}, placements {L(a.Value, "snaps")}{(snaps.Length == 0 ? "" : hostMade ? " (each one a one-tick step of the host's own)" : " (NOT all of them the host's own: " + PlacementMatch.Summary(verdicts) + ")")}, phase {a.Value.GetProperty("phase").GetString()}" : $"{p.Seat}: no authority line";
        // The summary line comes every 150 ticks, each placement row at once: every counted placement has its row (rows are logged up to 20).
        return Has(a) && L(a!.Value, "violations") == 0 && hostMade && snaps.Length >= Math.Min(L(a.Value, "snaps"), 20) && a.Value.GetProperty("phase").GetString() == "Live";
    }

    internal static Player? Boot(Suite s, string dir, int port, string seat, out double? seconds, params (string, string)[] environment)
    {
        var instance = s.Instance; bool a = seat == "A";
        var game = new GameClient(s.Paths, Path.Combine(s.OutDir, dir), port, a ? instance.Invite : instance.InviteB, true, [("CROSSROADS_SEAT", seat), .. environment]);
        seconds = game.Boot();
        return new Player(game, seat, a ? Seating.NumberA : Seating.NumberB, a ? Seating.NumberB : Seating.NumberA);
    }

    public static void Run(Suite s)
    {
        var paths = s.Paths; var instance = s.Instance; var measures = s.Measures;
        var shots = new List<string>();
        void Screenshot(Player p, string name) { string file = Path.Combine(s.OutDir, name + ".png"); shots.Add(file); p.Game.Send("screenshot " + file, 20); }
        void Camera(Player p, Vector3 at) => p.Game.Send($"camera set --pos {I(at.X)} {I(at.Z)} --zoom 220", 5);
        float ax = s.OffsetA.X, az = s.OffsetA.Z, bx = s.OffsetB.X, bz = s.OffsetB.Z;
        float[] committedA = [], committedB = [];
        float[] SeatAt(JsonElement line, string seat) => [.. line.GetProperty("seats").EnumerateArray().First(x => x.GetProperty("seat").GetString() == seat).GetProperty("at").EnumerateArray().Select(v => v.GetSingle())];

        // =============== A. two clients on one world ===============
        string name = s.Clone("g2"); int port = s.NextPort();
        using (var host = new HostProcess(paths, name, port, Path.Combine(s.OutDir, name + "-host.log")))
        {
            if (host.Wait("listening", 180) is null) { s.Check("GFX2.0 host", false, host.Errors); return; }
            var A = Boot(s, "client-A", port, "A", out var bootA)!; using var gameA = A.Game;
            var B = Boot(s, "client-B", port, "B", out var bootB)!; using var gameB = B.Game;
            var joinedA = gameA.Log("joined").FirstOrDefault(); var joinedB = gameB.Log("joined").FirstOrDefault();
            s.Check("GFX2.1 two real Meitou clients joined the same world, one seat each", bootA is not null && bootB is not null && Has(joinedA) && Has(joinedB)
                && joinedA.GetProperty("seat").GetString() == "A" && joinedB.GetProperty("seat").GetString() == "B" && joinedA.GetProperty("person").GetString()!.EndsWith(":" + Seating.NumberA)
                && joinedB.GetProperty("person").GetString()!.EndsWith(":" + Seating.NumberB) && joinedA.GetProperty("digest").GetString() == joinedB.GetProperty("digest").GetString()
                && L(joinedA, "revision") == 0 && L(joinedB, "revision") == 0 && host.Logged("state-subscribed").Length == 2
                && gameA.Log("gate").FirstOrDefault() is { ValueKind: JsonValueKind.Object } ga && ga.GetProperty("installed").GetBoolean()
                && gameB.Log("gate").FirstOrDefault() is { ValueKind: JsonValueKind.Object } gb && gb.GetProperty("installed").GetBoolean(),
                bootA is { } ba && bootB is { } bb ? $"world screens after {ba:0} s and {bb:0} s; both verified the same checkpoint digest at revision 0 and loaded it with the game's own loader; seat A is person {Seating.NumberA}, seat B is person {Seating.NumberB}; "
                    + "the simulation gate is installed in both" : $"a client did not reach the world screen (A: {bootA}, B: {bootB})");
            if (bootA is null || bootB is null) return;
            measures["two.bootSecondsA"] = Math.Round(bootA.Value, 1); measures["two.bootSecondsB"] = Math.Round(bootB.Value, 1);
            gameA.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0); gameB.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
            Thread.Sleep(12000);

            // The same NPC population on both clients, at one host tick, against the host's own record of that tick.
            var hostSamples = host.Logged("frame-sample").ToDictionary(x => L(x, "tick"));
            var samplesB = gameB.Log("people").ToDictionary(p => L(p, "ht"));
            var sampleA = gameA.Log("people").LastOrDefault(p => hostSamples.ContainsKey(L(p, "ht")) && samplesB.ContainsKey(L(p, "ht")));
            if (Has(sampleA))
            {
                long tick = L(sampleA, "ht");
                Dictionary<ulong, (string Name, float X, float Z)> Of(JsonElement e) => e.GetProperty("people").EnumerateArray().ToDictionary(p => p[0].GetUInt64(), p => (p[1].GetString()!, p[2].GetSingle(), p[3].GetSingle()));
                var hs = Of(hostSamples[tick]); var ca = Of(sampleA); var cb = Of(samplesB[tick]);
                var seatsAt = new[] { hs[Seating.NumberA], hs[Seating.NumberB] };
                var near = hs.Where(p => seatsAt.Any(c => Vector2.Distance(new(p.Value.X, p.Value.Z), new(c.X, c.Z)) <= 3000)).Select(p => p.Key).ToArray();
                float Worst(Dictionary<ulong, (string Name, float X, float Z)> c) => c.Where(p => hs.ContainsKey(p.Key)).Max(p => Vector2.Distance(new(p.Value.X, p.Value.Z), new(hs[p.Key].X, hs[p.Key].Z)));
                int foreign = ca.Keys.Count(k => !hs.ContainsKey(k)) + cb.Keys.Count(k => !hs.ContainsKey(k));
                int unkeyed = sampleA.GetProperty("unkeyed").GetInt32() + samplesB[tick].GetProperty("unkeyed").GetInt32();
                bool names = near.All(k => ca.TryGetValue(k, out var x) && cb.TryGetValue(k, out var y) && x.Name == hs[k].Name && y.Name == hs[k].Name);
                bool sameSet = ca.Keys.Where(near.Contains).Order().SequenceEqual(cb.Keys.Where(near.Contains).Order());
                s.Check("GFX2.2 both clients show the same NPC population as the host", near.Length >= 10 && names && sameSet && foreign == 0 && unkeyed == 0 && Worst(ca) <= 0.05f && Worst(cb) <= 0.05f,
                    $"host tick {tick}: all {near.Length} host characters within 3000 units of a seat are on both clients under the same person number and name ({ca.Count} and {cb.Count} of {hs.Count} streamed characters matched); "
                    + $"worst position difference {Worst(ca):0.0000} on A, {Worst(cb):0.0000} on B; characters unknown to the host: {foreign}; without a person key: {unkeyed}");
                measures["two.near"] = near.Length; measures["two.matchedA"] = ca.Count; measures["two.matchedB"] = cb.Count; measures["two.hostPeople"] = hs.Count;
            }
            else s.Check("GFX2.2 both clients show the same NPC population as the host", false, "no host tick sampled by the host and both clients");

            var ownA = Pos(A.Own()); var ownB = Pos(B.Own());
            s.Check("GFX2.3 each client's camera opens on its own character", Has(gameA.Log("camera").FirstOrDefault()) && Has(gameB.Log("camera").FirstOrDefault())
                && Vector2.Distance(new(F(gameA.Log("camera")[0], "x"), F(gameA.Log("camera")[0], "z")), new(ownA.X, ownA.Z)) <= 1 && Vector2.Distance(new(F(gameB.Log("camera")[0], "x"), F(gameB.Log("camera")[0], "z")), new(ownB.X, ownB.Z)) <= 1
                && Vector3.Distance(ownA, ownB) > 1, $"client A's camera was placed on person {Seating.NumberA}, client B's on person {Seating.NumberB}; the two stand {Vector3.Distance(ownA, ownB):0.0} units apart");
            var middle = (ownA + ownB) / 2;
            Camera(A, middle); Camera(B, middle);
            Thread.Sleep(1500);
            Screenshot(A, "two-A-at-rest"); Screenshot(B, "two-B-at-rest");

            // ---- seat A moves, seat B stands ----
            int rA = A.Results(), rB = B.Results();
            var op = A.Order(A.Body(A.Number) ?? "--none", ownA.X + ax, ownA.Z + az);
            var done = A.Result(rA); var walkHost = Arrived(host, op);
            Thread.Sleep(3500);
            var onA = Seen(walkHost, A, A.Number); var onB = Seen(walkHost, B, A.Number);
            float stoodB = MathF.Max(Stood(walkHost, B, B.Number), Stood(walkHost, A, B.Number));
            var disk = paths.Evidence(name);
            s.Check("GFX2.4 seat A moves, seat B stands: both clients show A's walk tick for tick, with the game's own animation", op is not null && done is { } d1 && d1.GetProperty("status").GetString() == "Accepted"
                && onA.Ok && onB.Ok && stoodB <= 0.05f && disk is { Revision: 1, Receipts: 1, Head: 1 } && gameB.Log("forwarded").Length == 0,
                $"result {done?.GetProperty("status")}, revision {disk.Revision}. On client A (its own character): {onA.Text}. On client B (the other player's character): {onB.Text}. B's character moved {stoodB:0.0000} units on either client");
            measures["two.walkA.onA"] = onA.Text; measures["two.walkA.onB"] = onB.Text;

            // ---- seat B moves, seat A stands ----
            rB = B.Results();
            op = B.Order(B.Body(B.Number) ?? "--none", ownB.X + bx, ownB.Z + bz);
            done = B.Result(rB); walkHost = Arrived(host, op);
            Thread.Sleep(3500);
            onB = Seen(walkHost, B, B.Number); onA = Seen(walkHost, A, B.Number);
            float stoodA = MathF.Max(Stood(walkHost, A, A.Number), Stood(walkHost, B, A.Number));
            disk = paths.Evidence(name);
            s.Check("GFX2.5 seat B moves, seat A stands: both clients show B's walk tick for tick, with the game's own animation", op is not null && done is { } d2 && d2.GetProperty("status").GetString() == "Accepted"
                && onA.Ok && onB.Ok && stoodA <= 0.05f && disk is { Revision: 2, Receipts: 2, Head: 2 },
                $"result {done?.GetProperty("status")}, revision {disk.Revision}. On client B (its own character): {onB.Text}. On client A (the other player's character): {onA.Text}. A's character moved {stoodA:0.0000} units on either client");
            measures["two.walkB.onB"] = onB.Text; measures["two.walkB.onA"] = onA.Text;

            // ---- both at once: B the long way back, A a short way back; A arrives first and must wait ----
            var nowA = Pos(A.Own()); var nowB = Pos(B.Own());
            Camera(A, (nowA + nowB) / 2); Camera(B, (nowA + nowB) / 2);
            Thread.Sleep(1000);
            rA = A.Results(); rB = B.Results(); int arrivedBefore = gameA.Log("host").Count(l => l.GetProperty("kind").GetString() == PlayWire.ArrivedKind);
            var (opB, opA) = Pair(B, ownB.X, ownB.Z, A, nowA.X - ax / 3, nowA.Z - az / 3);
            var doneA = A.Result(rA); var doneB = B.Result(rB);
            var hostA = Arrived(host, opA); var hostB = Arrived(host, opB);
            Thread.Sleep(3500);
            var aOnA = Seen(hostA, A, A.Number); var aOnB = Seen(hostA, B, A.Number); var bOnB = Seen(hostB, B, B.Number); var bOnA = Seen(hostB, A, B.Number);
            disk = paths.Evidence(name); var group = paths.Group(name);
            var provisional = gameA.Log("host").Where(l => l.GetProperty("kind").GetString() == PlayWire.ArrivedKind).Skip(arrivedBefore).FirstOrDefault();
            var committed = host.Logged("committed").LastOrDefault();
            bool overlapped = Has(hostA) && Has(hostB) && host.Logged("admitted").Any(x => opA is not null && x.GetProperty("operation").GetGuid() == opA && x.GetProperty("inFlight").GetInt32() == 2);
            s.Check("GFX2.6 both characters move at the same time and are committed together", opA is not null && opB is not null && overlapped && doneA is { } da && doneB is { } db
                && da.GetProperty("status").GetString() == "Accepted" && db.GetProperty("status").GetString() == "Accepted" && L(da, "receiptRevision") == 3 && L(db, "receiptRevision") == 3
                && Has(provisional) && provisional.GetProperty("receipt").ValueKind == JsonValueKind.Null && disk is { Revision: 3, Receipts: 4, Head: 3, Pending: null } && group.HeadGroup.Length == 2,
                $"A was admitted while B was walking; A arrived first and got `arrived` (no receipt); then both got Accepted with receipts at revision {disk.Revision}; on disk {disk.Receipts} receipts, the last two in one revision");
            s.Check("GFX2.7 each client shows both simultaneous walks", aOnA.Ok && aOnB.Ok && bOnB.Ok && bOnA.Ok,
                $"A's walk on client A: {aOnA.Text}. A's walk on client B: {aOnB.Text}. B's walk on client B: {bOnB.Text}. B's walk on client A: {bOnA.Text}");
            measures["two.both.aOnA"] = aOnA.Text; measures["two.both.aOnB"] = aOnB.Text; measures["two.both.bOnB"] = bOnB.Text; measures["two.both.bOnA"] = bOnA.Text;
            if (Has(committed)) { measures["two.groupHoldMs"] = committed.GetProperty("holdMs").ToString(); measures["two.groupWaitedMs"] = committed.GetProperty("waitedMs").ToString(); measures["two.containerBytes"] = committed.GetProperty("containerBytes").ToString(); }
            var progress = host.Logged("world-advancing").LastOrDefault(x => x.GetProperty("clients").GetInt32() == 2);
            if (Has(progress)) foreach (string key in new[] { "tickAvgMs", "tickP99Ms", "tickMaxMs", "streamed", "frameBytesPerSecond" }) measures["two.host." + key] = progress.GetProperty(key).ToString();
            foreach (var p in new[] { A, B })
                if (p.Game.Authority() is { } stats) foreach (string key in new[] { "frames", "holds", "skipped", "dropped", "snaps", "violations", "maxStep" }) measures[$"two.client{p.Seat}.{key}"] = stats.GetProperty(key).ToString();
            bool cleanA = Clean(A, out string textA, host), cleanB = Clean(B, out string textB, host);
            s.Check("GFX2.8 no local movement and no teleport on either client", cleanA && cleanB, textA + "; " + textB);

            // ---- ownership at the interface: seat A's player selects seat B's character and orders it ----
            int admittedBefore = host.Logged("admitted").Length; int forwardedBefore = gameA.Log("forwarded").Length;
            var restB = Pos(A.Peer());
            var notOwn = A.Order(A.Body(B.Number) ?? "--none", restB.X + bx / 2, restB.Z + bz / 2);
            Thread.Sleep(3000);
            s.Check("GFX2.9 a client cannot order the other seat's character", A.Body(B.Number) is not null && notOwn is null && gameA.Log("order-not-own").Length == 1 && gameA.Log("forwarded").Length == forwardedBefore
                && host.Logged("admitted").Length == admittedBefore && Vector3.Distance(Pos(A.Peer()), restB) <= 0.05f && Vector3.Distance(Pos(B.Own()), restB) <= 0.05f
                && gameA.Log("notice").Any(n => n.GetProperty("text").GetString()!.Contains("other player")),
                "client A selected B's character and gave a move order: dropped at the client with a notice, nothing forwarded, nothing admitted by the host; B's character did not move on either client");

            // ---- seat B's client leaves; seat A continues, with the whole squad selected (only its own character is ordered) ----
            gameB.Quit();
            var left = host.Wait("player-left", 20);
            nowA = Pos(A.Own()); rA = A.Results(); admittedBefore = host.Logged("admitted").Length;
            var soloOp = A.Order("--squad", nowA.X + ax / 3, nowA.Z + az / 3);
            foreach (int i in new[] { 1, 2 }) { Thread.Sleep(350); Screenshot(A, "two-A-walking-alone-" + i); }
            var solo = A.Result(rA);
            Thread.Sleep(3000);
            disk = paths.Evidence(name);
            var admittedSolo = host.Logged("admitted").Skip(admittedBefore).ToArray();
            bool cleanAlone = Clean(A, out textA, host);
            s.Check("GFX2.10 one client leaves, the other plays on", left is not null && soloOp is not null && solo is { } so && so.GetProperty("status").GetString() == "Accepted" && disk is { Revision: 4, Receipts: 5, Head: 4 }
                && admittedSolo.Length == 1 && admittedSolo[0].GetProperty("seat").GetString() == "A" && Vector3.Distance(Pos(A.Peer()), restB) <= 0.05f && cleanAlone,
                $"client B quit; client A, with both squad members selected, ordered a move: one operation admitted, for seat A's character only; {solo?.GetProperty("status")} at revision {disk.Revision}; B's character stayed; {textA}");

            // ---- seat B returns in a new client process ----
            var B2 = Boot(s, "client-B-returned", port, "B", out var bootB2)!; using var gameB2 = B2.Game;
            if (bootB2 is null) { s.Check("GFX2.11 the returning client", false, "the client did not reach the world screen"); return; }
            gameB2.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
            Thread.Sleep(6000);
            var rejoined = gameB2.Log("joined").FirstOrDefault(); var back = B2.Own();
            rB = B2.Results();
            var returnOp = B2.Order(B2.Body(B2.Number) ?? "--none", restB.X + bx / 3, restB.Z + bz / 3);
            var returned = B2.Result(rB); var returnWalk = Arrived(host, returnOp);
            Thread.Sleep(3500);
            var seenByA = Seen(returnWalk, A, B.Number);
            disk = paths.Evidence(name);
            s.Check("GFX2.11 reconnection: the same seat, the same character, playable again", Has(rejoined) && rejoined.GetProperty("person").GetString() == joinedB.GetProperty("person").GetString()
                && rejoined.GetProperty("session").GetGuid() != joinedB.GetProperty("session").GetGuid() && L(rejoined, "revision") == 4 && Has(back) && Vector3.Distance(Pos(back), restB) <= 0.05f
                && returned is { } rt && rt.GetProperty("status").GetString() == "Accepted" && seenByA.Ok && disk is { Revision: 5, Receipts: 6, Head: 5 },
                $"a new client process joined seat B as the same person with a new session at revision {(Has(rejoined) ? L(rejoined, "revision") : -1)}; its character stands {(Has(back) ? Vector3.Distance(Pos(back), restB) : float.NaN):0.0000} units from where it was left; "
                + $"its next order: {returned?.GetProperty("status")} at revision {disk.Revision}; on client A: {seenByA.Text}");
            Screenshot(A, "two-A-after-return"); Screenshot(B2, "two-B-after-return");
            var last = host.Logged("committed").LastOrDefault();
            if (Has(last)) { committedA = SeatAt(last, "A"); committedB = SeatAt(last, "B"); }

            // Host timing over the whole session, per report window (300 ticks): the real tick rate and the whole step under the host gate.
            var windows = host.Logged("world-advancing").Where(x => x.TryGetProperty("window", out _)).Select(x => (Clients: x.GetProperty("clients").GetInt32(), W: x.GetProperty("window"))).ToArray();
            foreach (int clients in new[] { 1, 2 })
            {
                var of = windows.Where(x => x.Clients == clients).Select(x => x.W).ToArray();
                if (of.Length == 0) continue;
                measures[$"two.host.windows.{clients}client"] = of.Length;
                measures[$"two.host.hz.{clients}client"] = $"min {of.Min(x => x.GetProperty("hz").GetDouble()):0.0}, mean {of.Average(x => x.GetProperty("hz").GetDouble()):0.0}";
                measures[$"two.host.stepMs.{clients}client"] = $"mean {of.Average(x => x.GetProperty("stepAvgMs").GetDouble()):0.00}, worst p99 {of.Max(x => x.GetProperty("stepP99Ms").GetDouble()):0.0}, max {of.Max(x => x.GetProperty("stepMaxMs").GetDouble()):0}";
                measures[$"two.host.lateSteps.{clients}client"] = $"{of.Sum(x => x.GetProperty("lateSteps").GetInt32())} of {of.Sum(x => x.GetProperty("ticks").GetInt64())} (of which commits: {of.Sum(x => x.GetProperty("commits").GetInt64())})";
            }
            measures["two.host.commitHoldsMs"] = host.Logged("committed").Select(x => x.GetProperty("holdMs").GetDouble()).ToArray();

            // ---- the host goes away: both clients stop visibly ----
            s.Stop(host);
            // C11 A4: a host shut down on purpose says so first; each client shows "the host closed the world", stops being live (orders refused, the
            // world gated) and waits to reconnect, instead of halting for good (docs/c11-session-lifecycle.md).
            var haltA = gameA.WaitLog("connection-lost", 30, l => l.GetProperty("reason").GetString() == "host-closed");
            var haltB = gameB2.WaitLog("connection-lost", 30, l => l.GetProperty("reason").GetString() == "host-closed");
            string linkA = gameA.Session() is { } sa ? sa.GetProperty("link").GetString()! : "?", linkB = gameB2.Session() is { } sb ? sb.GetProperty("link").GetString()! : "?";
            s.Check("GFX2.12 when the host stops, both clients stop being live", haltA is not null && haltB is not null && linkA == "Lost" && linkB == "Lost" && host.Exited && host.ExitCode == 0,
                $"host exit code {(host.Exited ? host.ExitCode : -1)}; client A: {haltA?.GetProperty("reason").GetString()}, {linkA}; client B: {haltB?.GetProperty("reason").GetString()}, {linkB}");
            gameA.Quit(); gameB2.Quit();
        }

        // =============== B. a fresh host process and fresh clients ===============
        port = s.NextPort();
        using (var host = new HostProcess(paths, name, port, Path.Combine(s.OutDir, name + "-host.log")))
        {
            if (host.Wait("listening", 180) is null) { s.Check("GFX2.13 fresh host", false, host.Errors); return; }
            var loaded = host.Logged("world-loaded").LastOrDefault();
            float[] seatA = Has(loaded) ? SeatAt(loaded, "A") : [], seatB = Has(loaded) ? SeatAt(loaded, "B") : [];
            var A = Boot(s, "client-A-restart", port, "A", out var bootA)!; using var gameA = A.Game;
            var B = Boot(s, "client-B-restart", port, "B", out var bootB)!; using var gameB = B.Game;
            if (bootA is null || bootB is null) { s.Check("GFX2.13 host restart", false, "a client did not reach the world screen"); return; }
            gameA.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0); gameB.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
            Thread.Sleep(8000);
            bool Same(float[] x, float[] y) => x.Length == 4 && y.Length == 4 && Vector3.Distance(new(x[0], x[1], x[2]), new(y[0], y[1], y[2])) <= 0.001f && MathF.Abs(x[3] - y[3]) <= 0.001f;
            bool At(JsonElement row, float[] seat) => Has(row) && seat.Length == 4 && Vector3.Distance(Pos(row), new(seat[0], seat[1], seat[2])) <= 0.05f && MathF.Abs(F(row, "yaw") - seat[3]) <= 0.001f;
            var disk = paths.Evidence(name);
            s.Check("GFX2.13 host restart: the durable world, both characters and both seats are restored", Same(seatA, committedA) && Same(seatB, committedB) && disk is { Revision: 5, Receipts: 6, Head: 5, Pending: null }
                && L(gameA.Log("joined")[0], "revision") == 5 && L(gameB.Log("joined")[0], "revision") == 5 && At(A.Own(), committedA) && At(B.Own(), committedB) && At(A.Peer(), committedB) && At(B.Peer(), committedA)
                && Clean(A, out _, host) && Clean(B, out _, host),
                committedA.Length == 4 && committedB.Length == 4 ? $"a fresh host loads revision {disk.Revision} with A at {I(committedA[0])},{I(committedA[2])} facing {committedA[3]:0.000} and B at {I(committedB[0])},{I(committedB[2])} facing {committedB[3]:0.000}, as committed; "
                    + "fresh clients join at that revision and each shows its own and the other's character at those positions and facings" : "no committed seat record");
            Screenshot(A, "two-A-after-restart");
            gameA.Quit(); gameB.Quit();
            s.Stop(host);
        }

        // =============== C. a rollback with two clients: both reload the verified checkpoint and resume ===============
        name = s.Clone("g2r"); port = s.NextPort();
        using (var host = new HostProcess(paths, name, port, Path.Combine(s.OutDir, name + "-host.log"), fault: "throw:after-capture"))
        {
            if (host.Wait("listening", 180) is null) { s.Check("GFX2.14 host", false, host.Errors); return; }
            var A = Boot(s, "client-A-rollback", port, "A", out var bootA)!; using var gameA = A.Game;
            var B = Boot(s, "client-B-rollback", port, "B", out var bootB)!; using var gameB = B.Game;
            if (bootA is null || bootB is null) { s.Check("GFX2.14 rollback", false, "a client did not reach the world screen"); return; }
            gameA.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0); gameB.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
            Thread.Sleep(10000);
            var startA = Pos(A.Own()); var startB = Pos(B.Own());
            int rA = A.Results(), rB = B.Results();
            var (opB, opA) = Pair(B, startB.X + bx, startB.Z + bz, A, startA.X + ax / 3, startA.Z + az / 3);
            var failA = A.Result(rA); var failB = B.Result(rB);
            var completeA = gameA.WaitLog("resync-complete", 240); var completeB = gameB.WaitLog("resync-complete", 240);
            Thread.Sleep(6000);
            var disk = paths.Evidence(name); var sent = host.Logged("resync-sent").FirstOrDefault();
            bool liveA = Clean(A, out string textA, host), liveB = Clean(B, out string textB, host);
            s.Check("GFX2.14 a failed joint commit rolls both back; both clients reload the verified checkpoint and resume", opA is not null && opB is not null
                && failA is { } fa && fa.GetProperty("status").GetString() == "NotCommitted" && failB is { } fb && fb.GetProperty("status").GetString() == "NotCommitted" && Has(sent)
                && completeA is { } ca && completeB is { } cb && ca.GetProperty("execution").GetGuid() == sent.GetProperty("execution").GetGuid() && cb.GetProperty("execution").GetGuid() == sent.GetProperty("execution").GetGuid()
                && gameA.Log("halted").Length == 0 && gameB.Log("halted").Length == 0 && A.Epoch() == 2 && B.Epoch() == 2 && disk is { Revision: 0, Receipts: 0, Head: 0 }
                && Vector3.Distance(Pos(A.Own()), startA) <= 0.3f && Vector3.Distance(Pos(B.Own()), startB) <= 0.3f && Vector3.Distance(Pos(A.Peer()), startB) <= 0.3f && Vector3.Distance(Pos(B.Peer()), startA) <= 0.3f && liveA && liveB,
                completeA is { } xa && completeB is { } xb ? $"A: {failA?.GetProperty("status")}, B: {failB?.GetProperty("status")}; both clients verified and loaded the committed revision 0 through the game's own load path "
                    + $"(live again after {xa.GetProperty("totalMs")} ms and {xb.GetProperty("totalMs")} ms); on each client both characters are back where they stood; {textA}; {textB}"
                    : $"no resync on a client (A: {completeA is not null}, B: {completeB is not null}); results {failA?.GetProperty("status")}, {failB?.GetProperty("status")}");
            if (completeA is { } ta && completeB is { } tb) { measures["two.resyncMsA"] = ta.GetProperty("totalMs").GetDouble(); measures["two.resyncMsB"] = tb.GetProperty("totalMs").GetDouble(); }
            if (completeA is null || completeB is null) return;
            Screenshot(A, "two-A-after-rollback"); Screenshot(B, "two-B-after-rollback");

            // The same two orders again, on the recovered world.
            rA = A.Results(); rB = B.Results();
            (opB, opA) = Pair(B, startB.X + bx, startB.Z + bz, A, startA.X + ax / 3, startA.Z + az / 3);
            var okA = A.Result(rA); var okB = B.Result(rB);
            var hostA = Arrived(host, opA); var hostB = Arrived(host, opB);
            Thread.Sleep(3500);
            var aOnB = Seen(hostA, B, A.Number); var bOnA = Seen(hostB, A, B.Number);
            disk = paths.Evidence(name);
            s.Check("GFX2.15 after recovery both orders are executed and committed once", okA is { } oa && oa.GetProperty("status").GetString() == "Accepted" && okB is { } ob && ob.GetProperty("status").GetString() == "Accepted"
                && disk is { Revision: 1, Receipts: 2, Head: 1, Pending: null } && aOnB.Ok && bOnA.Ok && Clean(A, out textA, host) && Clean(B, out textB, host),
                $"A: {okA?.GetProperty("status")}, B: {okB?.GetProperty("status")}; on disk revision {disk.Revision}, {disk.Receipts} receipts; A's walk on client B: {aOnB.Text}; B's walk on client A: {bOnA.Text}; {textA}; {textB}");
            gameA.Quit(); gameB.Quit();
            s.Stop(host);
        }

        s.Check("GFX2.16 screenshots written by both clients", shots.Count > 0 && shots.All(f => File.Exists(f) && new FileInfo(f).Length > 100_000), string.Join(", ", shots.Select(Path.GetFileName)));
    }
}

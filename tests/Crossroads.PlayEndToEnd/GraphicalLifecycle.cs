// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later.
// GNL: two real Meitou graphical clients on one host at The Hub (docs/c11-npc-lifecycle.md). Each client's NPCs are made from the host's
// descriptions; a person the host makes (the engine's own debug spawn, test control only) appears on both running clients; its death shows on both,
// the corpse lying; the engine's corpse rule removes it on both. Then a second person is killed and client B is closed and started again: the late
// client shows the host's roster, the corpse as a corpse, and never the removed person. Screenshots at each step.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using static Crossroads.Play.Tests.TwoClients;

namespace Crossroads.Play.Tests;

static class GraphicalLifecycle
{
    static long Tick(JsonElement l) => l.TryGetProperty("tick", out var t) ? t.GetInt64() : l.TryGetProperty("ht", out var h) ? h.GetInt64() : -1;
    static ulong Person(JsonElement e) => e.GetProperty("person").GetUInt64();
    static string S(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static JsonElement? Await(Func<JsonElement[]> lines, Func<JsonElement, bool> where, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds)
        {
            foreach (var l in lines()) if (where(l)) return l;
            Thread.Sleep(200);
        }
        return null;
    }

    public static void Run(Suite s)
    {
        var paths = s.Paths; var instance = s.Instance;
        var shots = new List<string>();
        void Screenshot(Player p, string name) { string file = Path.Combine(s.OutDir, name + ".png"); shots.Add(file); p.Game.Send("screenshot " + file, 20); }
        void Camera(Player p, Vector3 at, int zoom = 160) => p.Game.Send($"camera set --pos {I(at.X)} {I(at.Z)} --zoom {zoom}", 5);

        string name = s.Clone("gnl"); int port = s.NextPort();
        using var host = new HostProcess(paths, name, port, Path.Combine(s.OutDir, name + "-host.log"), env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1" });
        if (host.Wait("listening", 180) is null) { s.Check("GNL0 host", false, host.Errors); return; }
        var A = Boot(s, "clientL-A", port, "A", out var bootA)!; using var gameA = A.Game;
        var B = Boot(s, "clientL-B", port, "B", out var bootB)!; var gameB = B.Game;
        try
        {
            if (bootA is null || bootB is null) { s.Check("GNL1 two clients hold the host's roster, every NPC made from the host's descriptions", false, $"a client did not reach the world screen (A: {bootA}, B: {bootB})"); return; }
            JsonElement? Equal(GameClient g, long after, double seconds = 120) => Await(() => g.Log("lifecycle"), l => Tick(l) > after && l.GetProperty("equal").GetBoolean(), seconds);
            var eqA = Equal(gameA, 0); var eqB = Equal(gameB, 0);
            var authA0 = gameA.Authority(); var authB0 = gameB.Authority();
            s.Check("GNL1 two clients hold the host's roster, every NPC made from the host's descriptions", eqA is { } ea && eqB is { } eb && TwoClients.L(ea, "conflicts") == 0 && TwoClients.L(eb, "conflicts") == 0
                && TwoClients.L(ea, "refused") == 0 && TwoClients.L(eb, "refused") == 0 && TwoClients.L(ea, "made") > 0 && authA0 is { } a0 && TwoClients.L(a0, "violations") == 0 && authB0 is { } b0 && TwoClients.L(b0, "violations") == 0,
                eqA is { } x && eqB is { } y ? $"client A made {TwoClients.L(x, "made")} NPC bodies from the host's descriptions and held its roster at host tick {Tick(x)} ({TwoClients.L(x, "listed")} listed); client B {TwoClients.L(y, "made")} at {Tick(y)}; "
                    + $"their own population restored none from the checkpoint ({TwoClients.L(x, "keptRefused") + TwoClients.L(x, "savedRefused")} / {TwoClients.L(y, "keptRefused") + TwoClients.L(y, "savedRefused")} squads refused); 0 conflicts; 0 authority violations"
                    : $"no equal roster sample (A: {eqA is not null}, B: {eqB is not null})");
            Vector3 hub = Pos(A.Own());
            Camera(A, hub, 260); Thread.Sleep(1500); Screenshot(A, "gnl-1-join-A");

            // ---- creation: the engine's debug spawn 900 units from the seats, both cameras on the spot (test control: LifecycleRun.Command) ----
            var spot = hub + new Vector3(900, 0, 0);
            Camera(A, spot); Camera(B, spot);
            long t0 = host.Logged("world-advancing").Select(Tick).DefaultIfEmpty(0).Max();
            bool spawned = LifecycleRun.Command(paths, host, "spawn", near: spot).Status == "Done";
            var created = Await(() => host.Logged("npc-lifecycle"), l => S(l, "event") == "created" && Vector2.Distance(new(l.GetProperty("at")[0].GetSingle(), l.GetProperty("at")[2].GetSingle()), new(spot.X, spot.Z)) < 300, 30);
            ulong p1 = created is { } c ? Person(c) : 0;
            var madeA = Await(() => gameA.Log("npc-made"), l => Person(l) == p1, 30); var madeB = Await(() => gameB.Log("npc-made"), l => Person(l) == p1, 30);
            Thread.Sleep(2000); Screenshot(A, "gnl-2-created-A"); Screenshot(B, "gnl-2-created-B");
            float Off(JsonElement? made) => made is { } m && created is { } h ? Vector2.Distance(new(m.GetProperty("x").GetSingle(), m.GetProperty("z").GetSingle()), new(h.GetProperty("at")[0].GetSingle(), h.GetProperty("at")[2].GetSingle())) : float.NaN;
            s.Check("GNL2 a person the host creates appears on both running clients", spawned && created is not null && madeA is { } ma && madeB is { } mb && S(ma, "cause") == "created" && S(mb, "cause") == "created"
                && S(ma, "name") == S(created!.Value, "name") && S(mb, "name") == S(created.Value, "name") && Off(madeA) < 50 && Off(madeB) < 50,
                created is { } cr ? $"person {p1} ({S(cr, "name")}) created by the host at tick {Tick(cr)} through the engine's debug spawn; client A made its body at host tick {(madeA is { } x1 ? Tick(x1) : -1)}, B at {(madeB is { } x2 ? Tick(x2) : -1)}, "
                    + $"each with cause 'created', the host's name and person number, {Off(madeA):0.0} / {Off(madeB):0.0} units from where the host made it (it moves meanwhile); screenshots gnl-2-created-A/B" : "no creation in the host's record");

            // ---- death: the engine's kill command; both clients show the corpse ----
            bool killed = LifecycleRun.Command(paths, host, "kill", person: p1).Status == "Done";
            var died = Await(() => host.Logged("npc-lifecycle"), l => S(l, "event") == "died" && Person(l) == p1, 30);
            var downA = Await(() => gameA.Log("npc-killed"), l => Person(l) == p1, 30); var downB = Await(() => gameB.Log("npc-killed"), l => Person(l) == p1, 30);
            Thread.Sleep(4000); Screenshot(A, "gnl-3-dead-A"); Screenshot(B, "gnl-3-dead-B");
            long tDead = host.Logged("world-advancing").Select(Tick).DefaultIfEmpty(0).Max();
            var eqDeadA = Equal(gameA, tDead, 60); var eqDeadB = Equal(gameB, tDead, 60);
            bool corpseKept = !gameA.Log("npc-removed").Any(l => Person(l) == p1) && !gameB.Log("npc-removed").Any(l => Person(l) == p1);
            var authA1 = gameA.Authority(); var authB1 = gameB.Authority();
            s.Check("GNL3 its death shows on both clients; the corpse lies", killed && died is not null && downA is { } da && downB is { } db && da.GetProperty("ragdoll").GetBoolean() && db.GetProperty("ragdoll").GetBoolean()
                && corpseKept && eqDeadA is { } qa && TwoClients.L(qa, "lifeDiffers") == 0 && eqDeadB is { } qb && TwoClients.L(qb, "lifeDiffers") == 0
                && authA1 is { } a1 && TwoClients.L(a1, "violations") == 0 && authB1 is { } b1 && TwoClients.L(b1, "violations") == 0,
                died is { } d ? $"person {p1} killed through the engine's kill command at host tick {Tick(d)}; client A killed its body at host tick {(downA is { } k1 ? Tick(k1) : -1)}, B at {(downB is { } k2 ? Tick(k2) : -1)}, "
                    + $"through the engine's own death function, each body then down for the game's ragdoll (the engine's rule says so: {(downA is { } r1 && r1.GetProperty("ragdoll").GetBoolean())}/{(downB is { } r2 && r2.GetProperty("ragdoll").GetBoolean())}); "
                    + $"4 s later both still hold it, the host's roster and its life states equal; 0 authority violations; screenshots gnl-3-dead-A/B" : "no death in the host's record");

            // ---- removal: the test's decay command (the corpse rule's own three calls, at once instead of after 12 game hours); both clients take it out ----
            var decay = LifecycleRun.Command(paths, host, "decay", person: p1);
            var removed = Await(() => host.Logged("npc-lifecycle"), l => S(l, "event") == "removed" && Person(l) == p1, 30);
            var goneA = Await(() => gameA.Log("npc-removed"), l => Person(l) == p1, 30); var goneB = Await(() => gameB.Log("npc-removed"), l => Person(l) == p1, 30);
            Thread.Sleep(2000); Screenshot(A, "gnl-4-removed-A"); Screenshot(B, "gnl-4-removed-B");
            s.Check("GNL4 the corpse is removed on the host; both clients take it out", decay.Status == "Done" && removed is not null && goneA is { } ga && S(ga, "cause") == "removed" && goneB is { } gb && S(gb, "cause") == "removed",
                removed is { } r ? $"person {p1}'s corpse removed on the host by the test's decay command (the engine corpse rule's own calls, without its 12-hour wait) at host tick {Tick(r)}, classified 'removed'; "
                    + $"client A removed the body at host tick {(goneA is { } g1 ? Tick(g1) : -1)} (cause '{(goneA is { } c1 ? S(c1, "cause") : "")}'), B at {(goneB is { } g2 ? Tick(g2) : -1)} (cause '{(goneB is { } c2 ? S(c2, "cause") : "")}'); screenshots gnl-4-removed-A/B"
                    : $"no removal in the host's record ({decay.Status} {decay.Detail})");

            // ---- a second corpse, then client B closed and started again ----
            var second = LifecycleRun.Command(paths, host, "kill", near: hub + new Vector3(0, 0, 400));
            bool killed2 = second.Status == "Done"; ulong p2 = second.Person;
            Await(() => host.Logged("npc-lifecycle"), l => S(l, "event") == "died" && Person(l) == p2, 30);
            Await(() => gameA.Log("npc-killed"), l => Person(l) == p2, 30);
            gameB.Quit(); gameB.Dispose();
            var B2 = Boot(s, "clientL-B2", port, "B", out var bootB2)!; gameB = B2.Game;
            var eqLate = bootB2 is null ? null : Equal(gameB, 0, 180);
            var deadMade = gameB.Log("npc-made").FirstOrDefault(l => Person(l) == p2);
            bool removedNever = !gameB.Log("npc-made").Any(l => Person(l) == p1);
            Camera(B2, hub, 260); Thread.Sleep(1500); Screenshot(B2, "gnl-5-late-B");
            s.Check("GNL5 a client started late holds the host's roster: the corpse a corpse, the removed person absent", eqLate is { } le && TwoClients.L(le, "conflicts") == 0 && Has(deadMade) && deadMade.GetProperty("dead").GetBoolean()
                && removedNever && killed2,
                eqLate is { } l2 ? $"client B started again; it made {TwoClients.L(l2, "made")} bodies from the host's descriptions and held the host's roster at host tick {Tick(l2)}; person {p2}, killed while it was closed, was made a corpse "
                    + $"({(Has(deadMade) ? deadMade.GetProperty("dead").GetBoolean() : false)}); person {p1}, removed, was never made; screenshot gnl-5-late-B" : $"client B did not hold the roster after its restart (boot {bootB2})");
            var authEndA = gameA.Authority();
            s.Check("GNL6 screenshots written; no authority violation on either client", shots.All(f => File.Exists(f) && new FileInfo(f).Length > 100_000) && authEndA is { } ae && TwoClients.L(ae, "violations") == 0,
                string.Join(", ", shots.Select(Path.GetFileName)) + (authEndA is { } ae2 ? $"; client A: {TwoClients.L(ae2, "violations")} violations over {TwoClients.L(ae2, "checkedTicks")} ticks" : ""));
            s.Measures["c11.gnl.screenshots"] = shots;
        }
        finally { gameB.Dispose(); }
        File.WriteAllText(paths.StopFile(host.Name), ""); host.WaitExit(30);
    }

}

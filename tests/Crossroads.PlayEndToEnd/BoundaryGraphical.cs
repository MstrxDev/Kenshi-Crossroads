// Kenshi: Crossroads C11 assignment 7. GPL-3.0-or-later.
// GHB: the commit boundary on two real graphical clients, deterministically (docs/c11-a7-upstream-integration.md section 7). A6 verified it with the
// headless replica (HJ) and GFX5 passed with real clients, but no step of GFX5 fell on a commit's step or hold tick. Here the boundary is placed
// on purpose: `commit-align` makes the commit of seat A's walk run in the step at tick T (its hold tick T + 1), and `boundary-place` (test-only)
// has the engine's own DebugTeleport move a different NPC 120 units in each of the ticks T - 1 (before), T (the commit's step tick), T + 1 (its
// hold tick) and T + 2 (after): four known one-tick steps of the host's world around the boundary. Both clients must show each one as a placement
// tied to exactly that host step (same person and execution, between the frames they applied, consistent, used once), make no placement of their
// own and no authority violation, and pass from revision N to N + 1 once, at the boundary, never back.
using System.Numerics;
using System.Text.Json;
using static Crossroads.Play.Tests.TwoClients;

namespace Crossroads.Play.Tests;

static class BoundaryGraphical
{
    static long Tick(JsonElement l) => CoopScene.Tick(l);

    public static void Run(Suite s)
    {
        string name = s.Clone("ghb");
        var host = CoopScene.StartHost(s, name);
        Player? A = null, B = null;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("GHB0 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            A = Boot(s, "clientGHB-A", host.Port, "A", out var bootA)!; B = Boot(s, "clientGHB-B", host.Port, "B", out var bootB)!;
            JsonElement? Settled(Player p) => CoopScene.Await(() => p.Game.Log("coop"), l => L(l, "mismatched") == 0 && l.GetProperty("groundEqual").GetBoolean(), 240);
            if (bootA is null || bootB is null || Settled(A) is null || Settled(B) is null) { s.Check("GHB1 two clients joined", false, $"boot {bootA}/{bootB}"); return; }
            long Now() => Math.Max(scene.HostTick(), host.Logged("host-steps").Select(l => l.GetProperty("lastTick").GetInt64()).DefaultIfEmpty(0).Max());

            // The commit's step tick T: the second boundary of the form 300k + 14 from now, so the walk can arrive well after the one before it.
            long now = Now();
            long T = (now / 300 + 2) * 300 + 14, H = T + 1;
            var align = scene.Command("commit-align", quantity: (int)(T % 300));
            var seatA = Pos(A.Own());
            var armed = new List<(long Tick, ulong Person, string Status)>();
            foreach (long at in new[] { T - 1, T, H, T + 2 })
            {
                var r = scene.Command("boundary-place", at: seatA, quantity: (int)at);
                armed.Add((at, r.Person, r.Status));
            }
            void Camera(Player p, Vector3 at) => p.Game.Send($"camera set --pos {I(at.X)} {I(at.Z)} --zoom 220", 5);
            Camera(A, seatA); Camera(B, seatA);
            // Seat A walks 60 units once the boundary before T has passed: its commit group then waits, sealed, for the step at T.
            CoopScene.Await(() => host.Logged("host-steps"), l => l.GetProperty("lastTick").GetInt64() >= T - 280, 120);
            string ownA = A.Body(A.Number) ?? "--none";
            var order = A.Order(ownA, seatA.X + 60, seatA.Z);
            if (order is null) order = A.Order(ownA, seatA.X - 60, seatA.Z);
            var committed = CoopScene.Await(() => host.Logged("committed"), l => Tick(l) >= T, 120);
            // Both clients past T + 300 (their frames of the boundary applied) and the host's coverage statement past it.
            foreach (var p in new[] { A, B }) CoopScene.Await(() => p.Game.Log("applied"), l => L(l, "ht") >= T + 300, 60);
            CoopScene.Await(() => host.Logged("host-steps"), l => l.GetProperty("lastTick").GetInt64() >= T + 300, 30);
            void Shot(Player p, string file) => p.Game.Send("screenshot " + Path.Combine(s.OutDir, file + ".png"), 20);
            Shot(A, "ghb-after-A"); Shot(B, "ghb-after-B");

            var aligned = host.Logged("test-commit-aligned").FirstOrDefault();
            long stepTick = aligned.ValueKind == JsonValueKind.Object ? Tick(aligned) : -1;
            long holdTick = committed is { } c ? Tick(c) : -1;
            long revision = committed is { } c2 ? c2.GetProperty("revision").GetInt64() : -1;
            string status = committed is { } c3 ? CoopScene.Str(c3, "status") : "none";
            s.Check("GHB1 the commit is placed at the boundary: its step tick T, its hold tick T + 1, accepted at the next revision; four relocations armed around it",
                align.Status == "Done" && order is not null && stepTick == T && holdTick == H && status == "Accepted" && armed.All(x => x.Status == "Done") && armed.Select(x => x.Person).Distinct().Count() == 4,
                $"T = {T}; commit-align {align.Status}; seat A's order {(order is null ? "not forwarded" : "forwarded")}; the commit's step tick {stepTick}, hold tick {holdTick}, {status} revision {revision}; "
                + $"armed: {string.Join(", ", armed.Select(x => $"person {x.Person} at {x.Tick} ({x.Status})"))}");

            // The host's own record of those steps: each at its tick, in its phase (T + 1 is the hold tick), verified, once; every tick observed.
            var steps = PlacementMatch.Steps(host);
            var coverage = PlacementMatch.Coverage(host);
            var execution = coverage.LastOrDefault().Execution ?? "";
            var placed = host.Logged("test-boundary-place").ToArray();
            var mine = armed.Select(x => (x.Tick, x.Person, Step: steps.FirstOrDefault(st => st.Person == x.Person && st.Tick == x.Tick && st.Verified))).ToArray();
            bool phases = mine.All(m => m.Step is { } st && st.Phase == (m.Tick == H ? "hold" : "step") && st.FromTick == m.Tick - 1);
            bool once = armed.All(x => steps.Count(st => st.Person == x.Person && Math.Abs(st.Tick - x.Tick) <= 300) == 1) && PlacementMatch.Duplicates(steps) == 0;
            var cov = coverage.LastOrDefault();
            s.Check("GHB2 the host recorded the four relocations as one-tick steps at T - 1, T, T + 1 (the hold tick) and T + 2, each once; every tick observed",
                placed.Length == 4 && phases && once && cov.Covers(execution, T - 300, T + 300),
                string.Join("; ", mine.Select(m => m.Step is { } st ? $"person {m.Person} at tick {st.Tick} ({st.Phase}, from {st.FromTick}) {Vector3.Distance(st.From, st.To):0.0} units" : $"person {m.Person} at {m.Tick}: NOT recorded"))
                + $"; coverage ticks {cov.FirstTick}-{cov.LastTick}, {cov.Missing} missing, {cov.Duplicates} observed twice; {PlacementMatch.Duplicates(steps)} duplicate record(s)");

            // Each client: every placement tied to a host step, exactly one placement for each relocation, nothing of its own.
            foreach (var p in new[] { A, B })
            {
                var snaps = p.Game.Log("snap");
                var verdicts = Placements(snaps, host);
                var atBoundary = armed.Select(x => (x.Tick, x.Person, V: verdicts.Where(v => v.P is { } pl && pl.Person == x.Person && pl.After < x.Tick && pl.Ht >= x.Tick).ToArray())).ToArray();
                bool each = atBoundary.All(b => b.V.Length == 1 && b.V[0].Verdict == PlacementVerdict.Matched && b.V[0].Step is { } st && st.Tick == b.Tick && st.Person == b.Person);
                bool clean = Clean(p, out string text, host);
                s.Check($"GHB3{p.Seat} client {p.Seat} shows each relocation as one placement tied to that host step, before, on, during and after the boundary; no placement of its own, no authority violation",
                    each && clean,
                    string.Join("; ", atBoundary.Select(b => $"tick {b.Tick} person {b.Person}: " + (b.V.Length == 0 ? "no placement" : string.Join(", ", b.V.Select(v => $"{v.Verdict} (frames {v.P?.After}-{v.P?.Ht}{(v.Why is { Length: > 0 } w ? ", " + w : "")})")))))
                    + $"; all placements: {PlacementMatch.Summary(verdicts)}; {text}");

                // The revision: N in every frame applied before the commit, N + 1 from the first frame after it, once, never back.
                var revs = p.Game.Log("applied").Where(l => L(l, "ht") >= T - 300 && L(l, "ht") <= T + 300).Select(l => (Ht: L(l, "ht"), Rev: L(l, "rev"))).ToArray();
                bool monotone = revs.Zip(revs.Skip(1)).All(z => z.Second.Rev >= z.First.Rev && z.Second.Ht >= z.First.Ht);
                long before = revs.Where(r => r.Ht < H).Select(r => r.Rev).DefaultIfEmpty(-1).Max();
                var firstNew = revs.FirstOrDefault(r => r.Rev == revision);
                int changes = revs.Zip(revs.Skip(1)).Count(z => z.Second.Rev != z.First.Rev);
                s.Check($"GHB4{p.Seat} client {p.Seat} passes from revision N to N + 1 once, at the boundary, never back",
                    revs.Length > 0 && monotone && before == revision - 1 && firstNew.Ht >= H && changes == 1,
                    $"frames applied over ticks {T - 300}-{T + 300}: {revs.Length}; revision before the hold tick {before}, the commit's {revision} first in the frame of tick {firstNew.Ht}; {changes} change(s); monotone {monotone}");
            }
            s.Measures["c11a7.ghb"] = new { T, stepTick, holdTick, revision, armed = armed.Select(x => new { x.Tick, x.Person }), boot = new[] { bootA, bootB } };
        }
        finally
        {
            A?.Game.Dispose(); B?.Game.Dispose();
            s.Stop(host);
        }
    }
}

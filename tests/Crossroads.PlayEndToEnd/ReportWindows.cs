// Kenshi: Crossroads C11 assignment 6: the host's periodic report windows when a commit's hold tick meets a report boundary (RB). GPL-3.0-or-later.
// Found by the first candidate's TL (run 20261126-181447): the kit host committed revision 3 with its hold tick at 1801 (the main-loop step's tick
// 1800) and reported 1500, then 2100: the window ending at 1800 was lost, because the step's report check ran after the commit's hold tick had moved
// the world to 1801. A6's first correction reported inside the commit when the tick AFTER the hold was a boundary: it never fired for that case,
// and it would report a window ending on the hold tick twice (the commit's report, then the step's own). Verified then only by reading the code and
// by the absence of gaps in runs whose commits never met a boundary.
// Deterministic: a test-only command makes the next commit run in a step whose tick leaves a chosen remainder by 300 (the group waits, sealed, as it
// does for another walk in flight), so the step's tick (remainder 0) or the hold tick (remainder 299) is the boundary. Each rule is run on both:
// the rule before A6 and A6's first correction as control arms (test-only command `report-rule`), then the correction.
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;

namespace Crossroads.Play.Tests;

static class ReportWindows
{
    static readonly Vector2[] Ways = [new(1, 0), new(-1, 0), new(0, 1), new(0, -1)];
    static long Tick(JsonElement l) => l.GetProperty("tick").GetInt64();

    public static void Run(Suite s)
    {
        string name = s.Clone("rb");
        using var host = CoopScene.StartHost(s, name);
        if (host.Wait("listening", 240) is null) { s.Check("RB0 host", false, host.Errors); return; }
        var scene = new CoopScene(s, host);
        using var a = new Control(host.Port);
        a.Hello(s.Instance.Invite, "A");
        // (arm, rule, remainder, reports expected at the boundary)
        (string Arm, int Rule, int Remainder, int Expected)[] cases =
        [
            ("rule before A6, step tick on the boundary", 1, 0, 0),
            ("rule before A6, hold tick on the boundary", 1, 299, 1),
            ("A6's first correction, step tick on the boundary", 2, 0, 0),
            ("A6's first correction, hold tick on the boundary", 2, 299, 2),
            ("correction, step tick on the boundary", 0, 0, 1),
            ("correction, hold tick on the boundary", 0, 299, 1),
        ];
        var rows = new List<(string Arm, int Rule, int Remainder, int Expected, long Step, long Hold, long Boundary, int Reports, long[] Around, long[] WindowTicks, string Status, long Revision)>();
        int way = 0;
        foreach (var (arm, rule, remainder, expected) in cases)
        {
            var r1 = scene.Command("report-rule", quantity: rule);
            var r2 = scene.Command("commit-align", quantity: remainder);
            // One authorized move order of about 150 units; the commit waits for the aligned step.
            Response? final = null;
            for (int attempt = 0; attempt < Ways.Length && final?.Status != "Accepted"; attempt++, way++)
            {
                var st = a.State(); var me = st.A(); var d = Ways[way % Ways.Length];
                var request = a.Move(st, Guid.NewGuid(), new(me.Position.X + d.X * 150, me.Position.Y, me.Position.Z + d.Y * 150));
                a.Send(request);
                final = a.Final(request.RequestId, 90);
            }
            var aligned = host.Logged("test-commit-aligned").LastOrDefault();
            long step = aligned.ValueKind == JsonValueKind.Object ? Tick(aligned) : -1;
            var committed = host.Logged("committed").Where(l => Tick(l) > step).Select(Tick).DefaultIfEmpty(-1).First();
            long boundary = remainder == 0 ? step : step + 1;
            // Wait for the window after the next, so the reports round the boundary are all in.
            CoopScene.Await(() => host.Logged("world-advancing"), l => Tick(l) >= boundary + 300, 40);
            var reports = host.Logged("world-advancing").Where(l => Tick(l) >= boundary - 300 && Tick(l) <= boundary + 300).ToArray();
            // The window ticks of the reports covering the 600 ticks from boundary - 300 to boundary + 300 (those after boundary - 300).
            rows.Add((arm, rule, remainder, expected, step, committed, boundary, reports.Count(l => Tick(l) == boundary), [.. reports.Select(Tick)],
                [.. reports.Where(l => Tick(l) > boundary - 300).Select(l => l.GetProperty("window").GetProperty("ticks").GetInt64())], $"{r1.Status}/{r2.Status}/{final?.Status}", final?.State?.Revision ?? -1));
        }
        string Row(int i) => $"{rows[i].Arm}: step {rows[i].Step}, hold {rows[i].Hold}, boundary {rows[i].Boundary}: {rows[i].Reports} report(s) there; reports {string.Join(",", rows[i].Around)} "
            + $"(window ticks {string.Join(",", rows[i].WindowTicks)}); {rows[i].Status} rev {rows[i].Revision}";
        bool Aligned(int i) => rows[i].Step >= 0 && rows[i].Step % 300 == rows[i].Remainder && rows[i].Hold == rows[i].Step + 1 && rows[i].Boundary % 300 == 0 && rows[i].Status.EndsWith("/Accepted");
        s.Measures["c11a6.rb"] = rows.Select(r => new { r.Arm, r.Rule, r.Remainder, r.Expected, r.Step, r.Hold, r.Boundary, r.Reports, r.Around, r.WindowTicks, r.Status, r.Revision });

        s.Check("RB1 the commit's hold tick is placed deterministically: on the boundary or one past it, every commit accepted", rows.Count == 6 && Enumerable.Range(0, 6).All(Aligned),
            string.Join(" | ", Enumerable.Range(0, rows.Count).Select(i => $"{rows[i].Arm}: step {rows[i].Step}, hold {rows[i].Hold}")));
        s.Check("RB2 the rule before A6 reproduces the defect: the window ending on the step's tick is lost (and one ending on the hold tick is reported once)",
            rows.Count == 6 && rows[0].Reports == 0 && rows[1].Reports == 1, Row(0) + " | " + Row(1));
        s.Check("RB3 A6's first correction did not correct it: the window is still lost, and one ending on the hold tick is reported twice",
            rows.Count == 6 && rows[2].Reports == 0 && rows[3].Reports == 2, Row(2) + " | " + Row(3));
        bool Continues(int i) => rows[i].Around.Distinct().Count() == rows[i].Around.Length && rows[i].Around.All(t => t % 300 == 0) && rows[i].Around.Contains(rows[i].Boundary - 300)
            && rows[i].Around.Contains(rows[i].Boundary + 300);
        s.Check("RB4 the correction reports the window exactly once in both cases, on its boundary, and reporting goes on every 300 ticks",
            rows.Count == 6 && rows[4].Reports == 1 && rows[5].Reports == 1 && Continues(4) && Continues(5)
            && rows[4].WindowTicks.Sum() == 599 && rows[5].WindowTicks.Sum() == 599,
            Row(4) + " | " + Row(5) + "; the two windows from boundary - 300 to boundary + 300 count 599 steps: 600 ticks less the hold tick, which is not a step");
        // The commits themselves: one revision each, in order, with receipts; the world advanced one tick per step throughout.
        var revisions = rows.Select(r => r.Revision).ToArray();
        var reportsAll = host.Logged("world-advancing").Select(Tick).ToArray();
        s.Stop(host);
        var disk = s.Paths.Evidence(name);
        s.Check("RB5 commits, receipts and the host clock are unaffected: six accepted revisions in order, durable; reports only on multiples of 300, never twice outside the control arm",
            revisions.Zip(revisions.Skip(1)).All(p => p.Second == p.First + 1) && disk.Revision == revisions[^1] && disk.Receipts == 6
            && reportsAll.All(t => t % 300 == 0) && reportsAll.GroupBy(t => t).Count(g => g.Count() > 1) == 1,
            $"revisions {string.Join(",", revisions)}; committed file at revision {disk.Revision} with {disk.Receipts} receipts; {reportsAll.Length} reports, all on multiples of 300, "
            + $"the only tick reported twice is {string.Join(",", reportsAll.GroupBy(t => t).Where(g => g.Count() > 1).Select(g => g.Key))} (A6's first correction's arm)");
    }
}

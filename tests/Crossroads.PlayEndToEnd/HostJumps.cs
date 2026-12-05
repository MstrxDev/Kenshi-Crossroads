// Kenshi: Crossroads C11 assignment 6 (closure): the host's one-tick step record across a commit's hold tick, and placements tied to it (HJ).
// GPL-3.0-or-later.
// The defect (run 20261126-222414, GFX5.1): the host committed revision 2 with its hold tick at 1815 (arrivals 1798 and 1814); both clients showed
// person 43 (a Ninja Guard going to its guard node at The Hub, v0.23.2's 62-unit ledge step) placed between host frames 1813 and 1821; the host's
// record of one-tick steps, compared at streaming time with the frame streamed one tick before, held no such step: the step tick and the hold tick
// of a commit have no streamed predecessor one tick before. The same step of the same person was recorded at tick 8006 of that run.
// Deterministic: a test-only command (`commit-align` 14, RB's) makes the first commit run in the step at tick 1814, so its hold tick is 1815, where
// the play world's walker makes that step. One host, seat A, one headless replica (it logs placements by the client's rule). The record before the
// correction runs beside the corrected one as the control arm (`jump-rule` 1, `host-jump-legacy`). Then the negative controls on the run's own
// evidence: another identity, an unrelated host step, a duplicated placement and record, a client-side movement, an inconsistent displacement,
// missing host observations and the uncorrected record as the evidence: each must not be accepted.
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;

namespace Crossroads.Play.Tests;

static class HostJumps
{
    static readonly Vector2[] Ways = [new(1, 0), new(-1, 0), new(0, 1), new(0, -1)];
    static long Tick(JsonElement l) => CoopScene.Tick(l);
    const long StepTick = 1814, HoldTick = 1815;

    public static void Run(Suite s)
    {
        string name = s.Clone("hj");
        using var host = CoopScene.StartHost(s, name);
        if (host.Wait("listening", 240) is null) { s.Check("HJ0 host", false, host.Errors); return; }
        var scene = new CoopScene(s, host);
        using var a = new Control(host.Port);
        var state = a.Hello(s.Instance.Invite, "A").State!;
        using var replica = new HostProcess(s.Paths, name, 0, Path.Combine(s.OutDir, $"{name}-replica-A.log"), mode: "replica", navmesh: false,
            extra: ["--port", host.Port.ToString(), "--session", a.Session!.Id.ToString(), "--execution", state.Execution.ToString(), "--seat", a.Session.Player]);
        var legacyOn = scene.Command("jump-rule", quantity: 1);
        var align = scene.Command("commit-align", quantity: (int)(StepTick % 300));
        var loaded = replica.Wait("replica-loaded", 120);
        // One short authorized walk once the step tick 1514 has passed, so the group waits for the step at 1814 (hold tick 1815).
        CoopScene.Await(() => host.Logged("world-advancing"), l => Tick(l) >= 1500, 120);
        Thread.Sleep(1500);
        Response? final = null; int way = 0;
        for (int attempt = 0; attempt < Ways.Length && final?.Status != "Accepted"; attempt++, way++)
        {
            var st = a.State(); var me = st.A(); var d = Ways[way];
            var request = a.Move(st, Guid.NewGuid(), new(me.Position.X + d.X * 60, me.Position.Y, me.Position.Z + d.Y * 60));
            a.Send(request);
            final = a.Final(request.RequestId, 90);
        }
        var aligned = host.Logged("test-commit-aligned").FirstOrDefault();
        long step = aligned.ValueKind == JsonValueKind.Object ? Tick(aligned) : -1;
        long hold = host.Logged("committed").Where(l => Tick(l) > step).Select(Tick).DefaultIfEmpty(-1).First();
        CoopScene.Await(() => host.Logged("world-advancing"), l => Tick(l) >= 2100, 60);
        CoopScene.Await(() => replica.Logged("replica-coop"), l => Tick(l) >= 2100, 30);
        scene.Command("steps-coverage");
        var execution = host.Logged("host-steps").Select(StepCoverage.Of).LastOrDefault().Execution ?? "";

        s.Check("HJ1 the first commit's hold tick is placed at 1815 (its step at 1814), where the play world's walker makes its one-tick ledge step; the commit is accepted",
            legacyOn.Status == "Done" && align.Status == "Done" && loaded is not null && step == StepTick && hold == HoldTick && final?.Status == "Accepted",
            $"control arm {legacyOn.Status}, commit-align {align.Status}; replica loaded {loaded is not null}; commit's step tick {step}, hold tick {hold}, {final?.Status} revision {final?.State?.Revision}");

        // The corrected record, the record before the correction, and the coverage statement.
        var steps = PlacementMatch.Steps(host);
        var coverage = PlacementMatch.Coverage(host);
        var legacy = host.Logged("host-jump-legacy").Select(l => (Tick: Tick(l), Person: l.GetProperty("person").GetUInt64())).ToArray();
        var boundary = steps.Where(x => x.Verified && (x.Tick == StepTick || x.Tick == HoldTick)).ToArray();
        var away = steps.Where(x => x.Verified && x.Tick != StepTick && x.Tick != HoldTick).ToArray();
        bool missed = boundary.Length > 0 && boundary.All(b => !legacy.Any(l => l.Person == b.Person && l.Tick == b.Tick));
        bool agreesAway = away.All(b => legacy.Any(l => l.Person == b.Person && l.Tick == b.Tick));
        string Steps(IEnumerable<HostStepRow> rows) => string.Join(", ", rows.Select(x => $"person {x.Person} at tick {x.Tick} ({x.Phase}, from tick {x.FromTick}), height {x.From.Y:0.0} to {x.To.Y:0.0}, {Vector3.Distance(x.From, x.To):0.00} units"));
        s.Check("HJ2 the record before the correction misses the step at the commit boundary (the defect reproduced); away from it the two records agree",
            missed && agreesAway,
            $"corrected record at the boundary: {Steps(boundary)}; the record before the correction there: {(legacy.Any(l => l.Tick is StepTick or HoldTick) ? string.Join(",", legacy.Where(l => l.Tick is StepTick or HoldTick)) : "nothing")}; "
            + $"elsewhere the corrected record holds {away.Length} step(s), {away.Count(b => legacy.Any(l => l.Person == b.Person && l.Tick == b.Tick))} of them in the record before the correction too");

        var cov = coverage.LastOrDefault();
        int dup = PlacementMatch.Duplicates(steps);
        var b0 = boundary.FirstOrDefault();
        s.Check("HJ3 the corrected record observes the step at the hold tick: the right person, observed at consecutive ticks, recorded once; every tick of the execution observed",
            boundary.Length >= 1 && boundary.All(x => x.Verified && x.Execution == execution) && dup == 0 && steps.All(x => x.Verified)
            && cov.FirstTick == 1 && cov.Covers(execution, 1, 2100) && cov.Duplicates == 0 && boundary.Any(x => x.Tick == HoldTick && x.Phase == "hold"),
            $"{Steps(boundary)}; {dup} duplicate record(s), {steps.Count(x => !x.Verified)} uncertain gap(s) in all; coverage of execution {execution[..Math.Min(8, execution.Length)]}: "
            + $"ticks {cov.FirstTick}-{cov.LastTick} (the first engine tick after the load is 1), {cov.Observed} observed, {cov.Missing} missing, {cov.Duplicates} observed twice; "
            + $"largest one-tick movement that was not a step {cov.MaxWalk:0.00} units");

        // The replica's placements, tied to the corrected record.
        var rows = replica.Logged("replica-snap");
        var placements = rows.Select(Placement.Of).ToArray();
        var verdicts = PlacementMatch.Classify(placements, steps, coverage);
        var atBoundary = verdicts.Where(v => v.P is { } p && p.After < HoldTick && p.Ht >= HoldTick && boundary.Any(b => b.Person == p.Person)).ToArray();
        s.Check("HJ4 the replica's placement at the boundary is matched to that host step (same person and execution, between the frames it applied, consistent, used once); every placement it made is matched",
            atBoundary.Length >= 1 && atBoundary.All(v => v.Verdict == PlacementVerdict.Matched && v.Step is { } st && (st.Tick == StepTick || st.Tick == HoldTick))
            && verdicts.All(v => v.Verdict == PlacementVerdict.Matched),
            $"{verdicts.Count} placement(s): {PlacementMatch.Summary(verdicts)}");
        s.Measures["c11a6.hj"] = new { step, hold, boundary = boundary.Select(x => new { x.Person, x.Tick, x.FromTick, x.Phase, height = new[] { x.From.Y, x.To.Y } }), legacy, coverage = cov,
            placements = verdicts.Select(v => new { v.P?.Person, v.P?.After, v.P?.Ht, verdict = v.Verdict.ToString(), v.Why }) };

        // ---- Negative controls on this run's own evidence: each must not be accepted ----
        var controls = new List<(string Name, bool Rejected, string Detail)>();
        if (atBoundary.FirstOrDefault() is { P: { } good, Step: { } hostStep })
        {
            PlacementVerdict One(Placement p, HostStepRow[] st, StepCoverage[] cv) => PlacementMatch.Classify([p], st, cv)[0].Verdict;
            ulong other = steps.Select(x => x.Person).Append(good.Person).Max() + 1000;
            var v1 = One(good with { Person = other }, steps, coverage);
            controls.Add(("C1 another identity", v1 == PlacementVerdict.NoHostStep, $"the placement relabelled to person {other}: {v1}"));
            var unrelated = steps.Select(x => x.Execution == hostStep.Execution && x.Tick == hostStep.Tick && x.Person == hostStep.Person ? x with { Tick = x.Tick + 400, FromTick = x.FromTick + 400 } : x).ToArray();
            var v2 = One(good, unrelated, coverage);
            var reversed = steps.Select(x => x == hostStep ? x with { From = x.To, To = x.From } : x).ToArray();
            var v2b = One(good, reversed, coverage);
            var otherExecution = steps.Select(x => x == hostStep ? x with { Execution = Guid.NewGuid().ToString() } : x).ToArray();
            var v2c = One(good, otherExecution, coverage);
            controls.Add(("C2 an unrelated host step", v2 == PlacementVerdict.NoHostStep && v2b == PlacementVerdict.Inconsistent && v2c == PlacementVerdict.NoHostStep,
                $"the host's step of that person 400 ticks later: {v2}; the step the other way: {v2b}; the step in another execution: {v2c}"));
            var twice = PlacementMatch.Classify([good, good], steps, coverage);
            int dupInjected = PlacementMatch.Duplicates([.. steps, hostStep]);
            controls.Add(("C3 duplicated events", twice[0].Verdict == PlacementVerdict.Matched && twice[1].Verdict == PlacementVerdict.AlreadyUsed && dupInjected == 1,
                $"the placement twice on one replica: {twice[0].Verdict}, then {twice[1].Verdict}; the host's record written twice: {dupInjected} duplicate found"));
            var fabricated = new Placement(good.Execution, 1999, 2000, good.Person, good.To, good.To + new Vector3(90, 0, 0));
            var v4 = One(fabricated, steps, coverage);
            var moved = One(good with { To = good.To + new Vector3(500, 0, 0) }, steps, coverage);
            bool oldAccepts = steps.Any(x => x.Person == good.Person && x.Tick > good.After && x.Tick <= good.Ht);   // the rule before (tick and person only) for the moved one
            controls.Add(("C4 client-side movement", v4 == PlacementVerdict.NoHostStep && moved == PlacementVerdict.Inconsistent,
                $"a 90-unit placement of person {good.Person} between frames 1999 and 2000 with no host step: {v4}; the boundary placement shown 500 units off the host's position: {moved} "
                + $"(the matcher before this correction, by tick and person only, would have {(oldAccepts ? "ACCEPTED" : "rejected")} it)"));
            var holed = coverage.Select(c => c with { Missing = 1, Observed = c.Observed - 1 }).ToArray();
            var v5 = One(good, steps, holed);
            var gapOnly = steps.Select(x => x == hostStep ? x with { FromTick = x.Tick - 2 } : x).ToArray();
            var v5b = One(good, gapOnly, coverage);
            var legacyAsEvidence = legacy.Select(l => new HostStepRow(execution, l.Tick, l.Tick - 1, l.Person, Vector3.Zero, Vector3.Zero, "legacy")).ToArray();
            var v5c = One(good, legacyAsEvidence, coverage);
            controls.Add(("C5 missing or insufficient host evidence", v5 == PlacementVerdict.InsufficientEvidence && v5b == PlacementVerdict.InsufficientEvidence && v5c == PlacementVerdict.NoHostStep,
                $"a tick of the window unobserved: {v5}; the host's displacement only across unobserved ticks (a gap): {v5b}; the record before the correction as the evidence: {v5c}"));
        }
        else controls.Add(("all", false, "no matched boundary placement to inject a fault on"));
        s.Check("HJ5 negative controls: another identity, an unrelated host step, duplicated events, client-side movement, missing host evidence: none accepted",
            controls.Count == 5 && controls.All(c => c.Rejected), string.Join("; ", controls.Select(c => $"{c.Name}: {(c.Rejected ? "not accepted" : "ACCEPTED")} ({c.Detail})")));
        replica.Kill();
        s.Stop(host);
    }
}

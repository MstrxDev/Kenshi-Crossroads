// Kenshi: Crossroads C11 assignment 6 (closure): a client's placements tied to the host's own one-tick steps (GFX5.1, HJ). GPL-3.0-or-later.
// A placement is a body a replica shows more than the placement distance (60 units) from where it stood, from one applied frame to the next. The
// host's world makes such steps itself (Meitou v0.23.2's walkers step down a 62-unit ledge in one tick at The Hub). A placement is explained only by
// the host's record of the same person's step, in the same execution (world instance), between the two frames the client applied, observed at
// consecutive ticks, with every tick of that window observed by the host, consistent with what the client showed, and used once. Anything else is
// reported as what it is: no host step (a client-side movement, or a gap in what the client was sent), insufficient host evidence, an inconsistent
// displacement, or a host step already used by another placement. Pure functions: the acceptance and the negative controls run the same code.
using System.Numerics;
using System.Text.Json;

namespace Crossroads.Play.Tests;

/// <summary>A one-tick step (or an uncertain gap) of the host's world, from its trace (`host-jump`, `host-step-gap`).</summary>
readonly record struct HostStepRow(string Execution, long Tick, long FromTick, ulong Person, Vector3 From, Vector3 To, string Phase)
{
    public bool Verified => FromTick == Tick - 1;
    public static HostStepRow Of(JsonElement l) => new(l.GetProperty("execution").GetString()!, l.GetProperty("tick").GetInt64(), l.GetProperty("fromTick").GetInt64(),
        l.GetProperty("person").GetUInt64(), V(l.GetProperty("from")), V(l.GetProperty("to")), l.TryGetProperty("phase", out var ph) ? ph.GetString() ?? "" : "");
    internal static Vector3 V(JsonElement a) => new(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle());
}

/// <summary>
/// The host's statement of which ticks of an execution it observed (`host-steps`), and the largest one-tick movement of any body that was not a
/// step (MaxWalk; with every tick observed, no body moved farther in a tick without a recorded step).
/// </summary>
readonly record struct StepCoverage(string Execution, long FirstTick, long LastTick, long Observed, long Missing, long Duplicates, float MaxWalk = 60)
{
    public static StepCoverage Of(JsonElement l) => new(l.GetProperty("execution").GetString()!, l.GetProperty("firstTick").GetInt64(), l.GetProperty("lastTick").GetInt64(),
        l.GetProperty("observed").GetInt64(), l.GetProperty("missing").GetInt64(), l.GetProperty("duplicates").GetInt64(),
        l.TryGetProperty("maxWalk", out var m) ? m.GetSingle() : 60);
    public bool Covers(string execution, long from, long to) =>
        Execution == execution && Missing == 0 && Observed == LastTick - FirstTick + 1 && FirstTick <= from && LastTick >= to;
}

/// <summary>One placement a replica logged (a client's `snap`, a headless replica's `replica-snap`).</summary>
readonly record struct Placement(string Execution, long After, long Ht, ulong Person, Vector3 From, Vector3 To)
{
    public static Placement? Of(JsonElement l) =>
        l.TryGetProperty("exec", out var e) && l.TryGetProperty("from", out var f) && l.TryGetProperty("to", out var t)
            ? new(e.GetString()!, l.GetProperty("after").GetInt64(), l.GetProperty("ht").GetInt64(), l.GetProperty("person").GetUInt64(), HostStepRow.V(f), HostStepRow.V(t))
            : null;
}

enum PlacementVerdict { Matched, NoHostStep, InsufficientEvidence, Inconsistent, AlreadyUsed, Unreadable }

static class PlacementMatch
{
    const float D = 60;   // HostSteps.Distance, ReplicaClient.SnapDistance

    /// <summary>
    /// Each placement's verdict, in order, each host step used at most once (per replica: call once per replica). A tick of the window without a
    /// recorded step moved the body at most the host's measured largest one-tick movement that was not a step (the coverage statement's MaxWalk,
    /// itself at most the placement distance: the host observed every tick and records every longer step), which bounds the rest of the client's
    /// displacement. (The first form bounded it by the placement distance itself, 60 units a tick: the HJ regression's first run, 20261127-014634,
    /// showed that let a placement shown 500 units from the host's position over 12 ticks pass.)
    /// </summary>
    public static List<(Placement? P, PlacementVerdict Verdict, HostStepRow? Step, string Why)> Classify(IEnumerable<Placement?> placements, HostStepRow[] steps, StepCoverage[] coverage)
    {
        var used = new HashSet<(string, long, ulong)>();
        var result = new List<(Placement?, PlacementVerdict, HostStepRow?, string)>();
        foreach (var maybe in placements)
        {
            if (maybe is not { } p) { result.Add((null, PlacementVerdict.Unreadable, null, "the placement row names no execution or positions")); continue; }
            var mine = steps.Where(x => x.Execution == p.Execution && x.Person == p.Person && x.Tick > p.After && x.Tick <= p.Ht).OrderBy(x => x.Tick).ToArray();
            var verified = mine.Where(x => x.Verified).ToArray();
            var cover = coverage.Where(c => c.Covers(p.Execution, p.After, p.Ht)).ToArray();
            bool covered = cover.Length > 0;
            if (verified.Length == 0 && mine.Length > 0)
            { result.Add((p, PlacementVerdict.InsufficientEvidence, null, $"only a displacement across unobserved ticks ({mine[0].FromTick}-{mine[0].Tick}): not a one-tick step")); continue; }
            if (!covered)
            { result.Add((p, PlacementVerdict.InsufficientEvidence, verified.FirstOrDefault(), $"the host's record does not cover every tick {p.After}-{p.Ht} of execution {p.Execution[..8]}")); continue; }
            if (verified.Length == 0)
            { result.Add((p, PlacementVerdict.NoHostStep, null, $"no step of person {p.Person} by the host between ticks {p.After} and {p.Ht}")); continue; }
            var free = verified.Where(x => !used.Contains((x.Execution, x.Tick, x.Person))).ToArray();
            if (free.Length == 0) { result.Add((p, PlacementVerdict.AlreadyUsed, verified[0], "the host's step was already shown by another placement")); continue; }
            Vector3 jumped = free.Aggregate(Vector3.Zero, (acc, x) => acc + (x.To - x.From));
            long other = p.Ht - p.After - free.Length;
            float v = Math.Min(D, cover.Min(c => c.MaxWalk));   // the earliest statement covering the window bounds it most tightly
            float residual = Vector3.Distance(p.To - p.From, jumped);
            bool ends = free.Length != 1 || (Vector3.Distance(p.From, free[0].From) <= v * (free[0].Tick - 1 - p.After) + 0.01f
                && Vector3.Distance(p.To, free[0].To) <= v * (p.Ht - free[0].Tick) + 0.01f);
            if (residual > v * other + 0.01f || !ends)
            { result.Add((p, PlacementVerdict.Inconsistent, free[0], $"the client's displacement differs from the host's step by {residual:0.0} units over {other} other tick(s), at most {v:0.00} a tick")); continue; }
            foreach (var x in free) used.Add((x.Execution, x.Tick, x.Person));
            result.Add((p, PlacementVerdict.Matched, free[0], $"host step at tick {free[0].Tick} ({free[0].Phase}), {Vector3.Distance(free[0].From, free[0].To):0.0} units; residual {residual:0.00} over {other} other tick(s), at most {v:0.00} a tick"));
        }
        return result;
    }

    /// <summary>The host's records of one-tick steps that appear more than once (a detector fault).</summary>
    public static int Duplicates(HostStepRow[] steps) => steps.GroupBy(x => (x.Execution, x.Tick, x.Person)).Count(g => g.Count() > 1);

    public static HostStepRow[] Steps(HostProcess host) => [.. host.Logged("host-jump").Concat(host.Logged("host-step-gap")).Select(HostStepRow.Of)];
    public static StepCoverage[] Coverage(HostProcess host) => [.. host.Logged("host-steps").Select(StepCoverage.Of)];

    public static string Summary(List<(Placement? P, PlacementVerdict Verdict, HostStepRow? Step, string Why)> v) =>
        v.Count == 0 ? "no placement" : string.Join("; ", v.Select(x => $"person {x.P?.Person} frames {x.P?.After}->{x.P?.Ht}: {x.Verdict} ({x.Why})"));
}

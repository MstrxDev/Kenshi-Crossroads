// Kenshi: Crossroads C11 assignment 6: W2.1 and W4.2 as causal assertions over the host's authoritative records (owner approval of 2026-11-26).
// GPL-3.0-or-later.
// W2.1's former proxy (at least one new path request in each region in each 10 s window) and W4.2's former assumption (every person of seat B's
// first-visit region held at the reunion must reappear in B's region) were test-assumption defects (docs/c11-a6-tester-readiness.md 13.4, 13.4b).
// The invariants are unchanged; these evaluators assert them from what the host records, and are pure functions so that the same code runs in the
// acceptance walk and in its negative controls (the walk's own evidence with one injected fault, which each must reject).
using System.Text.Json;
using Meitou.Data.World;

namespace Crossroads.Play.Tests;

/// <summary>
/// C11 A6 closure: the AI's evaluations of one region's NPCs in one window (PlayHost.Regions, ThinkMeter, from the engine's think record): of the
/// NPCs in the region at both ends (throughout), how many evaluated (retained their goal, or took one up anew: changed), were ineligible (a held turn,
/// or unable to evaluate at an end), or stalled (able to at both ends, no held turn, no evaluation); the engine's cadence (every) and counts.
/// Every = -1: the window has no think record (a run before the think-observation diff).
/// </summary>
readonly record struct ThinkCounts(int Every, int Minds, int Eligible, int Throughout, int Evaluated, int Retained, int Changed, int Ineligible, int Stalled,
    int Entered, int Unpaired, long Evaluations, long Turns, long HeldTurns, long GoalTakeUps, long LastEvaluation)
{
    public static ThinkCounts Of(JsonElement region)
    {
        if (!region.TryGetProperty("think", out var t)) return new(-1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -1);
        int I(string n) => t.GetProperty(n).GetInt32(); long L(string n) => t.GetProperty(n).GetInt64();
        return new(I("every"), I("minds"), I("eligible"), I("throughout"), I("evaluated"), I("retained"), I("changed"), I("ineligible"), I("stalled"), I("entered"),
            I("unpaired"), L("evaluations"), L("turns"), L("heldTurns"), L("goalTakeUps"), L("lastEvaluation"));
    }
    public override string ToString() => Every < 0 ? "no think record" :
        $"of {Throughout} NPCs present throughout: {Evaluated} evaluated ({Retained} kept their goal, {Changed} took one up anew), {Ineligible} ineligible, {Stalled} stalled; "
        + $"{Evaluations} evaluations in {Turns} think turns ({HeldTurns} held), {GoalTakeUps} goal take-ups; {Entered} entered; cadence every {Every} ticks";
}

/// <summary>One seat's region in one report window, as the host counted it (PlayHost.Regions).</summary>
readonly record struct RegionCounts(long Tick, int Npcs, int Moved, int Asked, int Retasked, int Advanced, int Decided, int Stuck, ThinkCounts Think = default, long WindowTicks = 0)
{
    public static RegionCounts Of(JsonElement window, string seat)
    {
        var r = window.GetProperty("coverage").GetProperty("regions").EnumerateArray().First(x => x.GetProperty("seat").GetString() == seat);
        int I(string n) => r.TryGetProperty(n, out var v) ? v.GetInt32() : -1;
        long ticks = window.TryGetProperty("window", out var w) && w.TryGetProperty("ticks", out var wt) ? wt.GetInt64() : 0;
        return new(window.GetProperty("tick").GetInt64(), I("npcs"), I("moved"), I("asked"), I("retasked"), I("advanced"), I("decided"), I("stuck"), ThinkCounts.Of(r), ticks);
    }
    public override string ToString() => $"{Npcs} NPCs, {Advanced} advanced a plan, {Moved} moved, {Asked} asked for a path, {Retasked} changed task, {Stuck} stuck, "
        + $"{Decided} goal transitions; AI: {Think}";
}

/// <summary>
/// W2.1, "NPCs in both regions advance in the same host execution", from the host's per-NPC causal measures. Per region:
/// (a) in each of the last report windows apart, at least one NPC advanced a plan (moved along a path it holds, its cursor on or nearer the same goal,
///     or along one it asked for anew): legitimate execution of an existing path counts, as does replanning; a region whose NPCs neither walk their
///     plans nor plan again fails, and so does one whose NPCs only ask again without moving (a navigation deadlock: asked, never advanced);
/// (b) C11 A6 closure (owner decision of 2026-11-26: the engine's think record): the AI's decision evaluation actually ran in the region. In each of the
///     last windows apart and in every window of the separation whose region holds NPCs present at both ends, NPCs of that region (present at both
///     ends: an evaluation elsewhere never counts) evaluated, and none was stalled (able to evaluate at both ends, no held turn, no evaluation in the
///     whole window, while the engine gives each such NPC a turn every ThinkEveryTicks: 20 in a window at 1x). An evaluation that keeps the goal counts
///     as fully as one that changes it; NPCs legitimately unable to evaluate (down, carried, imprisoned, held by an order, dormant, dead, stored) and
///     NPCs entering or leaving the region count for nothing either way. Goal transitions ("decided") are reported, not asserted: they are not
///     evaluations (the former clause (b), whose failure in run 20261126-222414 is kept as evidence).
/// </summary>
static class W21Assertion
{
    /// <summary>The region's AI evaluated in this window: some NPC present throughout evaluated, none stalled.</summary>
    public static bool Evaluates(RegionCounts r) => r.Think.Every > 0 && r.Think.Evaluated > 0 && r.Think.Evaluations > 0 && r.Think.Stalled == 0;

    /// <summary>Clause (b) alone over one region's windows: the last windows apart, and every established window (NPCs present throughout) of the separation.</summary>
    public static bool ClauseB(RegionCounts[] last, RegionCounts[] span) =>
        last.Length > 0 && last.All(Evaluates) && span.Count(r => r.Think.Throughout > 0) >= Math.Min(2, span.Length) && span.Where(r => r.Think.Throughout > 0).All(Evaluates);

    public static (bool Pass, string Detail) Evaluate(RegionCounts[] lastA, RegionCounts[] lastB, RegionCounts[] spanA, RegionCounts[] spanB)
    {
        bool perWindow = lastA.Length > 0 && lastB.Length > 0 && lastA.All(r => r.Advanced > 0) && lastB.All(r => r.Advanced > 0);
        bool evalA = ClauseB(lastA, spanA), evalB = ClauseB(lastB, spanB);
        bool evaluations = spanA.Length > 0 && spanB.Length > 0 && evalA && evalB;
        int decidedA = spanA.Sum(r => Math.Max(0, r.Decided)), decidedB = spanB.Sum(r => Math.Max(0, r.Decided));
        string Rows(RegionCounts[] rows) => string.Join("; ", rows.Select(r => $"tick {r.Tick}: {r}"));
        string Span(RegionCounts[] rows) => $"{rows.Count(r => r.Think.Throughout > 0)} established windows, evaluations per window "
            + string.Join(",", rows.Select(r => r.Think.Evaluations)) + ", NPCs evaluating " + string.Join(",", rows.Select(r => r.Think.Evaluated))
            + ", stalled " + rows.Sum(r => r.Think.Stalled) + ", ineligible " + string.Join(",", rows.Select(r => r.Think.Ineligible))
            + ", goal take-ups " + rows.Sum(r => r.Think.GoalTakeUps) + $", expected per eligible NPC per window {(rows.FirstOrDefault().Think.Every > 0 ? 300 / rows.First().Think.Every : 0)}";
        return (perWindow && evaluations,
            $"(a) in each of the last {lastA.Length} windows apart, NPCs advancing a plan: A's region [{Rows(lastA)}], B's region [{Rows(lastB)}]: {(perWindow ? "met" : "NOT met")}; "
            + $"(b) the AI evaluated in each region (last windows and every established window of the {spanA.Length} of the separation): A's region {(evalA ? "met" : "NOT met")} [{Span(spanA)}], "
            + $"B's region {(evalB ? "met" : "NOT met")} [{Span(spanB)}]; goal transitions over the separation (reported, not asserted): A's region {decidedA}, B's region {decidedB}");
    }

    /// <summary>The former clause (b) (a goal transition over the separation in each region), reported beside the assertion for the record.</summary>
    public static bool FormerDecisions(RegionCounts[] spanA, RegionCounts[] spanB) => spanA.Sum(r => Math.Max(0, r.Decided)) > 0 && spanB.Sum(r => Math.Max(0, r.Decided)) > 0;

    /// <summary>The former proxy (a new path request in each region in each window), reported beside the assertion for the record.</summary>
    public static bool FormerProxy(RegionCounts[] lastA, RegionCounts[] lastB) =>
        lastA.All(r => r.Moved > 0 && r.Asked > 0) && lastB.All(r => r.Moved > 0 && r.Asked > 0);
}

/// <summary>What the host recorded about persons, at one report window and in its npc-lifecycle record (PlayHost.Report, ObserveLifecycle).</summary>
sealed record IdentityEvidence(
    ulong[] FirstVisit, long FirstVisitTick, HashSet<ulong> HeldAtReunion, long ReunionTick,
    HashSet<ulong> RegionB, HashSet<ulong> Living, HashSet<ulong> Dead, HashSet<ulong> Held, HashSet<string> Loaded, long SecondVisitTick,
    List<(long Tick, string Event, ulong Person, string Zone, string Detail)> Events)
{
    public static List<(long, string, ulong, string, string)> EventsOf(HostProcess host) =>
        [.. host.Logged("npc-lifecycle").Select(l =>
        {
            var at = l.GetProperty("at");
            return (l.GetProperty("tick").GetInt64(), l.GetProperty("event").GetString()!, l.GetProperty("person").GetUInt64(),
                WorldLayout.ZoneOf(at[0].GetSingle(), at[2].GetSingle()).ToString(), l.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "");
        })];

    static HashSet<ulong> Numbers(JsonElement e, string name) => e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Select(x => x.GetUInt64())] : [];
    static HashSet<ulong> PeopleOf(JsonElement window, string seat) =>
        Numbers(window.GetProperty("coverage").GetProperty("regions").EnumerateArray().First(x => x.GetProperty("seat").GetString() == seat), "people");

    public static IdentityEvidence From(JsonElement firstVisitWindow, JsonElement reunion, JsonElement secondVisit, List<(long, string, ulong, string, string)> events)
    {
        var cov = secondVisit.GetProperty("coverage");
        return new([.. PeopleOf(firstVisitWindow, "B").Order()], firstVisitWindow.GetProperty("tick").GetInt64(), Numbers(reunion.GetProperty("coverage"), "heldPeople"),
            reunion.GetProperty("tick").GetInt64(), PeopleOf(secondVisit, "B"), Numbers(cov, "livingPeople"), Numbers(cov, "deadPeople"), Numbers(cov, "heldPeople"),
            [.. cov.GetProperty("loadedZones").EnumerateArray().Select(z => z.GetString()!)], secondVisit.GetProperty("tick").GetInt64(), events);
    }
}

/// <summary>
/// W4.2, "a region visited before comes back with the same persons", as persistent identity continuity, not geographic permanence. Every person of
/// seat B's region at the end of the first visit is accounted for at the second visit from authoritative evidence, never by exclusion:
/// in B's region again; alive elsewhere in the world (it travelled); dead (a body in the world, or a death in the lifecycle record); removed by an
/// engine rule (the lifecycle record's removal, with its rule); or held out of the world with a storage record whose zone is not active now. Failures:
/// held although the zone it was stored in is active again (it should have come back), held without a storage record, back in the world after being
/// held at the reunion without a return record, its number made again (created), both held and in the world (duplicate), or none of these
/// (unexplained disappearance). The restore path must be exercised: some of B's persons held at the reunion in zones that are active again.
/// </summary>
static class W42Assertion
{
    public sealed record Outcome(bool Pass, Dictionary<string, List<ulong>> Classes, List<string> Failures, int RestoredExercised)
    {
        public string Summary() =>
            string.Join(", ", Classes.Where(c => c.Value.Count > 0).Select(c => $"{c.Value.Count} {c.Key}"))
            + $"; restore path: {RestoredExercised} held at the reunion in zones active again" + (Failures.Count > 0 ? $"; FAILURES: {string.Join("; ", Failures.Take(8))}" : "; no failure");
    }

    public static Outcome Evaluate(IdentityEvidence e)
    {
        var classes = new Dictionary<string, List<ulong>>
        {
            ["back in B's region"] = [], ["alive elsewhere in the world"] = [], ["dead"] = [], ["removed by an engine rule"] = [],
            ["held, stored outside the active zones"] = [],
        };
        var failures = new List<string>();
        int restored = 0;
        foreach (ulong p in e.FirstVisit)
        {
            var evs = e.Events.Where(x => x.Person == p && x.Tick > e.FirstVisitTick && x.Tick <= e.SecondVisitTick).OrderBy(x => x.Tick).ToList();
            bool inB = e.RegionB.Contains(p), living = e.Living.Contains(p), dead = e.Dead.Contains(p), held = e.Held.Contains(p);
            bool died = evs.Any(x => x.Event == "died"), removed = evs.Any(x => x.Event == "removed");
            var lastStored = evs.LastOrDefault(x => x.Event == "stored");
            bool returnedAfterReunion = evs.Any(x => x.Event == "returned" && x.Tick > e.ReunionTick);
            bool heldAtReunion = e.HeldAtReunion.Contains(p);
            var storedAtReunion = evs.LastOrDefault(x => x.Event == "stored" && x.Tick <= e.ReunionTick);
            bool restorable = heldAtReunion && storedAtReunion.Event is not null && e.Loaded.Contains(storedAtReunion.Zone);
            if (restorable) restored++;

            if (evs.Any(x => x.Event == "created")) { failures.Add($"person {p}: its number was made again (created) after the first visit"); continue; }
            if (held && (living || dead)) { failures.Add($"person {p}: held out of the world and in it at once (duplicate)"); continue; }
            if (inB && !(living || dead)) { failures.Add($"person {p}: in B's region but not among the world's bodies"); continue; }
            if ((inB || living) && heldAtReunion && !returnedAfterReunion)
            { failures.Add($"person {p}: held at the reunion, in the world again without a return record (made anew?)"); continue; }
            if (inB) { classes["back in B's region"].Add(p); continue; }
            if (living) { classes["alive elsewhere in the world"].Add(p); continue; }
            if (dead || died) { classes["dead"].Add(p); continue; }
            if (removed) { classes["removed by an engine rule"].Add(p); continue; }
            if (held)
            {
                if (lastStored.Event is null) { failures.Add($"person {p}: held without a storage record"); continue; }
                if (e.Loaded.Contains(lastStored.Zone)) { failures.Add($"person {p}: held although zone {lastStored.Zone} it was stored in (tick {lastStored.Tick}) is active again"); continue; }
                classes["held, stored outside the active zones"].Add(p);
                continue;
            }
            failures.Add($"person {p}: unaccounted for (not in the world, not held, no death or removal record): an unexplained disappearance");
        }
        return new(failures.Count == 0 && restored > 0 && e.FirstVisit.Length > 0, classes, failures, restored);
    }

    /// <summary>The former assumption (every first-visit person held at the reunion back in B's region), reported beside the assertion for the record.</summary>
    public static bool FormerAssumption(IdentityEvidence e) => e.FirstVisit.Where(e.HeldAtReunion.Contains) is var kept && kept.Any() && kept.All(e.RegionB.Contains);

    /// <summary>
    /// The negative controls: the run's own evidence with one injected fault each, which the assertion must reject. Returns (name, rejected, detail).
    /// </summary>
    public static List<(string Name, bool Rejected, string Detail)> NegativeControls(IdentityEvidence e)
    {
        var results = new List<(string, bool, string)>();
        var good = Evaluate(e);
        // A person shown back in B's region after being held at the reunion (the restore path), else any person back in B's region.
        ulong? back = good.Classes["back in B's region"].Where(e.HeldAtReunion.Contains).Cast<ulong?>().FirstOrDefault() ?? good.Classes["back in B's region"].Cast<ulong?>().FirstOrDefault();
        if (back is not { } p) { results.Add(("all", false, "no person back in B's region to inject a fault on")); return results; }
        IdentityEvidence Without(ulong q) => e with { RegionB = [.. e.RegionB.Where(x => x != q)], Living = [.. e.Living.Where(x => x != q)], Dead = [.. e.Dead.Where(x => x != q)] };
        // N1: the person's body gone from the world with no record of why.
        var n1 = Evaluate(Without(p));
        results.Add(("N1 unexplained disappearance", !n1.Pass && n1.Failures.Any(f => f.StartsWith($"person {p}:")), $"person {p} removed from the world's bodies at the second visit: {n1.Summary()}"));
        // N2: the person both in the world and held for its squad's return.
        var n2 = Evaluate(e with { Held = [.. e.Held, p] });
        results.Add(("N2 duplicate identity", !n2.Pass && n2.Failures.Any(f => f.StartsWith($"person {p}:")), $"person {p} also among the held persons: {n2.Summary()}"));
        // N3: the person replaced by a new identity: its body gone, a new number made in its place in B's region.
        ulong q = e.Living.Concat(e.Dead).Concat(e.Held).DefaultIfEmpty(0UL).Max() + 1000;
        var replaced = Without(p) with
        {
            RegionB = [.. e.RegionB.Where(x => x != p), q], Living = [.. e.Living.Where(x => x != p), q],
            Events = [.. e.Events, (e.SecondVisitTick - 1, "created", q, "", "injected: a new person in place of " + p)],
        };
        var n3 = Evaluate(replaced);
        results.Add(("N3 identity replaced", !n3.Pass && n3.Failures.Any(f => f.StartsWith($"person {p}:")), $"person {p} replaced by a new number {q} in B's region: {n3.Summary()}"));
        // N4: a person held at the reunion stays held although its zone is active again (its platoon never came back).
        var n4e = Without(p) with { Held = [.. e.Held, p], Events = [.. e.Events.Where(x => !(x.Person == p && x.Event == "returned" && x.Tick > e.ReunionTick))] };
        bool restorableP = e.HeldAtReunion.Contains(p);
        var n4 = Evaluate(n4e);
        results.Add(("N4 not restored", restorableP ? !n4.Pass && n4.Failures.Any(f => f.StartsWith($"person {p}:")) : false,
            restorableP ? $"person {p} left held (its return record dropped) though its zone is active: {n4.Summary()}" : $"person {p} was not held at the reunion: control not applicable"));
        return results;
    }
}

// Kenshi: Crossroads C11 assignment 6 (closure): the engine's think record and W2.1 clause (b), engine-free (TC). GPL-3.0-or-later.
// The real engine (the pinned Meitou.Simulation with every stored diff, think-observation included) on the pinned upstream's synthetic test town
// (tests/Meitou.Tests/Simulation/SyntheticTown.cs, compiled in unchanged): no Kenshi data, safe while the owner plays. The same ThinkMeter the host
// reports with, and the same clause (b) evaluator the W walk asserts with, are applied to windows of 300 ticks (the host's report window).
// TC1 NPCs evaluate and keep their goals; TC2 NPCs respond to changed circumstances (night: goals taken up anew); TC3 an NPC knocked out is
// ineligible (its turns held, never stalled) and evaluates again after; TC4 the think path suppressed (the engine's own AiSettings.ThinkEveryTicks
// so long that no turn comes) while NPCs keep walking: clause (b) rejects it although movement goes on; TC5 behavioural neutrality (the record
// tampered between ticks leaves every state hash unchanged: the simulation never reads it); TC6 aggregation safety (1 and 4 worker threads give the
// same record per person and the same state hashes); TC7 identity (a reused slot, another person, a new mind are never compared with the old record).
using System.Numerics;
using System.Reflection;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;
using Meitou.Tests.Simulation;
using SimWorld = Meitou.Simulation.World;

namespace Crossroads.Play.Tests;

static class ThinkChecks
{
    const int Window = 300;

    /// <summary>
    /// The synthetic town's residents with an AI package of hours, in the upstream AI tests' record form (AiTests.Records, AiTests.Task): patrol the
    /// town from 6 to 22, sit around from 22 to 6, so they walk by day and their goals change when night falls. The pinned town alone gives its
    /// residents no package (every NPC holds Idle and nothing walks: the first TC run, 20261127-014447).
    /// </summary>
    static FcsRecord Task(string id, TaskType type, TaskPriority tier)
    {
        var r = SyntheticTown.Rec(id, FcsRecordType.AiTask, type.ToString());
        r.Ints["enum"] = (int)type; r.Ints["classification"] = (int)tier; r.Ints["targeting"] = (int)TaskTargetType.Specific; r.Ints["ending"] = 0;
        return r;
    }

    static List<FcsRecord> Package()
    {
        var patrol = Task("901-t", TaskType.PatrolTown, TaskPriority.NonUrgent);
        var sit = Task("902-t", TaskType.SitAround, TaskPriority.NonUrgent);
        var package = SyntheticTown.Rec("910-t", FcsRecordType.AiPackage, "TC hours");
        package.References["Leader AI Goals"] = package.References["Squad AI Goals"] = [SyntheticTown.Ref("901-t", 6, 22, 0), SyntheticTown.Ref("902-t", 22, 6, 0)];
        return [patrol, sit, package];
    }

    static SimWorld Town(int threads, AiSettings? ai = null)
    {
        var data = SyntheticTown.Data(SyntheticTown.Database(residentSquads: 3, roaming: true, anatomy: true, extra: Package(),
            changePatrol: p => p.References["AI packages"] = [SyntheticTown.Ref("910-t", 0)]));
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var systems = StandardSystems.Build(data, walk, new StandardSystemOptions
        {
            Parts = StandardParts.Population | StandardParts.Player | StandardParts.Movement | StandardParts.Ai | StandardParts.Body, SynchronousPaths = true, Ai = ai,
        }).Systems;
        var world = new SimWorld(new WorldSettings { Seed = 5, Threads = threads, StartHours = 24 + 13, MinPartitionSize = 4, PublishSnapshots = false }, walk, systems);
        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = 0 });
        return world;
    }

    static void Dispose(SimWorld w) { w.Dispose(); foreach (var s in w.Systems) (s as IDisposable)?.Dispose(); }

    static IEnumerable<int> Npcs(SimWorld w)
    {
        for (int s = 0; s < w.Characters.HighWater; s++)
            if (w.Characters.Previous[s].Alive && w.Characters.Cold(s) is { IsPlayer: false, Ai: not null }) yield return s;
    }

    /// <summary>One window over every NPC of the town (the town is the region): the marks at both ends, the classes, and movement.</summary>
    sealed record WindowResult(long Tick, Dictionary<int, (ThinkClass Class, long Evaluations, long Turns, long Held, long TakeUps)> Npc, int Moved, RegionCounts Counts)
    {
        public int Count(ThinkClass c) => Npc.Values.Count(v => v.Class == c);
        public override string ToString() => $"tick {Tick}: {Counts.Think}; {Moved} moved";
    }

    static WindowResult RunWindow(SimWorld w, Action? during = null)
    {
        var before = Npcs(w).ToDictionary(s => s, s => (Mark: ThinkMeter.Mark(w, s), At: w.Characters.Previous[s].Position));
        during?.Invoke();
        w.RunTicks(Window);
        var npc = new Dictionary<int, (ThinkClass, long, long, long, long)>();
        int moved = 0;
        foreach (int s in Npcs(w))
        {
            if (!before.TryGetValue(s, out var b)) continue;
            npc[s] = ThinkMeter.Classify(b.Mark, ThinkMeter.Mark(w, s));
            if (Vector3.Distance(b.At, w.Characters.Previous[s].Position) > 1) moved++;
        }
        int C(ThinkClass c) => npc.Values.Count(v => v.Item1 == c);
        var think = new ThinkCounts(ThinkMeter.ThinkEvery(w), npc.Count, Npcs(w).Count(s => ThinkMeter.Eligible(w, s)), npc.Count - C(ThinkClass.Unpaired) - C(ThinkClass.NoMind),
            C(ThinkClass.Retained) + C(ThinkClass.Changed), C(ThinkClass.Retained), C(ThinkClass.Changed), C(ThinkClass.Ineligible), C(ThinkClass.Stalled), 0, C(ThinkClass.Unpaired),
            npc.Values.Sum(v => v.Item2), npc.Values.Sum(v => v.Item3), npc.Values.Sum(v => v.Item4), npc.Values.Sum(v => v.Item5), -1);
        // Advanced (clause a) stands for movement here: the host's plan-cursor measure needs its own baseline; moved bodies show movement goes on.
        return new(w.Tick, npc, moved, new RegionCounts(w.Tick, npc.Count, moved, 0, 0, moved, 0, 0, think, Window));
    }

    public static void Run(Action<string, bool, string> check)
    {
        // ---- TC1, TC2, TC3 on one town ----
        var w = Town(2);
        try
        {
            w.RunTicks(600);   // the population is made and the minds take up their first goals
            var calm = new[] { RunWindow(w), RunWindow(w) };
            int every = ThinkMeter.ThinkEvery(w);
            var kept = calm[1].Npc.Where(kv => kv.Value.Class == ThinkClass.Retained).ToArray();
            var perNpc = calm[1].Npc.Values.Where(v => v.Class is ThinkClass.Retained or ThinkClass.Changed).Select(v => v.Evaluations).DefaultIfEmpty(0).ToArray();
            bool goalsKept = kept.Length > 0 && kept.All(kv => w.Characters.Cold(kv.Key)!.Ai!.Goal is not null);
            check("TC1 NPCs evaluate at the engine's cadence and keep their goals: evaluations without a goal change are counted; none stalled",
                every == 15 && kept.Length > 0 && goalsKept && calm.All(c => c.Count(ThinkClass.Stalled) == 0) && perNpc.Min() >= Window / every - 1
                && W21Assertion.ClauseB([calm[1].Counts], [.. calm.Select(c => c.Counts)]),
                $"cadence every {every} ticks ({Window / every} turns per {Window}-tick window); windows: {string.Join(" | ", calm.Select(c => c.ToString()))}; in the second, {kept.Length} NPCs evaluated "
                + $"and kept their goal ({string.Join(", ", kept.Take(4).Select(kv => $"slot {kv.Key}: {kv.Value.Evaluations} evaluations, goal {w.Characters.Cold(kv.Key)!.Ai!.Goal?.Task.Type}"))}); "
                + $"evaluations per evaluating NPC {perNpc.Min()}-{perNpc.Max()}; clause (b) accepts");

            // TC2: night falls: the residents' goals change (the package's hours), each change made in an evaluation.
            var goalsBefore = Npcs(w).ToDictionary(s => s, s => w.Characters.Cold(s)!.Ai!.Goal?.Task.Type);
            var night = RunWindow(w, () => w.GameHours = 24 + 22.5);
            var changed = night.Npc.Where(kv => kv.Value.Class == ThinkClass.Changed).ToArray();
            string changes = string.Join(", ", changed.Take(6).Select(kv => $"slot {kv.Key}: {goalsBefore.GetValueOrDefault(kv.Key)} -> {w.Characters.Cold(kv.Key)!.Ai!.Goal?.Task.Type} ({kv.Value.TakeUps} take-up(s) in {kv.Value.Evaluations} evaluations)"));
            check("TC2 NPCs respond to changed circumstances: night falls and goals are taken up anew, each in an evaluation",
                changed.Length > 0 && changed.All(kv => kv.Value.Evaluations >= kv.Value.TakeUps) && night.Count(ThinkClass.Stalled) == 0,
                $"{night}; goal changes: {changes}");

            // TC3: one NPC knocked out (the engine's DebugKnockOut, 20 s = 600 ticks): its turns come and are held; then it evaluates again.
            w.GameHours = 24 + 13;
            RunWindow(w);
            int victim = Npcs(w).First(s => ThinkMeter.Eligible(w, s) && w.Characters.Cold(s)!.Medical is not null);
            var id = w.Characters.IdOf(victim);
            // The window starts with the knock-out (applied at its first tick) and lies inside it (20 s > 300 ticks at 30 Hz).
            var down = RunWindow(w, () => w.Commands.Enqueue(new DebugKnockOut([id], 20) { Tick = w.Tick }));
            bool wasDown = w.Characters.Cold(victim)!.Medical is { Incapacitated: true };
            var coming = RunWindow(w);
            for (int i = 0; i < 4 && w.Characters.Cold(victim)!.Medical is { Incapacitated: true }; i++) coming = RunWindow(w);
            var up = RunWindow(w);
            var vd = down.Npc[victim]; var vu = up.Npc.GetValueOrDefault(victim);
            check("TC3 an NPC knocked out is ineligible: its think turns come and are held (no evaluation), never classed stalled; it evaluates again after it comes round",
                wasDown && vd.Class == ThinkClass.Ineligible && vd.Evaluations == 0 && vd.Held > 0 && vd.Held == vd.Turns && down.Count(ThinkClass.Stalled) == 0
                && vu.Class is ThinkClass.Retained or ThinkClass.Changed,
                $"slot {victim}: window inside the knock-out {vd} (class, evaluations, turns, held, take-ups; down at its end: {wasDown}); window it came round in {coming.Npc.GetValueOrDefault(victim)}; "
                + $"window after {vu}; the others in the knock-out window: {down}");
        }
        finally { Dispose(w); }

        // ---- TC4: the think path suppressed while NPCs keep walking ----
        var normal = Town(2); var quiet = Town(2, new AiSettings { ThinkEveryTicks = 1_000_000 });
        try
        {
            normal.RunTicks(600); quiet.RunTicks(600);
            var n = new[] { RunWindow(normal), RunWindow(normal) };
            var q = new[] { RunWindow(quiet), RunWindow(quiet) };
            bool walking = q.All(r => r.Moved > 0);
            bool rejected = !W21Assertion.ClauseB([q[1].Counts], [.. q.Select(r => r.Counts)]);
            bool accepted = W21Assertion.ClauseB([n[1].Counts], [.. n.Select(r => r.Counts)]);
            check("TC4 the AI's think suppressed (no turn comes) while NPCs keep walking: clause (b) rejects it, though movement goes on; the same town thinking normally is accepted",
                walking && rejected && accepted && q.All(r => r.Count(ThinkClass.Stalled) > 0),
                $"suppressed (AiSettings.ThinkEveryTicks 1,000,000, the engine's own setting: a mind then thinks only when asked or its blackboard changes): {string.Join(" | ", q.Select(r => r.ToString()))}; "
                + $"normal: {string.Join(" | ", n.Select(r => r.ToString()))}; clause (b) on the suppressed town: {(rejected ? "rejected" : "ACCEPTED")}, on the normal one: {(accepted ? "accepted" : "REJECTED")}");
        }
        finally { Dispose(normal); Dispose(quiet); }

        // ---- TC5: behavioural neutrality ----
        var a = Town(2); var b = Town(2);
        try
        {
            var setters = typeof(AiThinkObservation).GetProperties().Where(p => p.PropertyType == typeof(long)).Select(p => p.GetSetMethod(true)!).ToArray();
            var rng = new Random(7);
            int equal = 0, steps = 0; long tampered = 0;
            for (int i = 0; i < 40; i++)
            {
                a.RunTicks(30); b.RunTicks(30); steps++;
                foreach (int s in Npcs(b)) { var o = b.Characters.Cold(s)!.Ai!.Observed; foreach (var set in setters) { set.Invoke(o, [rng.NextInt64(-1000, 1_000_000)]); tampered++; } }
                if (a.StateHash() == b.StateHash()) equal++;
            }
            check("TC5 behavioural neutrality: the think record tampered with between ticks changes no state hash (the simulation never reads it, nor saves or hashes it)",
                equal == steps && tampered > 0,
                $"{equal}/{steps} state hashes equal over {steps * 30} ticks, {tampered} counter values overwritten at random in one of two identical towns; the record is written only in AiSystem.Think, "
                + "draws no random number, and AiMind.Hash and the save never name it");
        }
        finally { Dispose(a); Dispose(b); }

        // ---- TC6: aggregation safety across worker threads ----
        var one = Town(1); var four = Town(4);
        try
        {
            one.RunTicks(1500); four.RunTicks(1500);
            Dictionary<ulong, (long, long, long, long)> Record(SimWorld x) => Npcs(x)
                .ToDictionary(s => (ulong)s * 100000UL + (ulong)x.Characters.Previous[s].Generation, s => { var o = x.Characters.Cold(s)!.Ai!.Observed; return (o.Turns, o.Evaluations, o.Held, o.GoalTakeUps); });
            var r1 = Record(one); var r4 = Record(four);
            bool same = r1.Count > 0 && r1.Count == r4.Count && r1.All(kv => r4.TryGetValue(kv.Key, out var v) && v == kv.Value);
            check("TC6 aggregation safety: one and four worker threads give the same think record for every NPC and the same state hash",
                same && one.StateHash() == four.StateHash(),
                $"{r1.Count} NPCs, records identical: {same}; {r1.Values.Sum(v => v.Item2)} evaluations in all; state hashes equal: {one.StateHash() == four.StateHash()} (the parallel think writes each mind from its own slot's partition only)");
        }
        finally { Dispose(one); Dispose(four); }

        // ---- TC7: identity of the record across a window ----
        var mindA = new AiMind { Squad = new Squad { Id = 1, TemplateId = "t" } }; var mindB = new AiMind { Squad = new Squad { Id = 1, TemplateId = "t" } };
        var before = new ThinkMark(3, 41, mindA, 100, 90, 10, 2, 500, true);
        var reused = ThinkMeter.Classify(before, new ThinkMark(4, 77, mindB, 5, 5, 0, 1, 800, true));          // the slot taken by another character
        var otherPerson = ThinkMeter.Classify(before, new ThinkMark(3, 77, mindA, 120, 110, 10, 2, 800, true)); // same generation, another person key
        var newMindIdle = ThinkMeter.Classify(before, new ThinkMark(3, 41, mindB, 0, 0, 0, 0, -1, true));       // a new mind, no turn yet
        var newMindThinks = ThinkMeter.Classify(before, new ThinkMark(3, 41, mindB, 4, 3, 1, 0, 790, true));    // a new mind: all its counts are inside
        var same2 = ThinkMeter.Classify(before, new ThinkMark(3, 41, mindA, 100, 90, 10, 2, 500, true));         // same mind, nothing in the window
        check("TC7 identity: a reused slot, another person or a new mind is never compared with the old record; the same mind with no turn in a window is stalled",
            reused.Class == ThinkClass.Unpaired && otherPerson.Class == ThinkClass.Unpaired && newMindIdle.Class == ThinkClass.Unpaired
            && newMindThinks is { Class: ThinkClass.Retained, Evaluations: 3 } && same2.Class == ThinkClass.Stalled,
            $"reused slot: {reused.Class}; other person: {otherPerson.Class}; new mind without a turn: {newMindIdle.Class}; new mind with 3 evaluations: {newMindThinks.Class} ({newMindThinks.Evaluations}); "
            + $"same mind, no turn: {same2.Class}");
    }
}

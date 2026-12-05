// Kenshi: Crossroads C11 assignment 6 (closure): the host's record of the one-tick steps its own world makes (test trace `host-jump`), observed
// after every engine tick, a commit's hold tick included. GPL-3.0-or-later.
// The record before this correction compared a person with the frame streamed exactly one tick before, at streaming time. A main-loop step that
// completes a commit ticks the world twice (the step's tick T, then the hold tick T + 1) and streams once (T + 1), so neither T nor T + 1 had a
// streamed predecessor one tick before: a step made at either was never recorded (run 20261126-222414: person 43's 62-unit ledge step at the hold
// tick 1815 of revision 2, shown by both clients as a placement the record did not hold). Observation only: it reads positions after a tick and
// changes nothing.
using System.Numerics;

namespace Crossroads.Play;

/// <summary>
/// One-tick steps of the authoritative world, from consecutive observations of the same execution (world instance: a rollback or a restart is a new
/// execution, and ticks restart). A displacement over <see cref="Distance"/> between observations of two consecutive ticks is a verified one-tick
/// step; one between observations further apart (an engine tick was not observed: <see cref="Missing"/>) is kept as uncertain (a gap), never as a
/// one-tick step. A person absent from a tick's observation (out of the world) is forgotten, so a body made again is not taken for a step.
/// A tick observed twice is ignored (never recorded twice). Coverage counts say whether every tick of the execution was observed.
/// </summary>
public sealed class HostSteps
{
    /// <summary>The replica's placement distance (ReplicaClient.SnapDistance): a longer step in one tick is shown as a placement.</summary>
    public const float Distance = 60;

    public readonly record struct Step(Guid Execution, long Tick, long FromTick, ulong Person, Vector3 From, Vector3 To, string Phase)
    {
        /// <summary>Observed at the tick before and at this one: a one-tick step.</summary>
        public bool Verified => FromTick == Tick - 1;
        public float Length => Vector3.Distance(From, To);
    }

    readonly Dictionary<ulong, (long Tick, Vector3 At)> last = [];

    /// <summary>The execution observed now.</summary>
    public Guid Execution { get; private set; }
    /// <summary>The first and last tick observed in this execution (-1: none).</summary>
    public long FirstTick { get; private set; } = -1;
    public long LastTick { get; private set; } = -1;
    /// <summary>Ticks observed in this execution.</summary>
    public long Observed { get; private set; }
    /// <summary>Ticks between the first and the last observed that were not observed (0: every tick was).</summary>
    public long Missing { get; private set; }
    /// <summary>Observations of a tick already observed (ignored).</summary>
    public long Duplicates { get; private set; }
    /// <summary>Displacements over the distance between non-consecutive observations of a person (uncertain).</summary>
    public long Gaps { get; private set; }
    /// <summary>Verified one-tick steps recorded in this execution.</summary>
    public long Steps { get; private set; }
    /// <summary>
    /// The largest displacement of any person between observations of consecutive ticks that was not a step (at most <see cref="Distance"/>), in
    /// this execution: with every tick observed, no body moved farther in a tick without a recorded step.
    /// </summary>
    public float MaxWalk { get; private set; }

    /// <summary>Every tick observed from <paramref name="from"/> to <paramref name="to"/> in <paramref name="execution"/>.</summary>
    public bool Covers(Guid execution, long from, long to) =>
        execution == Execution && Missing == 0 && FirstTick >= 0 && from >= FirstTick && to <= LastTick && Observed == LastTick - FirstTick + 1;

    /// <summary>
    /// Observes the world's state after one engine tick (<paramref name="phase"/>: which host step ticked it). Returns the displacements over the
    /// distance since each person's previous observation (verified one-tick steps, or gaps).
    /// </summary>
    public List<Step> Observe(Guid execution, long tick, string phase, IEnumerable<(ulong Person, Vector3 At)> people)
    {
        var found = new List<Step>();
        if (execution != Execution)
        {
            Execution = execution; last.Clear();
            FirstTick = tick; LastTick = tick - 1; Observed = 0; Missing = 0; Duplicates = 0; Gaps = 0; Steps = 0; MaxWalk = 0;
        }
        if (tick <= LastTick) { Duplicates++; return found; }
        if (Observed > 0 && tick > LastTick + 1) Missing += tick - LastTick - 1;
        LastTick = tick; Observed++;
        foreach (var (person, at) in people)
        {
            if (last.TryGetValue(person, out var was))
            {
                float d = Vector3.Distance(was.At, at);
                if (d > Distance)
                {
                    var step = new Step(execution, tick, was.Tick, person, was.At, at, phase);
                    if (step.Verified) Steps++; else Gaps++;
                    found.Add(step);
                }
                else if (was.Tick == tick - 1 && d > MaxWalk) MaxWalk = d;
            }
            last[person] = (tick, at);
        }
        // A person not in the world at this tick (stored, removed) is forgotten: a body made again later is a new body (a replica places it as one,
        // never as a step), not a displacement of the old one.
        foreach (var gone in last.Where(e => e.Value.Tick != tick).Select(e => e.Key).ToArray()) last.Remove(gone);
        return found;
    }
}

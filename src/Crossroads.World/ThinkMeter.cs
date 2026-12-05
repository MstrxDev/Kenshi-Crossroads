// Kenshi: Crossroads C11 assignment 6 (closure): the AI's evaluations per NPC and report window, read from the engine's own think record
// (AiMind.Observed, stored engine diff src/Crossroads.Replica/Engine/think-observation-v0.24.0.diff). GPL-3.0-or-later.
// Observation only: it reads the live world between ticks and changes nothing. Reusable for any world-simulation verification (W2.1, W21C, the
// engine-free TC checks; a future Kenshi: Alive interoperability check could read the same engine record without depending on Crossroads).
using Meitou.Simulation;
using Meitou.Simulation.Ai;

namespace Crossroads.Play;

/// <summary>
/// One character's think record at one report boundary: the slot's generation, the person key and the mind object (a slot freed and taken by
/// another character, or a new mind, is never compared with the old record), the engine's cumulative counts (<see cref="AiThinkObservation"/>),
/// and whether the character could evaluate at that moment (<see cref="ThinkMeter.Eligible"/>).
/// </summary>
public readonly record struct ThinkMark(int Generation, ulong Person, AiMind? Mind, long Turns, long Evaluations, long Held, long GoalTakeUps,
    long LastEvaluation, bool Eligible);

/// <summary>What the AI did for one character over one window (<see cref="ThinkMeter.Classify"/>).</summary>
public enum ThinkClass
{
    /// <summary>No mind now: not a subject of the AI's think (an animal without a blackboard's squad, a body).</summary>
    NoMind,
    /// <summary>Not the same character and mind at both ends (a slot taken again, a mind made since): no window to judge.</summary>
    Unpaired,
    /// <summary>The chooser ran at least once and no goal was taken up anew: it evaluated and kept its goal (or a source's or order's pick).</summary>
    Retained,
    /// <summary>The chooser ran and a goal was taken up anew in one of its turns.</summary>
    Changed,
    /// <summary>No evaluation, and legitimately so: a turn came while its chooser was off (down, carried, imprisoned, held by an order), or it
    /// could not evaluate at one end of the window (asleep in the far cadence's dormancy, dead, down, carried, imprisoned, ordered, no blackboard).</summary>
    Ineligible,
    /// <summary>
    /// Able to evaluate at both ends, no turn held, and no evaluation in the whole window: the think gave it no turn. The engine gives every awake,
    /// stepping character with a mind and a blackboard a turn every <c>ThinkEveryTicks</c> (15 ticks at 1x; 20 turns in a 300-tick window), so a
    /// whole window without one is the AI evaluation stalled for that character.
    /// </summary>
    Stalled,
}

public static class ThinkMeter
{
    /// <summary>
    /// Whether the character could evaluate at this moment, by the engine's own gates (public state only): a think turn needs it alive, awake
    /// (not dormant), with a mind whose squad has a blackboard (a player-faction mind chooses under an empty one); its chooser runs unless it is
    /// down, carried, imprisoned or held by its order (<c>AiSystem.ChooserRuns</c>). A caged prisoner's think is counted ineligible (conservative).
    /// </summary>
    public static bool Eligible(World w, int slot)
    {
        var hot = w.Characters.Previous[slot];
        return w.Characters.Cold(slot) is { Ai: { } mind } cold && hot.Alive && !hot.Dormant && !ReplicaBodies.IsDead(cold)
            && (mind.PlayerSide || mind.Squad.Ai is not null) && cold.Medical is not { Incapacitated: true } && cold.CarriedBy.IsNone && !cold.IsImprisoned
            && !DecisionSystem.Ordered(cold);
    }

    /// <summary>The character's think record now.</summary>
    public static ThinkMark Mark(World w, int slot)
    {
        var cold = w.Characters.Cold(slot);
        ulong person = cold?.QualificationPerson?.Number ?? 0;
        int generation = w.Characters.Previous[slot].Generation;
        if (cold?.Ai is not { } mind) return new(generation, person, null, 0, 0, 0, 0, -1, false);
        var o = mind.Observed;
        return new(generation, person, mind, o.Turns, o.Evaluations, o.Held, o.GoalTakeUps, o.LastEvaluationTick, Eligible(w, slot));
    }

    /// <summary>
    /// One character's window from its marks at both ends: the class and the engine's counts inside the window. Counts are compared only for the
    /// same slot generation, person and mind object; a mind made inside the window has all its counts inside it.
    /// </summary>
    public static (ThinkClass Class, long Evaluations, long Turns, long Held, long GoalTakeUps) Classify(ThinkMark before, ThinkMark now)
    {
        if (now.Mind is null) return (ThinkClass.NoMind, 0, 0, 0, 0);
        if (before.Generation != now.Generation || before.Person != now.Person) return (ThinkClass.Unpaired, 0, 0, 0, 0);
        bool same = ReferenceEquals(before.Mind, now.Mind);
        long e = now.Evaluations - (same ? before.Evaluations : 0), t = now.Turns - (same ? before.Turns : 0), h = now.Held - (same ? before.Held : 0),
            g = now.GoalTakeUps - (same ? before.GoalTakeUps : 0);
        if (e > 0) return (g > 0 ? ThinkClass.Changed : ThinkClass.Retained, e, t, h, g);
        if (!same) return (ThinkClass.Unpaired, e, t, h, g);
        if (h > 0 || !before.Eligible || !now.Eligible) return (ThinkClass.Ineligible, e, t, h, g);
        return (ThinkClass.Stalled, e, t, h, g);
    }

    /// <summary>The engine's think cadence in ticks at the world's speed (<c>AiSettings.ThinkEveryTicks</c> x speed steps); 0 without an AI.</summary>
    public static int ThinkEvery(World w) =>
        w.Systems.OfType<AiSystem>().FirstOrDefault() is { } ai ? w.Every(ai.Settings.ThinkEveryTicks) : 0;
}

// Kenshi: Crossroads C11 assignment 3. GPL-3.0-or-later.
// What a replica needs to show real-world co-op play (docs/c11-coop-combat.md), all of it read from the live world, none of it changing it:
//   - each person's body-state digest in every frame, and the body state itself (medical state and inventory, in the game's own save format)
//     pushed when the digest changes, at every commit for the commit's parties and both seats' characters, and on a replica's ask;
//   - the fighters' combat presentation in every frame (CoopBodies.Fighter);
//   - the digest of the loose items within the interest in every frame, and the list itself on a replica's ask.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;

namespace Crossroads.Play;

sealed partial class PlayHost
{
    /// <summary>A person's digest is computed again every this many ticks (staggered by person); a changed one is pushed at most this often.</summary>
    const int BodyEvery = 6, BodyPushGap = 10, BodiesPerTick = 12, GroundGap = 15;

    readonly Dictionary<ulong, uint> bodyDigests = [];
    readonly Dictionary<ulong, (uint Digest, long Tick)> bodyPushed = [];
    readonly ConcurrentQueue<(Subscriber Subscriber, ulong[] Numbers)> bodyAsks = new();
    readonly ConcurrentQueue<Subscriber> groundAsks = new();
    readonly Dictionary<Subscriber, long> groundServedAt = [];
    readonly List<(ulong Number, int Slot)> streamedPeople = [];
    CombatSystem? combatSystem; AnimationSystem? animationSystem; World? systemsOf;
    uint groundDigest; int groundCount; long groundRevision = -1, groundTick = -1;
    long bodyPushes, bodyAsked, bodyServed, bodyFailed, groundServed, fighterFrames, fighterEntries;
    double coopMs;

    /// <summary>A new live world (a load, a rollback): nothing computed or pushed for the old one applies.</summary>
    void CoopReset()
    {
        bodyDigests.Clear(); bodyPushed.Clear(); groundRevision = -1; groundTick = -1; systemsOf = null; streamedPeople.Clear();
        while (bodyAsks.TryDequeue(out _)) { }
        while (groundAsks.TryDequeue(out _)) { }
    }

    (CombatSystem? Combat, AnimationSystem? Animation) CoopSystems()
    {
        if (!ReferenceEquals(systemsOf, live.World))
        {
            systemsOf = live.World;
            combatSystem = live.World.Systems.OfType<CombatSystem>().FirstOrDefault();
            animationSystem = live.World.Systems.OfType<AnimationSystem>().FirstOrDefault();
        }
        return (combatSystem, animationSystem);
    }

    /// <summary>The body-state digest of a streamed person, computed again every <see cref="BodyEvery"/> ticks.</summary>
    uint BodyOf(ulong number, CharacterCold cold, long tick)
    {
        if (!bodyDigests.TryGetValue(number, out uint digest) || (tick + (long)(number % BodyEvery)) % BodyEvery == 0)
        {
            long t0 = Stopwatch.GetTimestamp();
            bodyDigests[number] = digest = BodyDigest.Of(cold);
            streamTickTicks += Stopwatch.GetTimestamp() - t0;
        }
        return digest;
    }

    // Diagnostics (C11 A3 walking-regression reconciliation): the per-frame co-op streaming work, which ServeCoop's coopMs does not include: the body
    // digests, the fighters and the loose-item digest, in all and the most in one tick. Reads a clock only.
    long streamTickTicks; double coopStreamMs, coopStreamMaxTickMs;
    void StreamCoopTick()
    {
        double ms = streamTickTicks * 1000.0 / Stopwatch.Frequency;
        coopStreamMs += ms; if (ms > coopStreamMaxTickMs) coopStreamMaxTickMs = ms;
        streamTickTicks = 0;
    }

    /// <summary>The combat presentation of the streamed persons that show something of a fight.</summary>
    FighterState[] Fighters()
    {
        long t0 = Stopwatch.GetTimestamp();
        try { return FightersNow(); }
        finally { streamTickTicks += Stopwatch.GetTimestamp() - t0; }
    }

    FighterState[] FightersNow()
    {
        var (combat, animation) = CoopSystems();
        if (combat is null) return [];
        var w = live.World; var table = w.Characters;
        ulong PersonOf(int slot, int generation) =>
            slot >= 0 && slot < table.HighWater && table.Previous[slot].Alive && table.Previous[slot].Generation == generation && table.Cold(slot)?.QualificationPerson is { } p ? p.Number : 0;
        var list = new List<FighterState>();
        foreach (var (_, slot) in streamedPeople)
            if (CoopBodies.Fighter(w, combat, animation, slot, PersonOf) is { } f) list.Add(f);
        if (list.Count > PlayFrame.MaxFighters) list.RemoveRange(PlayFrame.MaxFighters, list.Count - PlayFrame.MaxFighters);
        if (list.Count > 0) { fighterFrames++; fighterEntries += list.Count; }
        return [.. list];
    }

    /// <summary>The digest and count of the loose items within the interest, computed again when they change or every second.</summary>
    (uint Digest, int Count) Ground(Func<Vector3, bool> inside)
    {
        var w = live.World;
        if (w.GroundItems.Revision != groundRevision || w.Tick - groundTick >= 30)
        {
            long t0 = Stopwatch.GetTimestamp();
            var items = CoopBodies.Ground(w, inside);
            groundDigest = GroundList.DigestOf(items); groundCount = items.Count; groundRevision = w.GroundItems.Revision; groundTick = w.Tick;
            streamTickTicks += Stopwatch.GetTimestamp() - t0;
        }
        return (groundDigest, groundCount);
    }

    /// <summary>
    /// Between ticks, after the frame: the body states that changed (pushed to every replica), the replicas' asks for body states and for the ground
    /// list. <paramref name="commit"/>: the parties of a just-committed group, pushed whatever their digest says (exact values at each commit).
    /// </summary>
    void ServeCoop(Func<Vector3, bool> inside, IEnumerable<ulong>? commit = null)
    {
        if (subscribers.Count == 0) { while (bodyAsks.TryDequeue(out _)) { } while (groundAsks.TryDequeue(out _)) { } return; }
        var watch = Stopwatch.StartNew();
        var w = live.World; var clock = WorldContent.Clock(w);
        int budget = BodiesPerTick;
        void Push(ulong number, int slot, IEnumerable<Subscriber> to, bool asked)
        {
            if (w.Characters.Cold(slot) is not { } cold) return;
            try
            {
                uint digest = BodyDigest.Of(cold);
                byte[] bytes = new BodyState(digest, ReplicaBodies.Describe(w, content.Data, clock, execution, slot, describeRaces)).Encode();
                foreach (var s in to) s.Send(PlayWire.BodyStateMessage, bytes, droppable: true);
                bodyDigests[number] = digest; bodyPushed[number] = (digest, w.Tick);
                if (asked) bodyServed++; else bodyPushes++;
                budget--;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (bodyFailed++ < 20) Log(new { kind = "body-state-failed", tick = w.Tick, person = number, error = e.GetBaseException().Message });
            }
        }
        if (commit is not null)
            foreach (ulong number in commit.Distinct())
                if (ledger.TryFind(number, out int slot)) Push(number, slot, subscribers, asked: false);
        while (budget > 0 && bodyAsks.TryDequeue(out var ask))
            foreach (ulong number in ask.Numbers)
                if (budget > 0 && ledger.TryFind(number, out int slot)) Push(number, slot, [ask.Subscriber], asked: true);
        foreach (var (number, slot) in streamedPeople)
        {
            if (budget <= 0) break;
            if (!bodyDigests.TryGetValue(number, out uint digest)) continue;
            if (bodyPushed.TryGetValue(number, out var pushed) && (pushed.Digest == digest || w.Tick - pushed.Tick < BodyPushGap)) continue;
            // A person first streamed in this execution is not pushed: a replica that holds an equal copy (its checkpoint's, a description) asks for nothing.
            if (!bodyPushed.ContainsKey(number)) { bodyPushed[number] = (digest, w.Tick - BodyPushGap); continue; }
            Push(number, slot, subscribers, asked: false);
        }
        while (groundAsks.TryDequeue(out var asker))
        {
            if (groundServedAt.TryGetValue(asker, out long at) && w.Tick - at < GroundGap) continue;
            groundServedAt[asker] = w.Tick;
            var items = CoopBodies.Ground(w, inside);
            asker.Send(PlayWire.GroundMessage, new GroundList(execution, w.Tick, GroundList.DigestOf(items), [.. items]).Encode(), droppable: true);
            groundServed++;
        }
        coopMs += watch.Elapsed.TotalMilliseconds;
    }

    object CoopReport() => new
    {
        admitted = actionsAdmitted, completed = actionsCompleted, abandoned = actionsAbandoned, conservationFailures, hits = hitsSeen,
        bodyPushes, bodyAsked, bodyServed, bodyFailed, groundServed, groundItems = groundCount, fighterFrames, fighterEntries, coopMs = Math.Round(coopMs, 1),
        streamMs = Math.Round(coopStreamMs, 1), streamMaxTickMs = Math.Round(coopStreamMaxTickMs, 3),
        heldItem = live.World.Player.Held is not null,
    };
}

// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later.
// The host's record of who is in its live world, read once per tick after the engine's own tick (docs/c11-npc-lifecycle.md). It observes; it
// changes nothing. Each change of a person's presence is classified:
//   created   first appearance of a number at or past the allocator watermark of the checkpoint this execution loaded (the engine issued it since);
//   returned  appearance of a person the host already held (the checkpoint's characters, stored squads, saved platoons, kept wild squads) or had
//             seen before in this execution: the same number back;
//   stored    the body left the world and the person is now held by the engine for its squad's return (alive or as a corpse);
//   died      the person is dead and the body is still in the world;
//   removed   the body left the world and nothing holds the person: permanent (a corpse decayed or unloaded, eaten, burst, incinerated).
// Anomalies (a creation below the watermark, a return of a person never held, a removed person back, a dead person alive again, two bodies for one
// person) are counted and logged; the lifecycle checks require them to be zero.
using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

sealed class LifecycleLedger
{
    /// <summary>How long an event stays in the frames (5 s at 30 Hz): every frame repeats it, so a lost frame loses none.</summary>
    public const int RecentTicks = 150;

    public sealed record Change(LifeEvent Event, string Name, Vector3 At, bool Dead, int Squad, string Detail);

    readonly Dictionary<ulong, (int Slot, bool Dead, Vector3 At, string Name, int Squad)> inWorld = [];
    readonly HashSet<ulong> known = [], removed = [];
    readonly List<Change> recent = [];
    ulong watermark;
    long seq;

    public ulong Watermark => watermark;
    public long Created, Returned, Stored, Died, Removed, Anomalies;
    public int InWorld => inWorld.Count;
    public IReadOnlyList<Change> Recent => recent;

    /// <summary>The persons in the world now, by number: their slot and life state as of the last observation.</summary>
    public bool TryFind(ulong number, out int slot)
    {
        if (inWorld.TryGetValue(number, out var p)) { slot = p.Slot; return true; }
        slot = -1; return false;
    }

    /// <summary>
    /// A new execution's world: the checkpoint's persons (in any state) are known, the persons in the world now are the baseline (no event), and the
    /// allocator watermark is the world's own after the load.
    /// </summary>
    public void Start(World world, Guid worldId, IEnumerable<ulong> checkpointPersons)
    {
        inWorld.Clear(); known.Clear(); removed.Clear(); recent.Clear(); seq = 0;
        Created = Returned = Stored = Died = Removed = Anomalies = 0;
        watermark = world.QualificationNext;
        known.UnionWith(checkpointPersons);
        foreach (var (number, entry) in Read(world, worldId)) { inWorld[number] = entry; known.Add(number); }
    }

    static Dictionary<ulong, (int Slot, bool Dead, Vector3 At, string Name, int Squad)> Read(World world, Guid worldId)
    {
        var table = world.Characters; var now = new Dictionary<ulong, (int, bool, Vector3, string, int)>();
        for (int s = 0; s < table.HighWater; s++)
            if (table.Previous[s].Alive && table.Cold(s) is { QualificationPerson: { } p } cold && p.World == worldId)
                now.TryAdd(p.Number, (s, ReplicaBodies.IsDead(cold), table.Previous[s].Position, cold.Name, cold.SquadId));
        return now;
    }

    /// <summary>
    /// After a tick: what changed since the last observation, classified. <paramref name="held"/> names the persons the engine holds out of the world
    /// (asked only when something left it).
    /// </summary>
    public List<Change> Observe(World world, Guid worldId, Func<HashSet<ulong>> held, Action<object> log)
    {
        var changes = new List<Change>();
        var now = Read(world, worldId);
        long tick = world.Tick;
        Change Add(ulong number, byte kind, (int Slot, bool Dead, Vector3 At, string Name, int Squad) p, string detail)
        {
            var c = new Change(new LifeEvent(++seq, number, kind, tick), p.Name, p.At, p.Dead, p.Squad, detail);
            changes.Add(c); recent.Add(c);
            return c;
        }
        void Anomaly(string what, ulong number) { Anomalies++; log(new { kind = "npc-lifecycle-anomaly", tick, person = number, what }); }

        foreach (var (number, p) in now)
        {
            if (inWorld.TryGetValue(number, out var was))
            {
                if (p.Dead && !was.Dead) { Died++; Add(number, Lifecycle.Died, p, "dead; the body stays in the world"); }
                else if (!p.Dead && was.Dead) Anomaly("a dead person is alive again", number);
                continue;
            }
            if (removed.Contains(number)) Anomaly("a removed person is back in the world", number);
            bool issuedHere = number >= watermark, seen = known.Contains(number);
            if (issuedHere && !seen) { Created++; Add(number, Lifecycle.Created, p, $"new person number (allocator watermark at load {watermark})"); }
            else
            {
                if (!seen) Anomaly("a person below the watermark that the checkpoint does not hold appeared", number);
                Returned++; Add(number, Lifecycle.Returned, p, issuedHere ? "made in this execution, back" : "held by the checkpoint, back");
            }
            known.Add(number);
        }

        HashSet<ulong>? holding = null;
        foreach (var (number, was) in inWorld)
        {
            if (now.ContainsKey(number)) continue;
            holding ??= held();
            if (holding.Contains(number)) { Stored++; Add(number, Lifecycle.Stored, was, was.Dead ? "out of the world, held as a corpse for its squad's return" : "out of the world, held for its squad's return"); }
            else { Removed++; removed.Add(number); Add(number, Lifecycle.Removed, was, was.Dead ? "corpse removed" : "body removed while alive"); }
        }

        inWorld.Clear();
        foreach (var (number, p) in now) inWorld[number] = p;
        recent.RemoveAll(c => c.Event.Tick < tick - RecentTicks);
        int duplicates = CountDuplicates(world, worldId);
        if (duplicates > 0) Anomaly($"{duplicates} person(s) with more than one body", 0);
        return changes;
    }

    static int CountDuplicates(World world, Guid worldId)
    {
        var table = world.Characters; var seen = new HashSet<ulong>(); int duplicates = 0;
        for (int s = 0; s < table.HighWater; s++)
            if (table.Previous[s].Alive && table.Cold(s)?.QualificationPerson is { } p && p.World == worldId && !seen.Add(p.Number)) duplicates++;
        return duplicates;
    }

    /// <summary>The persons a save holds, in any state (characters of every platoon file, the dead included).</summary>
    public static IEnumerable<ulong> PersonsOf(Meitou.Data.Save.SaveGame save) =>
        save.Characters.Select(c => QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person))?.Number ?? 0).Where(n => n > 0);
}

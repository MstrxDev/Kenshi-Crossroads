// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later. Compiled into the headless host, the headless replica and the Meitou client.
// What a replica does with the persons of one applied frame (docs/c11-npc-lifecycle.md). Engine-free: it sees the frame and the replica's own
// keyed bodies, and returns a plan; the caller carries it out through the engine (ReplicaBodies.cs).
//
// Presence is the frame's state, never an event:
//   - a person the frame lists and the replica holds no body for gets a body, built from the host's description of it (asked for, and asked
//     again while it is still missing: a lost request or answer only delays it);
//   - a person the frame lists as dead whose body is alive is killed through the engine's own death function; nothing is ever brought back;
//   - a body whose person the frame does not list is removed only if the body stands well inside the frame's interest (by Margin): there the
//     host would list it if its world held it. Elsewhere the body is left as it is: leaving the interest is not a lifecycle event;
//   - a seat's character is never removed by this rule; that would be a conflict, reported.
// Frames reach this class only after the lineage check (ReplicaLineage): dropped, repeated, delayed and out-of-order frames are refused or merely
// late there. Events in the frame only name the cause of a change (created, returned, stored, died, removed); they never decide one.
using System.Numerics;

namespace Crossroads.Play;

/// <summary>A keyed body as the replica's world holds it.</summary>
public readonly record struct ReplicaBody(ulong Number, int Slot, int Generation, Vector3 At, bool Dead, bool Player);

/// <summary>One frame's lifecycle work for a replica.</summary>
public sealed class LifecyclePlan
{
    public List<(ReplicaBody Body, FramePerson Person)> Kill { get; } = [];
    public List<(ReplicaBody Body, string Cause)> Remove { get; } = [];
    public List<(PersonDescription Description, FramePerson Person, string Cause)> Make { get; } = [];
    public List<ulong[]> Ask { get; } = [];
    public List<string> Conflicts { get; } = [];
    /// <summary>Bodies whose person the frame does not list, outside the interest or too near its edge to tell: left as they are.</summary>
    public int Outside { get; set; }
    /// <summary>Listed persons with no body yet: asked for, or waiting for the description already asked for.</summary>
    public int Waiting { get; set; }
    public bool Empty => Kill.Count == 0 && Remove.Count == 0 && Make.Count == 0 && Ask.Count == 0 && Conflicts.Count == 0;
}

public sealed class LifecycleReconciler
{
    /// <summary>A body absent from the frame is removed only this far inside the interest (world units; 2000 is about 40 s of running).</summary>
    public const float Margin = 2000;
    /// <summary>A person still missing this long after it was asked for is asked for again.</summary>
    public const double AskAgainSeconds = 2;
    /// <summary>A description for a person the frames have stopped listing is dropped after this long.</summary>
    public const double KeepSeconds = 10;
    /// <summary>Bodies made per frame at most; the rest wait for the next frame (they stay listed and described).</summary>
    public const int MakesPerFrame = 12;

    Guid execution;
    readonly Dictionary<ulong, (PersonDescription Description, double At)> described = [];
    readonly Dictionary<ulong, double> asked = [];
    readonly Dictionary<ulong, (long Seq, byte Kind, long Tick)> lastEvent = [];

    public Guid Execution => execution;
    public long DescriptionsOffered { get; private set; }
    public long DescriptionsRefused { get; private set; }
    public long EventsSeen { get; private set; }

    /// <summary>Forgets everything: a new world instance (join, or a resync to another execution).</summary>
    public void Reset(Guid newExecution)
    {
        execution = newExecution; described.Clear(); asked.Clear(); lastEvent.Clear();
    }

    /// <summary>A description from the host. Kept only if it belongs to the execution this replica follows; the newest for a person wins.</summary>
    public bool Offer(PersonDescription d, double now)
    {
        if (d.Execution != execution || d.Life > Lifecycle.Dead) { DescriptionsRefused++; return false; }
        if (described.TryGetValue(d.Number, out var had) && had.Description.Tick > d.Tick) { DescriptionsRefused++; return false; }
        described[d.Number] = (d, now); DescriptionsOffered++;
        return true;
    }

    /// <summary>The cause the host gave for the person's last change, if a frame carried it.</summary>
    public string? CauseOf(ulong number) => lastEvent.TryGetValue(number, out var e) ? Lifecycle.Name(e.Kind) : null;
    public byte? LastKind(ulong number) => lastEvent.TryGetValue(number, out var e) ? e.Kind : null;

    /// <summary>
    /// The plan for one applied frame of <see cref="Execution"/>. <paramref name="bodies"/> are the replica's keyed bodies now (every slot holding a
    /// person key of this world).
    /// </summary>
    public LifecyclePlan Decide(PlayFrame frame, IReadOnlyList<ReplicaBody> bodies, double now)
    {
        var plan = new LifecyclePlan();
        if (frame.Execution != execution) { plan.Conflicts.Add("frame of another execution reached the reconciler"); return plan; }
        // Every frame repeats the recent events: each is taken once (by its sequence number), and only a newer one replaces a person's cause.
        foreach (var e in frame.Events)
        {
            if (lastEvent.TryGetValue(e.Number, out var had) && had.Seq >= e.Seq) continue;
            lastEvent[e.Number] = (e.Seq, e.Kind, e.Tick); EventsSeen++;
        }

        // One body per person: a second one is a fault of this replica, reported and removed (presentation only).
        var byNumber = new Dictionary<ulong, ReplicaBody>();
        foreach (var b in bodies.OrderBy(b => b.Slot))
        {
            if (byNumber.TryAdd(b.Number, b)) continue;
            plan.Conflicts.Add($"person {b.Number} has a second body (slot {b.Slot})");
            plan.Remove.Add((b, "duplicate"));
        }

        var listed = new HashSet<ulong>();
        var missing = new List<ulong>();
        foreach (var p in frame.People)
        {
            if (!listed.Add(p.Number)) { plan.Conflicts.Add($"person {p.Number} is listed twice in frame {frame.Tick}"); continue; }
            if (byNumber.TryGetValue(p.Number, out var body))
            {
                asked.Remove(p.Number); described.Remove(p.Number);
                if (p.Life == Lifecycle.Dead && !body.Dead) plan.Kill.Add((body, p));
                else if (p.Life == Lifecycle.Alive && body.Dead) plan.Conflicts.Add($"person {p.Number} is alive on the host and dead here");
                continue;
            }
            if (described.TryGetValue(p.Number, out var d) && plan.Make.Count < MakesPerFrame)
            {
                plan.Make.Add((d.Description, p, CauseOf(p.Number) is "created" or "returned" ? CauseOf(p.Number)! : "seen"));
                continue;
            }
            plan.Waiting++;
            if (!described.ContainsKey(p.Number) && (!asked.TryGetValue(p.Number, out double at) || now - at >= AskAgainSeconds)) missing.Add(p.Number);
        }
        foreach (var chunk in missing.Chunk(PlayWire.MaxDescribe))
        {
            plan.Ask.Add(chunk);
            foreach (ulong n in chunk) asked[n] = now;
        }

        foreach (var (number, body) in byNumber)
        {
            if (listed.Contains(number)) continue;
            if (!frame.Inside(body.At, Margin)) { plan.Outside++; continue; }
            if (body.Player) { plan.Conflicts.Add($"seat character {number} is inside the interest and absent from the host's frame"); continue; }
            plan.Remove.Add((body, CauseOf(number) is "stored" or "removed" ? CauseOf(number)! : "absent"));
        }

        // Descriptions of persons no longer listed are kept a while (the person may be back), then dropped; so are stale asks.
        foreach (var n in described.Where(x => !listed.Contains(x.Key) && now - x.Value.At > KeepSeconds).Select(x => x.Key).ToArray()) described.Remove(n);
        foreach (var n in asked.Where(x => !listed.Contains(x.Key)).Select(x => x.Key).ToArray()) asked.Remove(n);
        return plan;
    }

    /// <summary>The description was used to make a body (or refused by the engine): it is not used again.</summary>
    public void Used(ulong number) { described.Remove(number); asked.Remove(number); }
}

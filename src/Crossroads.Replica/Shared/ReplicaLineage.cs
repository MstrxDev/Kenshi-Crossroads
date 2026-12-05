// Kenshi: Crossroads FG2 slice. GPL-3.0-or-later.
// Which host state a replica may apply. Pure logic, shared by the Meitou client module and the headless checks.
// A replica follows exactly one host execution of one world. Frames are applied in host tick order and never backwards;
// a resync notice stops everything until its checkpoint has been verified against the durable facts this replica already holds.
namespace Crossroads.Play;

public enum FrameVerdict : byte { Apply, StaleTick, PastExecution, UnknownExecution, WrongWorld, RevisionRegressed, Resyncing, Halted }

public enum ReplicaPhase : byte { Live, Resyncing, Halted }

/// <summary>A durable fact as the control channel states it: operation, accepted revision, payload hash.</summary>
public readonly record struct DurableFact(Guid Operation, long Revision, string PayloadHash);

public sealed class ReplicaLineage(Guid world, Guid execution, long revision, IEnumerable<DurableFact> receipts)
{
    /// <summary>Unknown-execution frames in a row, with nothing applicable between them, before the replica gives up (3 s at 30 Hz).</summary>
    public const int UnknownExecutionLimit = 90;

    readonly HashSet<Guid> past = [];
    readonly List<DurableFact> durable = [.. receipts];
    readonly long[] refused = new long[8];
    (Guid Execution, long Revision)? pending;
    int unknownRun;

    public Guid World { get; } = world;
    public Guid Execution { get; private set; } = execution;
    /// <summary>The durable revision the applied live state descends from. Never decreases within an execution.</summary>
    public long Revision { get; private set; } = revision;
    /// <summary>The last host tick applied in this execution; -1 before the first.</summary>
    public long Tick { get; private set; } = -1;
    /// <summary>The highest revision this replica holds a receipt chain for. A checkpoint behind it is an incompatible lineage.</summary>
    public long DurableRevision { get; private set; } = revision;
    public ReplicaPhase Phase { get; private set; }
    public string? HaltReason { get; private set; }
    public long Applied { get; private set; }
    public long Refused(FrameVerdict verdict) => refused[(int)verdict];
    public IReadOnlyList<DurableFact> Durable => durable;

    /// <summary>Decides one frame. Only <see cref="FrameVerdict.Apply"/> may change the replica's world.</summary>
    public FrameVerdict Admit(Guid frameWorld, Guid frameExecution, long frameRevision, long frameTick)
    {
        var verdict = Decide(frameWorld, frameExecution, frameRevision, frameTick);
        if (verdict == FrameVerdict.Apply) { Tick = frameTick; Revision = frameRevision; Applied++; unknownRun = 0; }
        else
        {
            refused[(int)verdict]++;
            // A host that streams only an execution this replica was never told about has left this replica's lineage.
            if (verdict == FrameVerdict.UnknownExecution && ++unknownRun >= UnknownExecutionLimit)
                Halt("the host streams an execution this replica was never given a checkpoint for");
        }
        return verdict;
    }

    FrameVerdict Decide(Guid frameWorld, Guid frameExecution, long frameRevision, long frameTick)
    {
        if (Phase == ReplicaPhase.Halted) return FrameVerdict.Halted;
        if (frameWorld != World) return FrameVerdict.WrongWorld;
        if (Phase == ReplicaPhase.Resyncing) return FrameVerdict.Resyncing;
        if (frameExecution != Execution) return past.Contains(frameExecution) ? FrameVerdict.PastExecution : FrameVerdict.UnknownExecution;
        if (frameRevision < Revision) return FrameVerdict.RevisionRegressed;
        if (frameTick <= Tick) return FrameVerdict.StaleTick;
        return FrameVerdict.Apply;
    }

    /// <summary>A durable acknowledgment (Accepted, RecoveredAccepted, Duplicate, or a stated chain). Null, or why it contradicts what is held.</summary>
    public string? Acknowledge(long stateRevision, IReadOnlyList<DurableFact> chain)
    {
        if (Phase == ReplicaPhase.Halted) return HaltReason;
        if (stateRevision < DurableRevision) return Fail($"the host states durable revision {stateRevision}, behind the acknowledged revision {DurableRevision}");
        if (!Consistent(chain, stateRevision)) return Fail("the host's receipt chain does not match its stated revision");
        if (!Extends(chain)) return Fail("the host's receipt chain does not extend the receipts this replica holds");
        durable.Clear(); durable.AddRange(chain); DurableRevision = stateRevision;
        return null;
    }

    /// <summary>Accepted revisions start at 1, rise by 0 or 1 from one receipt to the next, and end at <paramref name="revision"/>.</summary>
    public static bool Consistent(IReadOnlyList<DurableFact> chain, long revision)
    {
        long last = 0;
        foreach (var fact in chain) { if (fact.Revision != last && fact.Revision != last + 1) return false; last = fact.Revision; }
        return last == revision;
    }

    bool Extends(IReadOnlyList<DurableFact> chain)
    {
        if (chain.Count < durable.Count) return false;
        for (int i = 0; i < durable.Count; i++) if (chain[i] != durable[i]) return false;
        return true;
    }

    /// <summary>The host replaced its live world. Nothing is applied until <see cref="Resume"/>.</summary>
    public void BeginResync()
    {
        if (Phase == ReplicaPhase.Halted) return;
        past.Add(Execution);
        Phase = ReplicaPhase.Resyncing; pending = null; unknownRun = 0;
    }

    /// <summary>
    /// Checks a decoded checkpoint against this replica's durable facts. Null when it may be loaded; otherwise the reason, and the replica is halted.
    /// A rollback returns to the last committed revision, so the checkpoint may not be behind anything already acknowledged as durable.
    /// </summary>
    public string? AcceptCheckpoint(Guid checkpointWorld, Guid newExecution, long checkpointRevision, IReadOnlyList<DurableFact> chain)
    {
        if (Phase == ReplicaPhase.Halted) return HaltReason;
        if (Phase != ReplicaPhase.Resyncing) return Fail("a checkpoint arrived outside a resync");
        if (checkpointWorld != World) return Fail("the checkpoint belongs to another world");
        if (past.Contains(newExecution)) return Fail("the checkpoint names an execution this replica already left");
        if (checkpointRevision < DurableRevision)
            return Fail($"incompatible lineage: the checkpoint is at revision {checkpointRevision}, behind the acknowledged durable revision {DurableRevision}");
        // FG3: a revision may hold several receipts (a joint commit). The chain must rise without a gap and end at the checkpoint's revision.
        if (!Consistent(chain, checkpointRevision)) return Fail("the checkpoint's receipt chain does not match its revision");
        if (!Extends(chain)) return Fail("incompatible lineage: the checkpoint's receipt chain does not extend the receipts this replica holds");
        pending = (newExecution, checkpointRevision);
        durable.Clear(); durable.AddRange(chain); DurableRevision = checkpointRevision;
        return null;
    }

    /// <summary>
    /// C11 A4: a replica that reconnects to the host (after a lost connection, a host restart, or a later join of the same world in the same game)
    /// gets the committed checkpoint again, under a new session. Whether that checkpoint may be loaded, against the durable facts this replica already
    /// holds: the same world, not an execution it left, not behind its acknowledged revision, and a receipt chain that extends its own. The same
    /// execution is allowed (a reconnect while the host kept running). Null when it may be loaded; otherwise why not (this lineage is not changed).
    /// </summary>
    public string? CheckRejoin(Guid checkpointWorld, Guid newExecution, long checkpointRevision, IReadOnlyList<DurableFact> chain)
    {
        if (checkpointWorld != World) return "the checkpoint belongs to another world";
        if (past.Contains(newExecution)) return "the host names an execution this game already left";
        if (checkpointRevision < DurableRevision)
            return $"incompatible lineage: the host's committed revision {checkpointRevision} is behind revision {DurableRevision}, which this game already holds as durable";
        if (!Consistent(chain, checkpointRevision)) return "the checkpoint's receipt chain does not match its revision";
        if (!Extends(chain)) return "incompatible lineage: the host's receipt chain does not extend the receipts this game already holds";
        return null;
    }

    /// <summary>
    /// C11 A4: the lineage of a rejoin that passed <see cref="CheckRejoin"/>: it starts resyncing towards the new checkpoint (nothing is applied until
    /// <see cref="Resume"/>), keeps every execution this replica left (and the one it was following, if the host's is another), and holds the
    /// checkpoint's receipts as its durable facts.
    /// </summary>
    public ReplicaLineage Rejoined(Guid newExecution, long checkpointRevision, IReadOnlyList<DurableFact> chain)
    {
        var next = new ReplicaLineage(World, Execution, checkpointRevision, chain);
        next.past.UnionWith(past);
        if (newExecution != Execution) next.past.Add(Execution);
        next.Phase = ReplicaPhase.Resyncing; next.pending = (newExecution, checkpointRevision);
        return next;
    }

    /// <summary>C11 A4: the lineage of a first join made from inside the game: resyncing towards its checkpoint until the loaded world is verified.</summary>
    public static ReplicaLineage Joining(Guid world, Guid execution, long revision, IReadOnlyList<DurableFact> chain)
    {
        var next = new ReplicaLineage(world, execution, revision, chain) { Phase = ReplicaPhase.Resyncing };
        next.pending = (execution, revision);
        return next;
    }

    /// <summary>The verified checkpoint is loaded and checked: frames of its execution may be applied from now on.</summary>
    public void Resume()
    {
        if (Phase != ReplicaPhase.Resyncing || pending is not { } next) { Halt("resume without a verified checkpoint"); return; }
        Execution = next.Execution; Revision = next.Revision; Tick = -1; pending = null; Phase = ReplicaPhase.Live;
    }

    public void Halt(string reason)
    {
        if (Phase == ReplicaPhase.Halted) return;
        Phase = ReplicaPhase.Halted; HaltReason = reason; pending = null;
    }

    string Fail(string reason) { Halt(reason); return reason; }
}

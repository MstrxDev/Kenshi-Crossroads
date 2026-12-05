// Kenshi: Crossroads FG1 slice. GPL-3.0-or-later.
// Composition of the unchanged container (QualificationContainer) and witness (QualificationLineage), adapted from
// src/Crossroads.Meitou/Qualified/DurableSession.cs and LineageSession.cs. Publication order, recovery and refusal rules are theirs:
// verify candidate -> witness Prepare (pending holds the candidate bytes) -> world Publish -> witness Advance -> witness Check.
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

/// <summary>FG3: a commit decides a whole group. Receipts holds every receipt of the accepted revision, in host order.</summary>
sealed record DurableOutcome(string Status, QualificationReceipt[]? Receipts = null, string? Detail = null);
sealed record CommitTiming(double PrepareMs, double PublishMs, double AdvanceMs, double CheckMs);

sealed class DurableWorld : IDisposable
{
    readonly QualificationLineage witness;
    readonly QualificationContainer store;
    readonly Guid world;
    QualificationLineageTicket ticket;
    public bool Fenced { get; private set; }
    public QualificationRecovered Current { get; private set; }
    public CommitTiming? LastTiming { get; private set; }
    public string Root => store.Root;
    public string WitnessFile => witness.WitnessFile;

    public DurableWorld(string root, string trusted, Guid world, Guid identity, Action<string>? fault = null)
    {
        this.world = world;
        witness = QualificationLineage.Open(root, trusted, world, identity);
        try
        {
            store = QualificationContainer.Open(root, world);
            try
            {
                // A retained pending candidate is republished from its bytes. No operation is executed again.
                witness.Reconcile(store, fault);
                ticket = witness.Ticket;
                Current = store.Read(world);
                if (witness.Check(ticket).Digest != Current.Digest) throw new QualificationRecoveryRequired("Opened state differs from witnessed head");
            }
            catch { store.Dispose(); throw; }
        }
        catch { witness.Dispose(); throw; }
    }

    /// <summary>A second, independent decode of the committed file: the live world is loaded from it, never from <see cref="Current"/>.</summary>
    public QualificationRecovered ReadFresh() => store.Read(world);

    /// <summary>Witness check. Any failure fences this host: nothing further is admitted, served or streamed.</summary>
    public void Check()
    {
        if (Fenced) throw new QualificationRecoveryRequired("Session already fenced");
        try
        {
            if (witness.Check(ticket).Digest != Current.Digest)
                throw new QualificationRecoveryRequired("Execution differs from witnessed current state");
        }
        catch (IOException e)
        {
            Fenced = true;
            if (e is QualificationRecoveryRequired) throw;
            throw new QualificationRecoveryRequired("Could not verify current lineage: " + e.Message);
        }
    }

    /// <summary>
    /// Steps 8-11. "Accepted" or "RecoveredAccepted" is returned only after the witness head equals the published candidate and was checked.
    /// "NotCommitted" means the old revision is still the verified, witnessed current state.
    /// </summary>
    public DurableOutcome Commit(QualificationCheckpoint proposed, QualificationReceipt[] receipts, Action<string>? fault)
    {
        if (Fenced) return new("LineageRefused", Detail: "Session fenced after unproven lineage");
        try { witness.Check(ticket); }
        catch (IOException e) { Fenced = true; return new("LineageRefused", Detail: e.Message); }
        // Every receipt of the proposed revision, as the committed file holds them. All of them or none: a group is never split.
        QualificationReceipt[]? Group(QualificationRecovered state) =>
            receipts.All(r => state.Checkpoint.Receipts.Contains(r)) ? [.. state.Checkpoint.Receipts.Where(r => r.AcceptedRevision == proposed.Revision)] : null;
        DurableOutcome result;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        double prepareMs = 0, publishMs = 0, advanceMs = 0;
        try
        {
            witness.Prepare(proposed, Current, ticket, fault);
            fault?.Invoke("after-prepare");
            prepareMs = watch.Elapsed.TotalMilliseconds; watch.Restart();
            store.Publish(proposed, Current, p => fault?.Invoke("world-" + p));
            publishMs = watch.Elapsed.TotalMilliseconds; watch.Restart();
            witness.Advance(fault);
            fault?.Invoke("after-witness-advance");
            advanceMs = watch.Elapsed.TotalMilliseconds; watch.Restart();
            Current = store.Read(world);
            result = new("Accepted", receipts);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A failed or uncertain replace is resolved only from verified CURRENT, never from a provisional result or staging bytes.
            try
            {
                var recovered = store.Read(world);
                string wanted = QualificationContainer.Decode(QualificationContainer.Encode(proposed), world).Digest;
                if (recovered.Digest == wanted)
                {
                    Current = recovered;
                    result = new("RecoveredAccepted", Group(recovered) ?? throw new QualificationRecoveryRequired("Recovered candidate lacks a receipt of its group"), e.Message);
                }
                else if (recovered.Digest == Current.Digest) result = new("NotCommitted", Detail: e.Message);
                else { Fenced = true; return new("RecoveryRequired", Detail: "Commit evidence is neither verified old nor verified candidate"); }
            }
            catch (Exception failure) when (failure is not OutOfMemoryException) { Fenced = true; return new("RecoveryRequired", Detail: failure.Message); }
        }
        try
        {
            // Local success cannot escape until the independent witness also proves this lineage.
            if (witness.State.Pending is null)
            {
                var verified = witness.Check(witness.Ticket);
                if (verified.Digest != Current.Digest) throw new QualificationRecoveryRequired("Execution differs from witnessed current state");
                ticket = witness.Ticket;
                LastTiming = new(prepareMs, publishMs, advanceMs, watch.Elapsed.TotalMilliseconds);
                return result;
            }
            string before = Current.Digest;
            witness.Reconcile(store);
            ticket = witness.Ticket;
            Current = store.Read(world);
            if (Current.Digest != before && Group(Current) is { } reconciled)
                return new("RecoveredAccepted", reconciled, "Reconciled retained verified candidate without executing its operation again");
            return result;
        }
        catch (IOException e) { Fenced = true; return new("RecoveryRequired", Detail: e.Message); }
    }

    public void Dispose() { store.Dispose(); witness.Dispose(); }
}

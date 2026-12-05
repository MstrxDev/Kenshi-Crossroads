// Qualification 4 only: an independently retained local witness, never a distributed authority service.
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Meitou.Data.Save;

namespace Meitou.Simulation.Saving;

public sealed record QualificationLineageEntry(long Revision, string Digest, string ParentDigest);
public sealed record QualificationLineagePending(long Revision, string Digest, string ParentDigest, byte[] Candidate);
public sealed record QualificationForkOrigin(Guid World, Guid Witness, long Revision, string Digest);
public sealed record QualificationWitness(int Version, Guid World, Guid Identity, QualificationLineageEntry[] Committed,
    QualificationLineagePending? Pending, QualificationForkOrigin? ForkOrigin);
public sealed record QualificationLineageTicket(Guid World, Guid Witness, long Revision, string Digest);

public sealed class QualificationLineage : IDisposable
{
    public string WorldRoot { get; }
    public string WitnessRoot { get; }
    public string WitnessFile => Path.Combine(WitnessRoot, "witness.q4");
    readonly Guid world, identity;
    readonly FileStream lease;
    bool disposed;
    public QualificationWitness State => Read();
    public QualificationLineageTicket Ticket
    {
        get { var s = Read(); var h = s.Committed[^1]; return new(world, identity, h.Revision, h.Digest); }
    }
    static void Need([DoesNotReturnIf(false)] bool condition, string why)
    { if (!condition) throw new QualificationRecoveryRequired("Lineage: " + why); }
    static bool Within(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || a.StartsWith(b.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    QualificationLineage(string root, string witness, Guid world, Guid identity)
    {
        WorldRoot = Path.GetFullPath(root); WitnessRoot = Path.GetFullPath(witness);
        Need(OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(WitnessRoot)!).DriveFormat == "NTFS", "witness qualified only on local Windows NTFS");
        Need(!Within(WorldRoot, WitnessRoot) && !Within(WitnessRoot, WorldRoot), "witness must be outside the selected world rollback tree");
        Need(world != Guid.Empty && identity != Guid.Empty, "world and configured witness identity required");
        this.world = world; this.identity = identity;
        Need(Directory.Exists(WitnessRoot), "independent witness missing; no automatic initialization");
        lease = new FileStream(Path.Combine(WitnessRoot, "authority.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public static byte[] Encode(QualificationWitness state)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(state);
        return JsonSerializer.SerializeToUtf8Bytes(new QualificationEnvelope(1, body, QualificationContainer.Hash(body)));
    }
    public static QualificationWitness Decode(byte[] bytes, Guid world, Guid identity)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<QualificationEnvelope>(bytes)!;
            Need(envelope is { Version: 1, Body: not null } && envelope.Sha256 == QualificationContainer.Hash(envelope.Body), "witness checksum/version mismatch");
            var state = JsonSerializer.Deserialize<QualificationWitness>(envelope.Body)!;
            Need(state is { Version: 1, Committed: { Length: > 0 } } && state.World == world && state.Identity == identity, "wrong world/witness identity or version");
            for (int i = 0; i < state.Committed.Length; i++)
            {
                var e = state.Committed[i];
                Need(e.Revision == i && ValidDigest(e.Digest) && e.ParentDigest == (i == 0 ? "" : state.Committed[i - 1].Digest), "broken witnessed ancestry/revision");
            }
            if (state.Pending is { } p)
            {
                var head = state.Committed[^1];
                Need(p.Revision == head.Revision + 1 && p.ParentDigest == head.Digest, "pending commitment has another parent");
                var candidate = QualificationContainer.Decode(p.Candidate, world);
                Need(candidate.Digest == p.Digest && candidate.Checkpoint.Revision == p.Revision, "retained candidate differs from prepared commitment");
            }
            if (state.ForkOrigin is { } origin)
                Need(origin.World != world && origin.World != Guid.Empty && origin.Witness != Guid.Empty && origin.Revision >= 0 && ValidDigest(origin.Digest), "invalid explicit fork origin");
            return state;
        }
        catch (QualificationRecoveryRequired) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new QualificationRecoveryRequired("Lineage: unreadable witness: " + e.Message); }
    }
    static bool ValidDigest(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    QualificationWitness Read()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try { return Decode(File.ReadAllBytes(WitnessFile), world, identity); }
        catch (QualificationRecoveryRequired) { throw; }
        catch (IOException e) { throw new QualificationRecoveryRequired("Lineage: independent witness unavailable: " + e.Message); }
    }
    void Write(QualificationWitness next, string phase, Action<string>? fault)
    {
        byte[] bytes = Encode(next); Decode(bytes, world, identity);
        string stage = Path.Combine(WitnessRoot, "stage-" + Guid.NewGuid().ToString("N") + ".q4");
        using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            int n = bytes.Length / 2; file.Write(bytes.AsSpan(0, n)); fault?.Invoke(phase + "-mid-write");
            file.Write(bytes.AsSpan(n)); file.Flush(true);
        }
        fault?.Invoke(phase + "-after-flush");
        Need(File.ReadAllBytes(stage).SequenceEqual(bytes), "witness stage readback mismatch");
        fault?.Invoke(phase + "-before-publish");
        if (File.Exists(WitnessFile)) File.Replace(stage, WitnessFile, null); else File.Move(stage, WitnessFile);
        fault?.Invoke(phase + "-after-publish");
        Need(File.ReadAllBytes(WitnessFile).SequenceEqual(bytes), "witness publication readback mismatch");
    }
    public static QualificationLineage Create(string root, string witness, Guid identity, World virgin, SaveGame genesis, int format = QualificationContainer.CurrentFormat)
    {
        Need(!Directory.Exists(witness) && !File.Exists(witness), "new witness path required");
        using (var container = QualificationContainer.Create(root, virgin, genesis, format)) { }
        return Initialize(root, witness, virgin.QualificationWorld!.Value, identity, null);
    }
    static QualificationLineage Initialize(string root, string witness, Guid world, Guid identity, QualificationForkOrigin? origin)
    {
        Need(!Directory.Exists(witness) && !File.Exists(witness), "refuse existing witness initialization");
        Directory.CreateDirectory(witness);
        var lineage = new QualificationLineage(root, witness, world, identity);
        try
        {
            var genesis = QualificationContainer.Decode(File.ReadAllBytes(Path.Combine(root, "committed.q3")), world);
            Need(genesis.Checkpoint.Revision == 0 && genesis.Checkpoint.Receipts.Length == 0, "genesis must have a new namespace's empty operation history");
            lineage.Write(new(1, world, identity, [new(0, genesis.Digest, "")], null, origin), "initialize", null);
            return lineage;
        }
        catch { lineage.Dispose(); throw; }
    }
    public static QualificationLineage Open(string root, string witness, Guid world, Guid identity)
    {
        var lineage = new QualificationLineage(root, witness, world, identity);
        try { lineage.Read(); return lineage; } catch { lineage.Dispose(); throw; }
    }
    public QualificationRecovered Check(QualificationLineageTicket ticket)
    {
        var state = Read(); var head = state.Committed[^1];
        Need(state.Pending is null, "prepared commitment requires verified recovery before operations");
        Need(ticket == new QualificationLineageTicket(world, identity, head.Revision, head.Digest), "stale writer ticket");
        var current = QualificationContainer.Decode(File.ReadAllBytes(Path.Combine(WorldRoot, "committed.q3")), world);
        Need(current.Digest == head.Digest && current.Checkpoint.Revision == head.Revision, "checkpoint is stale, conflicting, or unwitnessed");
        return current;
    }
    public void Prepare(QualificationCheckpoint next, QualificationRecovered previous, QualificationLineageTicket ticket, Action<string>? fault)
    {
        var current = Check(ticket); var state = Read(); var head = state.Committed[^1];
        // FG3: the same step the container allows (QualificationContainer.Extends): one new revision, one or more new receipts all accepted at it.
        Need(current.Digest == previous.Digest && next.Revision == head.Revision + 1 && next.World == world
            && QualificationContainer.Extends(previous.Checkpoint, next), "candidate replaces accepted history or has a stale base");
        byte[] bytes = QualificationContainer.Encode(next); var candidate = QualificationContainer.Decode(bytes, world);
        Write(state with { Pending = new(next.Revision, candidate.Digest, head.Digest, bytes) }, "prepare", fault);
    }
    public void Advance(Action<string>? fault, string phase = "advance")
    {
        var state = Read(); Need(state.Pending is not null, "no prepared commitment to advance");
        var p = state.Pending;
        var current = QualificationContainer.Decode(File.ReadAllBytes(Path.Combine(WorldRoot, "committed.q3")), world);
        Need(current.Digest == p.Digest && current.Checkpoint.Revision == p.Revision, "world has not published the exact prepared candidate");
        Write(state with { Committed = [..state.Committed, new(p.Revision, p.Digest, p.ParentDigest)], Pending = null }, phase, fault);
    }
    // Called under both the independent witness lease and Q3 container lease.
    public QualificationRecovered Reconcile(QualificationContainer container, Action<string>? fault = null)
    {
        Need(Path.GetFullPath(container.Root) == WorldRoot, "recovery container path differs");
        var state = Read(); var head = state.Committed[^1]; var current = container.Read(world);
        if (state.Pending is not { } pending) return Check(Ticket);
        Need((current.Digest == head.Digest && current.Checkpoint.Revision == head.Revision)
            || (current.Digest == pending.Digest && current.Checkpoint.Revision == pending.Revision), "pending recovery found a third/conflicting/older checkpoint");
        var retained = QualificationContainer.Decode(pending.Candidate, world);
        if (current.Digest == head.Digest)
            container.Publish(retained.Checkpoint, current, p => fault?.Invoke("recovery-world-" + p));
        fault?.Invoke("recovery-after-world");
        Advance(fault, "recovery-advance");
        fault?.Invoke("recovery-after-witness");
        return Check(Ticket);
    }
    public static QualificationLineage Fork(QualificationLineage source, string root, string witness, Guid newWorld, Guid newIdentity)
    {
        var original = source.Check(source.Ticket);
        Need(newWorld != source.world && newWorld != Guid.Empty && newIdentity != source.identity, "fork requires distinct explicit world and witness identities");
        Need(!Directory.Exists(root) && !File.Exists(root) && !Directory.Exists(witness) && !File.Exists(witness), "fork requires new paths");
        var save = original.Save.Clone();
        save.Camera.Record.Strings[QualificationIdentityFields.World] = newWorld.ToString("N");
        foreach (var c in save.Characters)
        {
            var old = QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person));
            Need(old is not null && old.Value.World == source.world, "fork cannot rekey unproven or foreign people");
            c.GameState!.Strings[QualificationIdentityFields.Person] = new QualificationPerson(newWorld, old.Value.Number).ToString();
        }
        var next = QualificationContainer.Prepare(save, newWorld, 0, 1, []);
        QualificationContainer.Decode(QualificationContainer.Encode(next), newWorld);
        Directory.CreateDirectory(root);
        using (var file = new FileStream(Path.Combine(root, "committed.q3"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { file.Write(QualificationContainer.Encode(next)); file.Flush(true); }
        return Initialize(root, witness, newWorld, newIdentity, new(source.world, source.identity, original.Checkpoint.Revision, original.Digest));
    }
    public void Dispose() { if (!disposed) { disposed = true; lease.Dispose(); } }
}

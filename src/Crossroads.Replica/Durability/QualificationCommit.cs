// Crossroads overlay: extend qualified receipt intents while retaining persistence checks.
// Adapted GPL-3.0-or-later Meitou qualification source; see THIRD-PARTY.md.
// Qualification 3 only. Single offline writer; complete engine save and receipts in one replaceable file.
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meitou.Data.Save;

namespace Meitou.Simulation.Saving;

public sealed record QualificationOperation(Guid World, Guid Id, string Actor, QualificationPerson Person, string Type,
    string Payload, long AuthorityGeneration)
{
    public const string RecoveryType = "NpcRecovery";
    public const string RecoveryAuthority = "crossroads-world";
    public const string RecoverySaveFlag = "crossroads npc recovery";
    public const int RecoverySteps = 5;

    public static QualificationOperation NpcRecovery(QualificationPerson person, long generation, int step)
    {
        var payload = step.ToString(CultureInfo.InvariantCulture);
        var key = Encoding.UTF8.GetBytes($"{person.World:N}/{RecoveryType}/{payload}");
        return new(person.World, new Guid(SHA256.HashData(key).AsSpan(0, 16)),
            RecoveryAuthority, person, RecoveryType, payload, generation);
    }

    // Execution, runtime generation, expiry and attempt do not identify a world operation.
    public static string VectorPayload(Vector3 v)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) throw new ArgumentException("Nonfinite payload");
        static string Bits(float n) => BitConverter.SingleToUInt32Bits(n == 0 ? 0 : n).ToString("x8", CultureInfo.InvariantCulture);
        return string.Join(':', Bits(v.X), Bits(v.Y), Bits(v.Z));
    }
    public static string ResourcePayload(string resource, string? recipient) => JsonSerializer.Serialize(new string?[] { resource, recipient });
    public static bool IsCanonicalResource(string payload, bool give, Guid world)
    {
        try
        {
            var parts=JsonSerializer.Deserialize<string?[]>(payload);
            return parts is {Length:2} && parts[0] is "crossroads-supply-1" or "crossroads-supply-2"
                && (give ? QualificationPerson.Parse(parts[1]) is { } p && p.World==world && p.Number>0 : parts[1] is null)
                && ResourcePayload(parts[0]!,parts[1])==payload;
        }
        catch(JsonException){return false;}
    }
    // C11 assignment 3 (docs/c11-coop-combat.md): real-world co-op operations. Attack keeps C4's payload (the target person); Treat and Loot name
    // their patient or body the same way; PickUpItem, GiveItem and Equip name a real item by its record and where it lies (a JSON array of strings,
    // canonical: the payload is exactly what ItemPayload writes for its own parts).
    public static readonly string[] CoopTypes = ["Treat", "Loot", "PickUpItem", "GiveItem", "Equip"];
    public static string ItemPayload(params string[] parts) => JsonSerializer.Serialize(parts);
    public static bool IsCanonicalItem(string payload, string type, Guid world)
    {
        int length = type switch { "PickUpItem" => 3, "GiveItem" => 6, "Equip" => 4, _ => -1 };
        try
        {
            var parts = JsonSerializer.Deserialize<string[]>(payload);
            if (parts is null || parts.Length != length || parts.Any(p => p is null) || ItemPayload(parts) != payload) return false;
            return type switch
            {
                "PickUpItem" => parts[0].Length > 0 && Count(parts[1]) && IsCanonicalVector(parts[2]),
                "GiveItem" => QualificationPerson.Parse(parts[0]) is { } p && p.World == world && p.Number > 0 && p.ToString() == parts[0] && parts[1].Length > 0 && parts[2].Length > 0
                    && Cell(parts[3]) && Cell(parts[4]) && Count(parts[5]),
                "Equip" => parts[0].Length > 0 && parts[1].Length > 0 && Cell(parts[2]) && Cell(parts[3]),
                _ => false,
            };
        }
        catch (JsonException) { return false; }
        static bool Cell(string s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v.ToString(CultureInfo.InvariantCulture) == s;
        static bool Count(string s) => Cell(s) && s != "0";
    }
    public string Identity => JsonSerializer.Serialize(new[] { "1", Actor, Person.ToString(), Type, Payload });
    public string PayloadHash => QualificationContainer.Hash(Encoding.UTF8.GetBytes(Identity));
    public bool SameIntent(QualificationOperation other) => World == other.World && Id == other.Id && Identity == other.Identity;
    public static bool IsCanonicalVector(string payload)
    {
        var parts = payload.Split(':');
        if (parts.Length != 3) return false;
        var values = new float[3];
        for (int i = 0; i < 3; i++)
        {
            if (parts[i].Length != 8 || !uint.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bits)) return false;
            values[i] = BitConverter.UInt32BitsToSingle(bits);
            if (!float.IsFinite(values[i])) return false;
        }
        return VectorPayload(new(values[0], values[1], values[2])) == payload;
    }
}

public sealed record QualificationResult(string Status, string Person, string CreatedPlatoon, int SquadCount);
public sealed record QualificationReceipt(int Version, QualificationOperation Operation, long AcceptedRevision,
    string PayloadHash, QualificationResult Result);
public sealed record QualificationCheckpoint(int Version, Guid World, long Revision, long AuthorityGeneration,
    SortedDictionary<string, byte[]> Files, QualificationReceipt[] Receipts);
public sealed record QualificationEnvelope(int Version, byte[] Body, string Sha256);
public sealed record QualificationRecovered(QualificationCheckpoint Checkpoint, SaveGame Save, string Digest);

public sealed class QualificationRecoveryRequired(string reason) : IOException(reason);

public sealed class QualificationContainer : IDisposable
{
    public const string RevisionKey = "qualification3 committed revision v1";
    public const string LedgerKey = "qualification3 receipt digest v1";
    public const string FormatKey = "qualification3 receipt format";
    public string Root { get; }
    public string Current => Path.Combine(Root, "committed.q3");
    readonly FileStream lease;
    bool disposed;
    QualificationContainer(string root)
    {
        if (!OperatingSystem.IsWindows() || new DriveInfo(Path.GetPathRoot(root)!).DriveFormat != "NTFS")
            throw new PlatformNotSupportedException("Qualified only on local Windows NTFS");
        Root = Path.GetFullPath(root);
        lease = new FileStream(Path.Combine(Root, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    static string Ledger(QualificationReceipt[] receipts) => Hash(JsonSerializer.SerializeToUtf8Bytes(receipts));
    static void Need([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string why) { if (!condition) throw new QualificationRecoveryRequired(why); }
    public static QualificationContainer Open(string root, Guid world)
    {
        Need(Directory.Exists(root), "Missing qualified store; never infer an empty receipt history");
        var store = new QualificationContainer(root);
        try { store.Read(world); return store; } catch { store.Dispose(); throw; }
    }
    // Explicit genesis only. A loaded legacy save is never eligible for automatic receipt bootstrap.
    // FG3: container version 2 lets one revision carry several receipts (a joint commit). Version 1 is still read and re-encodes to the
    // same bytes; no record type gained a field. Rules: docs/fg3-two-seats.md section 1.3.
    public const int CurrentFormat = 2;
    static string FormatText(int format) => format.ToString(CultureInfo.InvariantCulture);
    /// <summary>The accepted revision of the last receipt, or 0. In format 2 it must equal the checkpoint's revision.</summary>
    public static long LastAccepted(QualificationReceipt[] receipts) => receipts.Length == 0 ? 0 : receipts[^1].AcceptedRevision;
    /// <summary>
    /// The one publication step both the container and the witness allow: the next revision, the same authority generation, the older receipts
    /// unchanged, at least one new receipt and every new one accepted at the new revision (exactly one in format 1), the format never lower.
    /// </summary>
    public static bool Extends(QualificationCheckpoint previous, QualificationCheckpoint next)
    {
        int had = previous.Receipts.Length;
        return next.Revision == previous.Revision + 1 && next.AuthorityGeneration == previous.AuthorityGeneration && next.Version >= previous.Version
            && next.Receipts.Length > had && (next.Version > 1 || next.Receipts.Length == had + 1)
            && next.Receipts.Take(had).SequenceEqual(previous.Receipts) && next.Receipts.Skip(had).All(r => r.AcceptedRevision == next.Revision);
    }
    public static QualificationContainer Create(string root, World virgin, SaveGame genesis, int format = CurrentFormat)
    {
        Need(virgin.Saved is null && virgin.QualificationWorld is not null, "Genesis requires a new qualified world, not a restored legacy save");
        Need(!Directory.Exists(root) && !File.Exists(root), "Genesis refuses every existing store path");
        Directory.CreateDirectory(root);
        var store = new QualificationContainer(root);
        try
        {
            var initial = Prepare(genesis, virgin.QualificationWorld!.Value, 0, 1, [], format);
            store.Publish(initial, null, null);
            store.Read(initial.World);
            return store;
        }
        catch { store.Dispose(); throw; }
    }
    public static QualificationCheckpoint Prepare(SaveGame save, Guid world, long revision, long generation, QualificationReceipt[] receipts, int format = CurrentFormat)
    {
        Need(format is 1 or 2, "Unknown container format");
        var strings = save.Camera.Record.Strings;
        strings[FormatKey] = FormatText(format);
        strings[RevisionKey] = revision.ToString(CultureInfo.InvariantCulture);
        strings[LedgerKey] = Ledger(receipts);
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, file) in save.AllFiles()) files.Add(name, file.ToBytes());
        if (save.Portraits is { } png) files.Add(SaveFolder.PortraitName, png);
        foreach (var (id, bytes) in save.ModData) files.Add(SaveFolder.ModDataName(id), bytes);
        return new(format, world, revision, generation, files, receipts);
    }
    public static byte[] Encode(QualificationCheckpoint checkpoint)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(checkpoint);
        return JsonSerializer.SerializeToUtf8Bytes(new QualificationEnvelope(checkpoint.Version, body, Hash(body)));
    }
    public static QualificationRecovered Decode(byte[] bytes, Guid expectedWorld)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<QualificationEnvelope>(bytes)!;
            Need(envelope is { Version: 1 or 2, Body: not null } && envelope.Sha256 == Hash(envelope.Body), "Container checksum or envelope version mismatch");
            var c = JsonSerializer.Deserialize<QualificationCheckpoint>(envelope.Body)!;
            Need(c is { Files: not null, Receipts: not null } && c.Version == envelope.Version && c.World != Guid.Empty && c.World == expectedWorld, "Container world or format mismatch");
            Need(c.AuthorityGeneration > 0 && c.Revision >= 0 && c.Receipts.All(r => r is { Operation: not null, Result: not null })
                && (c.Version == 1 ? c.Revision == c.Receipts.LongLength : c.Revision == LastAccepted(c.Receipts)), "Receipt sequence/revision incomplete");
            Need(c.Receipts.Select(r => r.Operation.Id).Distinct().Count() == c.Receipts.Length, "Duplicate receipt operation IDs");
            int recoveryStep = 0;
            for (int i = 0; i < c.Receipts.Length; i++)
            {
                var r = c.Receipts[i]; var op = r.Operation;
                // Format 1: receipt i is accepted at revision i + 1. Format 2: accepted revisions start at 1 and rise by 0 or 1; a revision is
                // shared only by version 2 receipts of different persons (one joint commit, in host order).
                long before = i == 0 ? 0 : c.Receipts[i - 1].AcceptedRevision;
                bool shared = i > 0 && r.AcceptedRevision == before;
                Need(c.Version == 1 ? r.Version == 1 && r.AcceptedRevision == i + 1L
                    : r.Version is 1 or 2 && (shared ? r.Version == 2 && c.Receipts[i - 1].Version == 2 : r.AcceptedRevision == before + 1), "Receipt revision sequence broken");
                Need(!shared || !c.Receipts.Take(i).Any(x => x.AcceptedRevision == r.AcceptedRevision && x.Operation.Person == op.Person), "Two receipts for one person in one revision");
                Need(op.Id != Guid.Empty && op.World == c.World
                    && op.Person.World == c.World && op.Person.Number > 0 && op.Actor.Length > 0
                    && (op.Type is "Transfer" or "Move" or "Pickup" or "Give" or "Attack" or QualificationOperation.RecoveryType || QualificationOperation.CoopTypes.Contains(op.Type))
                    && op.AuthorityGeneration > 0 && op.AuthorityGeneration <= c.AuthorityGeneration
                    && (op.Type switch {
                        "Pickup" or "Give" => QualificationOperation.IsCanonicalResource(op.Payload,op.Type=="Give",c.World),
                        "Attack" or "Treat" or "Loot" => QualificationPerson.Parse(op.Payload) is { } target && target.World==c.World && target.ToString()==op.Payload,
                        "PickUpItem" or "GiveItem" or "Equip" => QualificationOperation.IsCanonicalItem(op.Payload, op.Type, c.World),
                        QualificationOperation.RecoveryType => ++recoveryStep <= QualificationOperation.RecoverySteps
                            && op == QualificationOperation.NpcRecovery(op.Person, c.AuthorityGeneration, recoveryStep),
                        _ => QualificationOperation.IsCanonicalVector(op.Payload) })
                    && r.PayloadHash == op.PayloadHash && r.Result.Status == "Accepted" && r.Result.Person == op.Person.ToString()
                    && r.Result.CreatedPlatoon.Length > 0 && r.Result.SquadCount > 0, "Malformed or contradictory receipt");
            }
            Need(c.Files.ContainsKey(SaveFolder.QuickSaveName), "Missing quick.save");
            var game = new SaveGame(SaveFile.Read(c.Files[SaveFolder.QuickSaveName]));
            Need(recoveryStep == 0 || game.Camera.Record.Bools.GetValueOrDefault(QualificationOperation.RecoverySaveFlag),
                "NPC recovery receipt outside a recovery world");
            var used = new HashSet<string>(StringComparer.Ordinal) { SaveFolder.QuickSaveName };
            foreach (var p in game.Platoons)
                if (p.FileName is { } name && c.Files.TryGetValue(name, out var file)) { p.File = SaveFile.Read(file); used.Add(name); }
            foreach (var (name, file) in c.Files)
            {
                if (SaveFolder.TryParseZoneName(name, out var zone)) { game.Zones.Add(zone, new SaveZone(zone, SaveFile.Read(file))); used.Add(name); }
                if (name == SaveFolder.PortraitName) { game.Portraits = file; used.Add(name); }
                if (name.StartsWith(SaveFolder.ModDataDirectory + "/", StringComparison.Ordinal) && name.EndsWith(".dat", StringComparison.Ordinal)
                    && !name[(SaveFolder.ModDataDirectory.Length + 1)..].Contains('/'))
                { game.ModData.Add(name[(SaveFolder.ModDataDirectory.Length + 1)..^4], file); used.Add(name); }
            }
            Need(used.Count == c.Files.Count, "Unknown or unbound container file");
            game.Reindex(); game.CheckZoneFiles();
            Need(game.Problems.Count == 0, "Incomplete engine save: " + string.Join(';', game.Problems));
            var strings = game.Camera.Record.Strings;
            Need(strings.GetValueOrDefault(QualificationIdentityFields.World) == c.World.ToString("N")
                && strings.GetValueOrDefault(FormatKey) == FormatText(c.Version)
                && strings.GetValueOrDefault(RevisionKey) == c.Revision.ToString(CultureInfo.InvariantCulture)
                && strings.GetValueOrDefault(LedgerKey) == Ledger(c.Receipts), "Engine state/receipt evidence mismatch");
            // Fail closed if a serialized platoon that the CAMERA declares is missing. Never substitute template spawning.
            Need(game.Platoons.All(p => p.CharCount <= 0 || p.File is not null || p.Record.Bools.GetValueOrDefault("never been activated")), "Missing character-bearing platoon");
            return new(c, game, envelope.Sha256);
        }
        catch (QualificationRecoveryRequired) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new QualificationRecoveryRequired("Unreadable qualified evidence: " + e.Message); }
    }
    public QualificationRecovered Read(Guid world)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try { return Decode(File.ReadAllBytes(Current), world); }
        catch (QualificationRecoveryRequired) { throw; }
        catch (IOException e) { throw new QualificationRecoveryRequired("Committed file unavailable: " + e.Message); }
        // Staging files are never authority. Missing or damaged committed evidence has no automatic fallback.
    }
    public void Publish(QualificationCheckpoint next, QualificationRecovered? previous, Action<string>? fault)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Decode(Encode(next), next.World);
        if (previous is not null)
        {
            var current = Read(next.World);
            Need(current.Digest == previous.Digest && Extends(previous.Checkpoint, next), "Stale base or receipt history replacement");
        }
        else Need(!File.Exists(Current) && next.Revision == 0 && next.Receipts.Length == 0, "Invalid genesis publication");
        byte[] bytes = Encode(next);
        string stage = Path.Combine(Root, "stage-" + Guid.NewGuid().ToString("N") + ".q3");
        using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            int split = bytes.Length / 2;
            file.Write(bytes.AsSpan(0, split)); fault?.Invoke("mid-write");
            file.Write(bytes.AsSpan(split)); file.Flush(flushToDisk: true);
        }
        fault?.Invoke("after-flush");
        Need(Decode(File.ReadAllBytes(stage), next.World).Digest == Decode(bytes, next.World).Digest, "Staged readback mismatch");
        fault?.Invoke("before-publish");
        if (previous is null) File.Move(stage, Current);
        else File.Replace(stage, Current, null);
        fault?.Invoke("after-publish");
        Need(Read(next.World).Digest == Decode(bytes, next.World).Digest, "Publication verification failed");
    }
    public void Dispose() { if (!disposed) { disposed = true; lease.Dispose(); } }
}

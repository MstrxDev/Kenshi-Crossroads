// Kenshi: Crossroads C11 assignment 3. GPL-3.0-or-later. Compiled into the headless host, the headless replica and the Meitou client.
// The state-channel records of real-world co-op play (docs/c11-coop-combat.md), all volatile presentation data:
//   FighterState   one person's combat presentation in a frame: the technique it plays and how far, the last hit taken, the hit reaction, the
//                  stun, the get-up and stagger holds, its drawn weapon and its target. Ages are host ticks before the frame's tick, so a replica
//                  places them on its own tick line without sharing the host's clock.
//   BodyState      one person's medical state and inventory, in the game's own save format (a PersonDescription), with the host's digest.
//   GroundList     the loose items within the frame's interest, with their digest.
//   BodyDigest     the digest a frame carries per person and a replica computes from its own copy: equal digests, equal body state.
// Nothing here is durable: the durable facts are the receipts and the committed checkpoint.
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using Meitou.Simulation;
using Meitou.Simulation.Items;

namespace Crossroads.Play;

/// <summary>Flags of a <see cref="FighterState"/>.</summary>
[Flags]
public enum FighterFlags : byte
{
    None = 0, InCombat = 1, CombatRunning = 2, Down = 4, Crawl = 8, HitHeavy = 16, HitBehind = 32, TreatKneels = 64,
}

/// <summary>
/// C11 A3: one person's combat presentation at the frame's tick. <see cref="Attack"/> and <see cref="React"/> are the combat techniques' string ids
/// ("" none), <see cref="Stumble"/> the hit reaction's animation record name ("" none). Every age is in host ticks before the frame's tick (-1: none);
/// every "left" count in host ticks after it (0: none).
/// </summary>
public readonly record struct FighterState(ulong Number, FighterFlags Flags, ushort Drawn, ulong Target,
    string Attack, short AttackAge, short AttackTicks, string React, short ReactAge, short ReactTicks,
    short HitAge, sbyte HitPart, string Stumble, short StumbleAge, short StunLeft, short GettingUpLeft, short StaggeredLeft)
{
    static int Text(string s) => 1 + Encoding.UTF8.GetByteCount(s);
    public int Size => 8 + 1 + 2 + 8 + Text(Attack) + 4 + Text(React) + 4 + 2 + 1 + Text(Stumble) + 2 + 6;

    static Span<byte> Put(Span<byte> span, string s)
    {
        int n = Encoding.UTF8.GetBytes(s, span[1..]);
        if (n > 255) throw new ArgumentException("Fighter text too long");
        span[0] = (byte)n;
        return span[(1 + n)..];
    }

    static string Get(ref ReadOnlySpan<byte> span)
    {
        if (span.Length < 1 || span[0] + 1 > span.Length) throw new IOException("Fighter text out of bounds");
        string s = Encoding.UTF8.GetString(span.Slice(1, span[0]));
        span = span[(1 + span[0])..];
        return s;
    }

    public Span<byte> Write(Span<byte> span)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(span, Number); span[8] = (byte)Flags; BinaryPrimitives.WriteUInt16LittleEndian(span[9..], Drawn);
        BinaryPrimitives.WriteUInt64LittleEndian(span[11..], Target); span = span[19..];
        span = Put(span, Attack); BinaryPrimitives.WriteInt16LittleEndian(span, AttackAge); BinaryPrimitives.WriteInt16LittleEndian(span[2..], AttackTicks); span = span[4..];
        span = Put(span, React); BinaryPrimitives.WriteInt16LittleEndian(span, ReactAge); BinaryPrimitives.WriteInt16LittleEndian(span[2..], ReactTicks); span = span[4..];
        BinaryPrimitives.WriteInt16LittleEndian(span, HitAge); span[2] = (byte)HitPart; span = span[3..];
        span = Put(span, Stumble); BinaryPrimitives.WriteInt16LittleEndian(span, StumbleAge); span = span[2..];
        BinaryPrimitives.WriteInt16LittleEndian(span, StunLeft); BinaryPrimitives.WriteInt16LittleEndian(span[2..], GettingUpLeft); BinaryPrimitives.WriteInt16LittleEndian(span[4..], StaggeredLeft);
        return span[6..];
    }

    public static FighterState Read(ref ReadOnlySpan<byte> span)
    {
        if (span.Length < 19) throw new IOException("Truncated fighter");
        ulong number = BinaryPrimitives.ReadUInt64LittleEndian(span); var flags = (FighterFlags)span[8]; ushort drawn = BinaryPrimitives.ReadUInt16LittleEndian(span[9..]);
        ulong target = BinaryPrimitives.ReadUInt64LittleEndian(span[11..]); span = span[19..];
        string attack = Get(ref span); if (span.Length < 4) throw new IOException("Truncated fighter");
        short attackAge = BinaryPrimitives.ReadInt16LittleEndian(span), attackTicks = BinaryPrimitives.ReadInt16LittleEndian(span[2..]); span = span[4..];
        string react = Get(ref span); if (span.Length < 7) throw new IOException("Truncated fighter");
        short reactAge = BinaryPrimitives.ReadInt16LittleEndian(span), reactTicks = BinaryPrimitives.ReadInt16LittleEndian(span[2..]); span = span[4..];
        short hitAge = BinaryPrimitives.ReadInt16LittleEndian(span); sbyte hitPart = (sbyte)span[2]; span = span[3..];
        string stumble = Get(ref span); if (span.Length < 8) throw new IOException("Truncated fighter");
        short stumbleAge = BinaryPrimitives.ReadInt16LittleEndian(span); span = span[2..];
        short stun = BinaryPrimitives.ReadInt16LittleEndian(span), up = BinaryPrimitives.ReadInt16LittleEndian(span[2..]), staggered = BinaryPrimitives.ReadInt16LittleEndian(span[4..]);
        span = span[6..];
        return new(number, flags, drawn, target, attack, attackAge, attackTicks, react, reactAge, reactTicks, hitAge, hitPart, stumble, stumbleAge, stun, up, staggered);
    }

    /// <summary>A tick span clamped into the wire's range.</summary>
    public static short Clamp(long ticks) => (short)Math.Clamp(ticks, -1, short.MaxValue);
}

/// <summary>C11 A3: one loose item as the host's world holds it. <see cref="Id"/> is the host's ground item id (volatile, per execution).</summary>
public readonly record struct GroundEntry(int Id, string Record, int Quantity, float Quality, string Material, Vector3 Position, Quaternion Rotation);

/// <summary>C11 A3: the loose items within a frame's interest at <see cref="Tick"/> of <see cref="Execution"/>, with their digest.</summary>
public sealed record GroundList(Guid Execution, long Tick, uint Digest, GroundEntry[] Items)
{
    public const int MaxItems = 4096;

    public byte[] Encode()
    {
        if (Items.Length > MaxItems) throw new ArgumentException("Too many loose items");
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes, Encoding.UTF8, true);
        w.Write(Execution.ToByteArray()); w.Write(Tick); w.Write(Digest); w.Write(Items.Length);
        foreach (var i in Items)
        {
            w.Write(i.Id); w.Write(i.Record); w.Write(i.Quantity); w.Write(i.Quality); w.Write(i.Material);
            w.Write(i.Position.X); w.Write(i.Position.Y); w.Write(i.Position.Z);
            w.Write(i.Rotation.X); w.Write(i.Rotation.Y); w.Write(i.Rotation.Z); w.Write(i.Rotation.W);
        }
        w.Flush();
        return bytes.ToArray();
    }

    public static GroundList Decode(byte[] payload)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
            var execution = new Guid(r.ReadBytes(16)); long tick = r.ReadInt64(); uint digest = r.ReadUInt32(); int count = r.ReadInt32();
            if (count < 0 || count > MaxItems) throw new IOException("Loose item count out of bounds");
            var items = new GroundEntry[count];
            for (int k = 0; k < count; k++)
                items[k] = new(r.ReadInt32(), r.ReadString(), r.ReadInt32(), r.ReadSingle(), r.ReadString(), new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                    new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
            if (r.BaseStream.Position != payload.Length) throw new IOException("Loose item list has trailing bytes");
            return new(execution, tick, digest, items);
        }
        catch (EndOfStreamException) { throw new IOException("Truncated loose item list"); }
    }

    /// <summary>The digest of a set of loose items: record, quantity, quality, material and place (to a tenth of a unit), in a fixed order.</summary>
    public static uint DigestOf(IEnumerable<GroundEntry> items)
    {
        var keys = items.Select(Key).Order(StringComparer.Ordinal).ToArray();
        return Fnv(string.Join('\n', keys));
    }

    public static string Key(GroundEntry i) => string.Create(CultureInfo.InvariantCulture,
        $"{i.Record}|{i.Quantity}|{MathF.Round(i.Quality * 1000)}|{i.Material}|{MathF.Round(i.Position.X * 10)}|{MathF.Round(i.Position.Z * 10)}");

    public static uint Fnv(string text)
    {
        uint h = 2166136261;
        foreach (byte b in Encoding.UTF8.GetBytes(text)) { h ^= b; h *= 16777619; }
        return h == 0 ? 1 : h;
    }
}

/// <summary>C11 A3: one person's body state: the host's digest of it and the person in the game's own save format.</summary>
public sealed record BodyState(uint Digest, PersonDescription Person)
{
    public byte[] Encode()
    {
        byte[] person = Person.Encode();
        var bytes = new byte[4 + person.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Digest);
        person.CopyTo(bytes, 4);
        return bytes;
    }

    public static BodyState Decode(ReadOnlySpan<byte> span)
    {
        if (span.Length < 4) throw new IOException("Truncated body state");
        return new(BinaryPrimitives.ReadUInt32LittleEndian(span), PersonDescription.Decode(span[4..]));
    }
}

/// <summary>
/// C11 A3: the digest of a person's body state as a frame carries it: the medical state (dead, unconscious, coma, blood to a unit, bleeding to a
/// tenth, each part's flesh, stun and bandage to a unit and its limb) and every item it carries (record, section, cell, turned, quantity, quality,
/// material, charges to a tenth), in a fixed order. The host and a replica compute it the same way from their own copy, so equal digests mean an
/// equal body state to that precision; continuous changes inside it (healing, bleeding) are followed at that precision, the exact values at each
/// commit (the host pushes the body states then).
/// </summary>
public static class BodyDigest
{
    public static uint Of(CharacterCold? cold) => cold is null ? 0 : GroundList.Fnv(Text(cold.Medical, cold.Inventory, exact: false));

    /// <summary>The exact body state as text (every float in full), for the evidence: equal text on the host and a replica, equal values.</summary>
    public static string Exact(CharacterCold cold) => Text(cold.Medical, cold.Inventory, exact: true);
    public static uint ExactHash(CharacterCold cold) => GroundList.Fnv(Exact(cold));

    public static string Text(Meitou.Simulation.Bodies.MedicalState? medical, Inventory? inventory, bool exact)
    {
        var s = new StringBuilder(256);
        string F(float v, float scale) => exact ? v.ToString("R", CultureInfo.InvariantCulture) : MathF.Floor(v * scale).ToString(CultureInfo.InvariantCulture);
        if (medical is { } m)
        {
            s.Append(m.Dead ? 'D' : '-').Append(m.Unconscious ? 'U' : '-').Append(m.Coma ? 'C' : '-').Append('|').Append(F(m.Blood, 1)).Append('|').Append(F(m.Bleeding, 10));
            foreach (var p in m.Parts) s.Append('|').Append(p.Template.StringId).Append(':').Append(F(p.Flesh, 1)).Append(':').Append(F(p.Stun, 1)).Append(':').Append(F(p.Bandage, 1)).Append(':').Append((int)p.Limb);
        }
        s.Append('#');
        if (inventory is not null)
            foreach (var line in Items(inventory, "").Order(StringComparer.Ordinal)) s.Append(line).Append(';');
        return s.ToString();

        IEnumerable<string> Items(Inventory inv, string within)
        {
            foreach (var i in inv.Items)
            {
                yield return string.Create(CultureInfo.InvariantCulture,
                    $"{within}{i.Section}@{i.X},{i.Y}{(i.Rotated ? "r" : "")}={i.Record}x{i.Quantity}q{F(i.Quality, 1000)}m{i.MaterialId}c{F(i.Charges, 10)}");
                if (i.Contents is { } bag) foreach (var inner in Items(bag, within + i.Record + ">")) yield return inner;
            }
        }
    }

    /// <summary>Every unit a person carries, by item kind (record, material, quality to a thousandth), its bag's contents included.</summary>
    public static Dictionary<string, int> Units(CharacterCold? cold)
    {
        var units = new Dictionary<string, int>(StringComparer.Ordinal);
        if (cold?.Inventory is { } inventory) Count(inventory, units);
        return units;
    }

    public static void Count(Inventory inv, Dictionary<string, int> units)
    {
        foreach (var i in inv.Items)
        {
            string key = KindOf(i);
            units[key] = units.GetValueOrDefault(key) + i.Quantity;
            if (i.Contents is { } bag) Count(bag, units);
        }
    }

    public static string KindOf(ItemInstance i) => string.Create(CultureInfo.InvariantCulture, $"{i.Record}|{i.MaterialId}|{MathF.Round(i.Quality * 1000)}");
}

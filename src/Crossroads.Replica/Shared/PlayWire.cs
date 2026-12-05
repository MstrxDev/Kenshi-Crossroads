// Kenshi: Crossroads FG1/FG2 slice. GPL-3.0-or-later.
// State channel shared by the headless host and the Meitou client module. Volatile by contract:
// a frame is never durable evidence. Durable facts travel only as receipts on the v1 control channel.
// FG2: frame format 2 carries the movement state the game's own animation system needs (velocity, goal, task, mode),
// and a resync notice names the execution and revision of the committed checkpoint a replica must reload.
// C11 NPC lifecycle (docs/c11-npc-lifecycle.md): frame format 3 adds each person's life state (alive or a corpse), the interest the frame
// covers (centres and radius) and the host's recent lifecycle events; a replica asks for the bodies it lacks on this channel and the host answers
// with each person in the game's own save format. Presence is state, carried by every frame: a lost message delays a body, never decides one.
// C11 assignment 3 (docs/c11-coop-combat.md): frame format 4 adds each person's body-state digest (medical state and inventory), the fighters'
// combat presentation (techniques, hits, knock-outs, getting up) and a digest of the loose items in the interest. A replica asks for a person's
// body state or the ground list when its own copy's digest differs; the host also pushes them when they change. Still volatile: the durable
// facts are the receipts and the committed checkpoint.
using System.Buffers.Binary;
using System.Numerics;

namespace Crossroads.Play;

public static class PlayWire
{
    public const byte CheckpointMessage = 1;   // Brotli of the committed container, served only after a witness check
    public const byte FrameMessage = 2;        // one live tick
    public const byte ResyncMessage = 3;       // the host discarded its live world: execution, revision, reason, then the committed checkpoint
    public const byte DescribeMessage = 4;     // C11, replica to host: the persons of the current frame it holds no body for (read-only request)
    public const byte DescriptionMessage = 5;  // C11, host to replica: one person's body in the game's own save format; droppable, asked again
    public const byte BodyAskMessage = 6;      // C11 A3, replica to host: persons whose body state (medical, inventory) differs from the frame's digest
    public const byte BodyStateMessage = 7;    // C11 A3, host to replica: one person's body state in the game's own save format, with its digest
    public const byte GroundAskMessage = 8;    // C11 A3, replica to host: the loose items of the interest, asked when the frame's ground digest differs
    public const byte GroundMessage = 9;       // C11 A3, host to replica: the loose items of the interest (GroundList)
    public const uint FrameMagic = 0x34465243; // "CRF4"
    public const int MaxDescribe = 64;         // person numbers per request
    public const byte ReasonRollback = 1;      // an operation was not committed; the live world was reloaded from the last committed revision
    public const int MaxMessageBytes = 64 * 1024 * 1024;
    // Additive control-channel kind: provisional admission. Carries no receipt and no revision change.
    public const string AdmittedKind = "admitted";
    public const string AdmittedStatus = "Admitted";
    // FG3, additive: the walk has ended but its commit waits for another movement in flight. Provisional like `admitted`: no receipt.
    // Sent only when there is such a wait, so a single operation is answered exactly as in FG1/FG2.
    public const string ArrivedKind = "arrived";
    public const string ArrivedStatus = "Arrived";
    // FG3: a final refusal while a joint commit is closing. Nothing was admitted; the same order may be sent again.
    public const string CommitPendingStatus = "CommitPending";
    // C11 A3 (persistent player seats), additive: unsolicited, when a seat's character changes (it died, its death was committed, it went missing);
    // the status is the receiving seat's own character (SeatState.Character) and the state lists every seat. Acknowledges nothing durable.
    public const string SeatKind = "seat";
    // C11 A3: a final answer without a receipt: the order's character was knocked out or died on the way, so the walk or action ended where the engine
    // left it. Nothing was committed; it is not an arrival.
    public const string InterruptedStatus = "Interrupted";
    // C11 A4 (session lifecycle, docs/c11-session-lifecycle.md), additive. A joined client sends `ping` every PingSeconds on the control channel; the
    // host answers `pong` at once, outside the world's gate. Each side counts a silence of SilenceSeconds (the host: no line from the client; the
    // client: no message on either channel) as a lost connection. The host then frees the seat (the character and the seat's ownership stay in the
    // world, under the world's rules); the client stops showing the world as live and reconnects. `leave` ends a session on purpose (answered
    // `result`/`Left`); `closing` is the host's notice, to every joined client, that it is shutting down. None of them carries a durable fact.
    public const string PingKind = "ping";
    public const string PongKind = "pong";
    public const string LeaveKind = "leave";
    public const string LeftStatus = "Left";
    public const string ClosingKind = "closing";
    public const double PingSeconds = 2, SilenceSeconds = 10;
    /// <summary>The silence after which a connection counts as lost: SilenceSeconds, or CROSSROADS_HEARTBEAT_SILENCE (test control only, 3-60 s).</summary>
    public static double Silence() =>
        double.TryParse(Environment.GetEnvironmentVariable("CROSSROADS_HEARTBEAT_SILENCE"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double s) ? Math.Clamp(s, 3, 60) : SilenceSeconds;
    /// <summary>Control-channel kinds that carry nothing for an order: the heartbeat answer and the host's shutdown notice.</summary>
    public static bool Housekeeping(string kind) => kind is PongKind or ClosingKind;
    /// <summary>Control-channel kinds that acknowledge nothing durable.</summary>
    public static bool Provisional(string kind) => kind is AdmittedKind or ArrivedKind or SeatKind;

    public static void Write(Stream stream, byte type, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = type;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], payload.Length);
        stream.Write(header);
        stream.Write(payload);
    }

    public static (byte Type, byte[] Payload)? Read(Stream stream)
    {
        Span<byte> header = stackalloc byte[5];
        int got = 0;
        while (got < 5)
        {
            int n = stream.Read(header[got..]);
            if (n == 0) return got == 0 ? null : throw new IOException("Truncated state message");
            got += n;
        }
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        if (length < 0 || length > MaxMessageBytes) throw new IOException("State message size out of bounds");
        var payload = new byte[length];
        stream.ReadExactly(payload);
        return (header[0], payload);
    }
}

/// <summary>
/// C11: <see cref="Life"/> is <see cref="Lifecycle.Alive"/> or <see cref="Lifecycle.Dead"/> (a corpse, still in the world). C11 A3: <see cref="Body"/>
/// is the digest of the person's medical state and inventory as the host holds them (<see cref="BodyDigest"/>).
/// </summary>
public readonly record struct FramePerson(ulong Number, Vector3 Position, float Yaw, Vector3 Velocity, Vector2 Goal, byte Task, byte Mode, byte Life = Lifecycle.Alive, uint Body = 0);

/// <summary>C11: one change of a person's presence in the host's world, as the host classified it. Numbered per execution.</summary>
public readonly record struct LifeEvent(long Seq, ulong Number, byte Kind, long Tick);

/// <summary>C11: life states and the kinds of lifecycle event.</summary>
public static class Lifecycle
{
    public const byte Alive = 0, Dead = 1;
    /// <summary>A person made after the checkpoint this execution loaded (a number at or past its allocator watermark), in the world for the first time.</summary>
    public const byte Created = 1;
    /// <summary>A person the host already held (stored, saved or kept), back in the world under the same number.</summary>
    public const byte Returned = 2;
    /// <summary>Out of the world but held by the engine for its squad's return (alive or as a corpse): not a death, not a removal.</summary>
    public const byte Stored = 3;
    /// <summary>Dead; the body stays in the world as a corpse.</summary>
    public const byte Died = 4;
    /// <summary>The body left the world for good (a corpse decayed or unloaded, eaten, burst...): never made again.</summary>
    public const byte Removed = 5;
    public static string Name(byte kind) => kind switch { Created => "created", Returned => "returned", Stored => "stored", Died => "died", Removed => "removed", _ => "?" };
}

/// <summary>
/// C11: a replica's request for the bodies of persons that the current frame lists and that it holds no body for. It changes nothing on the host:
/// the host answers each with a <see cref="PersonDescription"/> while the person is in its live world, and ignores the rest.
/// </summary>
public sealed record DescribeRequest(ulong[] Numbers)
{
    public byte[] Encode()
    {
        if (Numbers.Length > PlayWire.MaxDescribe) throw new ArgumentException("Too many persons in one request");
        var bytes = new byte[4 + Numbers.Length * 8];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, Numbers.Length);
        for (int i = 0; i < Numbers.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(4 + i * 8), Numbers[i]);
        return bytes;
    }

    public static DescribeRequest Decode(ReadOnlySpan<byte> span)
    {
        if (span.Length < 4) throw new IOException("Truncated describe request");
        int count = BinaryPrimitives.ReadInt32LittleEndian(span);
        if (count < 0 || count > PlayWire.MaxDescribe || span.Length != 4 + count * 8) throw new IOException("Describe request size out of bounds");
        var numbers = new ulong[count];
        for (int i = 0; i < count; i++) numbers[i] = BinaryPrimitives.ReadUInt64LittleEndian(span[(4 + i * 8)..]);
        return new(numbers);
    }
}

/// <summary>
/// C11: one person's body as the host's live world holds it at <see cref="Tick"/> of <see cref="Execution"/>: the person's platoon file in the
/// game's own save format (<see cref="Platoon"/>, one character, the person key in its state record), the host squad it belongs to, its faction and
/// life state. <see cref="Watermark"/> is the host's person allocator (the next number it would issue): a replica's world accepts the keys the host
/// issued below it, and issues none itself. Volatile like a frame: presentation data, never a durable fact.
/// </summary>
public sealed record PersonDescription(Guid Execution, long Tick, ulong Number, ulong Watermark, int Squad, int Faction, byte Life, string PlatoonName, byte[] Platoon)
{
    public byte[] Encode()
    {
        byte[] name = System.Text.Encoding.UTF8.GetBytes(PlatoonName);
        var bytes = new byte[16 + 8 + 8 + 8 + 4 + 4 + 1 + 4 + name.Length + 4 + Platoon.Length];
        var span = bytes.AsSpan();
        Execution.TryWriteBytes(span); span = span[16..];
        BinaryPrimitives.WriteInt64LittleEndian(span, Tick); span = span[8..];
        BinaryPrimitives.WriteUInt64LittleEndian(span, Number); span = span[8..];
        BinaryPrimitives.WriteUInt64LittleEndian(span, Watermark); span = span[8..];
        BinaryPrimitives.WriteInt32LittleEndian(span, Squad); span = span[4..];
        BinaryPrimitives.WriteInt32LittleEndian(span, Faction); span = span[4..];
        span[0] = Life; span = span[1..];
        BinaryPrimitives.WriteInt32LittleEndian(span, name.Length); span = span[4..];
        name.CopyTo(span); span = span[name.Length..];
        BinaryPrimitives.WriteInt32LittleEndian(span, Platoon.Length); span = span[4..];
        Platoon.CopyTo(span);
        return bytes;
    }

    public static PersonDescription Decode(ReadOnlySpan<byte> span)
    {
        if (span.Length < 57) throw new IOException("Truncated person description");
        var execution = new Guid(span[..16]); span = span[16..];
        long tick = BinaryPrimitives.ReadInt64LittleEndian(span); span = span[8..];
        ulong number = BinaryPrimitives.ReadUInt64LittleEndian(span); span = span[8..];
        ulong watermark = BinaryPrimitives.ReadUInt64LittleEndian(span); span = span[8..];
        if (number == 0 || number >= watermark) throw new IOException("Person description number outside the host's allocator");
        int squad = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        int faction = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        byte life = span[0]; span = span[1..];
        int nameLength = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        if (nameLength < 0 || nameLength > 4096 || nameLength + 4 > span.Length) throw new IOException("Person description name out of bounds");
        string name = System.Text.Encoding.UTF8.GetString(span[..nameLength]); span = span[nameLength..];
        int length = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        if (length < 0 || length != span.Length) throw new IOException("Person description body out of bounds");
        return new(execution, tick, number, watermark, squad, faction, life, name, span.ToArray());
    }
}

/// <summary>The host's live world was replaced. <see cref="Container"/> is the Brotli of the committed container, served after a witness check.</summary>
public sealed record ResyncNotice(Guid Execution, long Revision, byte Reason, byte[] Container)
{
    public byte[] Encode()
    {
        var bytes = new byte[16 + 8 + 1 + Container.Length];
        Execution.TryWriteBytes(bytes);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), Revision);
        bytes[24] = Reason;
        Container.CopyTo(bytes, 25);
        return bytes;
    }

    public static ResyncNotice Decode(ReadOnlySpan<byte> span)
    {
        if (span.Length < 26) throw new IOException("Truncated resync notice");
        return new(new Guid(span[..16]), BinaryPrimitives.ReadInt64LittleEndian(span[16..]), span[24], span[25..].ToArray());
    }
}

/// <summary>
/// One live tick as the host saw it. Revision is the durable revision this live state descends from.
/// C11: <see cref="People"/> is every person in the host's world within <see cref="Radius"/> of one of <see cref="Centres"/> (the seats'
/// characters), each with its life state; <see cref="Events"/> are the host's lifecycle events of the last few seconds within the same interest,
/// repeated in every frame so that a lost frame loses none of them. A replica decides presence from <see cref="People"/> and the interest alone.
/// C11 A3: <see cref="Fighters"/> is the combat presentation of every person in the interest that is fighting, hit, down or getting up;
/// <see cref="Ground"/> the digest of the loose items within the interest (<see cref="GroundList"/>), <see cref="GroundCount"/> their number.
/// </summary>
public sealed record PlayFrame(Guid World, Guid Execution, long Revision, long Tick, double GameHours, FramePerson[] People, float Radius, Vector3[] Centres, LifeEvent[] Events,
    FighterState[]? Fighters = null, uint Ground = 0, int GroundCount = 0)
{
    const int PersonBytes = 8 + 12 + 4 + 12 + 8 + 2 + 1 + 4, EventBytes = 8 + 8 + 1 + 8;
    public const int MaxCentres = 8, MaxEvents = 512, MaxFighters = 1024;
    public FighterState[] FighterList => Fighters ?? [];

    /// <summary>Whether <paramref name="at"/> is inside the frame's interest by at least <paramref name="margin"/>.</summary>
    public bool Inside(Vector3 at, float margin = 0)
    {
        foreach (var c in Centres) if (Vector3.Distance(at, c) <= Radius - margin) return true;
        return false;
    }

    public byte[] Encode()
    {
        if (Centres.Length > MaxCentres || Events.Length > MaxEvents || FighterList.Length > MaxFighters) throw new ArgumentException("Frame interest, events or fighters out of bounds");
        int fighterBytes = 0;
        foreach (var f in FighterList) fighterBytes += f.Size;
        var bytes = new byte[4 + 16 + 16 + 8 + 8 + 8 + 4 + 4 + Centres.Length * 12 + 4 + People.Length * PersonBytes + 4 + Events.Length * EventBytes + 4 + fighterBytes + 8];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, PlayWire.FrameMagic); span = span[4..];
        World.TryWriteBytes(span); span = span[16..];
        Execution.TryWriteBytes(span); span = span[16..];
        BinaryPrimitives.WriteInt64LittleEndian(span, Revision); span = span[8..];
        BinaryPrimitives.WriteInt64LittleEndian(span, Tick); span = span[8..];
        BinaryPrimitives.WriteDoubleLittleEndian(span, GameHours); span = span[8..];
        BinaryPrimitives.WriteSingleLittleEndian(span, Radius); span = span[4..];
        BinaryPrimitives.WriteInt32LittleEndian(span, Centres.Length); span = span[4..];
        foreach (var c in Centres)
        {
            BinaryPrimitives.WriteSingleLittleEndian(span, c.X); BinaryPrimitives.WriteSingleLittleEndian(span[4..], c.Y); BinaryPrimitives.WriteSingleLittleEndian(span[8..], c.Z);
            span = span[12..];
        }
        BinaryPrimitives.WriteInt32LittleEndian(span, People.Length); span = span[4..];
        foreach (var p in People)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span, p.Number);
            BinaryPrimitives.WriteSingleLittleEndian(span[8..], p.Position.X);
            BinaryPrimitives.WriteSingleLittleEndian(span[12..], p.Position.Y);
            BinaryPrimitives.WriteSingleLittleEndian(span[16..], p.Position.Z);
            BinaryPrimitives.WriteSingleLittleEndian(span[20..], p.Yaw);
            BinaryPrimitives.WriteSingleLittleEndian(span[24..], p.Velocity.X);
            BinaryPrimitives.WriteSingleLittleEndian(span[28..], p.Velocity.Y);
            BinaryPrimitives.WriteSingleLittleEndian(span[32..], p.Velocity.Z);
            BinaryPrimitives.WriteSingleLittleEndian(span[36..], p.Goal.X);
            BinaryPrimitives.WriteSingleLittleEndian(span[40..], p.Goal.Y);
            span[44] = p.Task; span[45] = p.Mode; span[46] = p.Life;
            BinaryPrimitives.WriteUInt32LittleEndian(span[47..], p.Body);
            span = span[PersonBytes..];
        }
        BinaryPrimitives.WriteInt32LittleEndian(span, Events.Length); span = span[4..];
        foreach (var e in Events)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span, e.Seq);
            BinaryPrimitives.WriteUInt64LittleEndian(span[8..], e.Number);
            span[16] = e.Kind;
            BinaryPrimitives.WriteInt64LittleEndian(span[17..], e.Tick);
            span = span[EventBytes..];
        }
        BinaryPrimitives.WriteInt32LittleEndian(span, FighterList.Length); span = span[4..];
        foreach (var f in FighterList) span = f.Write(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span, Ground); BinaryPrimitives.WriteInt32LittleEndian(span[4..], GroundCount);
        return bytes;
    }

    public static PlayFrame Decode(ReadOnlySpan<byte> span)
    {
        if (span.Length < 64 || BinaryPrimitives.ReadUInt32LittleEndian(span) != PlayWire.FrameMagic) throw new IOException("Not a Crossroads frame");
        span = span[4..];
        var world = new Guid(span[..16]); span = span[16..];
        var execution = new Guid(span[..16]); span = span[16..];
        long revision = BinaryPrimitives.ReadInt64LittleEndian(span); span = span[8..];
        long tick = BinaryPrimitives.ReadInt64LittleEndian(span); span = span[8..];
        double hours = BinaryPrimitives.ReadDoubleLittleEndian(span); span = span[8..];
        float radius = BinaryPrimitives.ReadSingleLittleEndian(span); span = span[4..];
        int centreCount = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        if (centreCount < 0 || centreCount > MaxCentres || (long)centreCount * 12 + 4 > span.Length) throw new IOException("Frame interest out of bounds");
        var centres = new Vector3[centreCount];
        for (int i = 0; i < centreCount; i++)
        {
            centres[i] = new(BinaryPrimitives.ReadSingleLittleEndian(span), BinaryPrimitives.ReadSingleLittleEndian(span[4..]), BinaryPrimitives.ReadSingleLittleEndian(span[8..]));
            span = span[12..];
        }
        int count = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        if (count < 0 || (long)count * PersonBytes + 4 > span.Length) throw new IOException("Frame person count out of bounds");
        var people = new FramePerson[count];
        for (int i = 0; i < count; i++)
        {
            byte life = span[46];
            if (life > Lifecycle.Dead) throw new IOException("Frame life state out of range");
            people[i] = new(BinaryPrimitives.ReadUInt64LittleEndian(span),
                new(BinaryPrimitives.ReadSingleLittleEndian(span[8..]), BinaryPrimitives.ReadSingleLittleEndian(span[12..]), BinaryPrimitives.ReadSingleLittleEndian(span[16..])),
                BinaryPrimitives.ReadSingleLittleEndian(span[20..]),
                new(BinaryPrimitives.ReadSingleLittleEndian(span[24..]), BinaryPrimitives.ReadSingleLittleEndian(span[28..]), BinaryPrimitives.ReadSingleLittleEndian(span[32..])),
                new(BinaryPrimitives.ReadSingleLittleEndian(span[36..]), BinaryPrimitives.ReadSingleLittleEndian(span[40..])), span[44], span[45], life,
                BinaryPrimitives.ReadUInt32LittleEndian(span[47..]));
            span = span[PersonBytes..];
        }
        int eventCount = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        if (eventCount < 0 || eventCount > MaxEvents || (long)eventCount * EventBytes + 4 > span.Length) throw new IOException("Frame event count out of bounds");
        var events = new LifeEvent[eventCount];
        for (int i = 0; i < eventCount; i++)
        {
            events[i] = new(BinaryPrimitives.ReadInt64LittleEndian(span), BinaryPrimitives.ReadUInt64LittleEndian(span[8..]), span[16], BinaryPrimitives.ReadInt64LittleEndian(span[17..]));
            span = span[EventBytes..];
        }
        int fighterCount = BinaryPrimitives.ReadInt32LittleEndian(span); span = span[4..];
        if (fighterCount < 0 || fighterCount > MaxFighters) throw new IOException("Frame fighter count out of bounds");
        var fighters = new FighterState[fighterCount];
        for (int i = 0; i < fighterCount; i++) fighters[i] = FighterState.Read(ref span);
        if (span.Length != 8) throw new IOException("Frame ground section out of bounds");
        return new(world, execution, revision, tick, hours, people, radius, centres, events, fighters, BinaryPrimitives.ReadUInt32LittleEndian(span), BinaryPrimitives.ReadInt32LittleEndian(span[4..]));
    }
}

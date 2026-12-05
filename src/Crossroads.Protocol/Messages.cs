using System.Text.Json;
using System.Net.Sockets;

namespace Crossroads.Protocol;

// Version 1, with optional C3 session fields and optional C8 module-seat fields: bounded UTF-8 JSON lines over TCP.
// Optional fields are omitted when absent, so earlier clients, hosts and worlds exchange unchanged lines.
public static class Wire
{
    public const int Version = 1;
    public const int MaxLineBytes = 65536;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Decode<T>(string line) => JsonSerializer.Deserialize<T>(line, Json)
        ?? throw new JsonException("Missing message");
    public static async Task<string?> ReadLine(Stream stream, CancellationToken cancellation = default)
    {
        // No StreamReader.ReadLine: an unbounded line must not allocate unbounded memory.
        using var bytes = new MemoryStream();
        byte[] one = new byte[1];
        while (await stream.ReadAsync(one, cancellation) != 0)
        {
            if (one[0] == (byte)'\n') return System.Text.Encoding.UTF8.GetString(bytes.ToArray());
            if (bytes.Length >= MaxLineBytes) throw new IOException("Message exceeds 64 KiB");
            bytes.WriteByte(one[0]);
        }
        if (bytes.Length != 0) throw new IOException("Truncated message");
        return null;
    }
    public static Task WriteLine(Stream stream, string line, CancellationToken cancellation = default) =>
        stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(line + "\n"), cancellation).AsTask();

    public static void EnableLanKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
    }
}

public sealed record Position(float X, float Y, float Z);
public sealed record Binding(string Person, Guid Execution, int Slot, int Generation, int Attempt);
public sealed record PersonState(string Person, string Name, int Squad, string Platoon, Position Position, Binding Binding,
    bool Hostile = false, HealthState? Health = null,
    // C11 A3: the items the character carries, as the host holds them (record, name, section, cell, quantity); omitted when absent.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ItemState[]? Items = null);
public sealed record ItemState(string Record, string Name, string Section, int X, int Y, int Quantity);
public sealed record HealthState(float Blood, bool Incapacitated, bool Dead, HealthPartState[] Parts);
public sealed record HealthPartState(string Name, float Flesh, float Stun, float Maximum);
public sealed record Receipt(Guid Operation, long Revision, string Person, string CreatedPlatoon, int SquadCount, string PayloadHash,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Opponent = null,
    // C8: "module:<id>" when an optional module proposed the accepted operation. Derived from the durable receipt actor.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Source = null);
public sealed record WorldState(Guid World, Guid Execution, long Revision, string Digest, int SquadCount,
    PersonState[] People, Receipt[] Receipts, ResourceState[]? Resources = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] WorldClock? Clock = null,
    // C11 A3 (persistent player seats): every seat and what its character is now; omitted when absent.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SeatState[]? Seats = null);
/// <summary>
/// C11 A3: a seat and its character. Character: "Live" (in the world and not dead; it may be down, see its health), "Dead" (died in this host
/// execution; the death is not in a committed revision yet), "Deceased" (the committed world holds the character dead: the seat has no living
/// character), "Missing" (gone from the live world without a death the host saw: refused, never taken for a death). Revision: the committed revision
/// that first held a "Deceased" seat's death.
/// </summary>
public sealed record SeatState(string Player, string Person, string Character, string? Name = null, long? Revision = null);
public sealed record WorldClock(int Day, int Hour, int Minute);
// C4 authored single-item supplies; the key is a unique content record within this disposable world.
public sealed record ResourceState(string Key, string Name, int Quantity, Position? Ground, string? Holder);
public sealed record Request(int Version, string Kind, Guid RequestId, Guid Operation = default,
    Binding? Binding = null, Position? Target = null, string? Player = null, string? JoinCode = null,
    Guid Session = default, long? Revision = null, string? Resource = null, string? Recipient = null, string? Opponent = null,
    // C8 module seat, contract 1. hello: Module, Contract, Capabilities and the world's module token in JoinCode.
    // propose: Session is the seat ID and Capabilities names the single capability being used.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Module = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Contract = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string[]? Capabilities = null,
    // C11 A6 real-world hello: the game's Crossroads build (BuildIdentity) and its authoritative game data (GameDataIdentity); the host refuses
    // another build ("BuildMismatch") or other data ("DataMismatch") before a seat is taken. Omitted by every other message.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Build = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Data = null);
public sealed record PlayerSession(Guid Id, string Player, string Person,
    // C11 A3: the seat's character when it is not "Live" (SeatState.Character); omitted for a live one.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Character = null);
// A module seat is a separate role. It carries no player, no person ownership and no credential.
public sealed record ModuleSeat(Guid Id, string Module, int Contract, string[] Capabilities, string[] Subjects);
public sealed record Response(int Version, string Kind, Guid RequestId, string Status,
    WorldState? State = null, Receipt? Receipt = null, string? Detail = null, byte[]? Checkpoint = null,
    PlayerSession? Session = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ModuleSeat? Module = null);

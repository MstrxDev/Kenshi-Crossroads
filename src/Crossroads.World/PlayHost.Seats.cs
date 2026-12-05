// Kenshi: Crossroads C11 assignment 3 (continuation): persistent player seats. GPL-3.0-or-later.
// Owner decision of 2026-11-25 (Option 1): the authoritative world never depends on one player character staying alive. Player identity (the
// invitation), seat membership (the seat), character identity (the person) and world identity (the world GUID) are kept apart:
//   - a committed death leaves the seat in place without a living character: it joins, watches and is refused every order (characterless seat);
//   - the world restarts with such a seat, and with every seat characterless;
//   - a death is recognised only from evidence: the host saw the engine kill the character (its medical state), and a committed revision holds it,
//     either as the character's own saved record (dead, in a player platoon, not made by the engine's load) or, once the engine's corpse rule has
//     removed the body and the next save has left the record out (the original game's rule), as the committed seat record below;
//   - a seat whose person is neither a live player character nor such a committed death (no record, a record saved alive but not made, a record in
//     somebody else's platoon, a person held by an NPC, two records, a contradiction with the seat record) is refused at load as before: unexplained
//     identity or persistence damage still fails safe (QualificationRecoveryRequired). Unconsciousness, coma and a knock-out are not deaths: such a
//     character is made by the load and its seat is live.
// Nothing here makes, revives, replaces or moves a character, and no seat ever takes another seat's character.
//
// The committed seat record: one string of the save's camera record (where the identity extension keeps the world's identity), a canonical JSON
// list of the seats whose character's death a committed revision holds: seat, person, name and the revision that first committed the death. The host
// writes it into every candidate before the candidate is encoded, so it is part of the checkpoint digest, the witness check and the read-back like
// everything else a commit captures; the receipt, witness, publication and rollback rules are unchanged.
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Data.Save;
using Meitou.Simulation;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

sealed partial class PlayHost
{
    /// <summary>The seat states (SeatState.Character).</summary>
    internal const string SeatLive = "Live", SeatDead = "Dead", SeatDeceased = "Deceased", SeatMissing = "Missing";
    /// <summary>The camera-record string that holds the committed seat record.</summary>
    public const string SeatRecordKey = "crossroads seats v1";

    /// <summary>One committed death of a seat's character.</summary>
    internal sealed record SeatDeath(string Seat, ulong Person, string Name, long Revision);

    static readonly JsonSerializerOptions SeatJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The committed seat record of a save (empty when it has none). An unreadable one is persistence damage.</summary>
    internal static Dictionary<string, SeatDeath> ReadSeatRecord(SaveGame save)
    {
        if (!save.Camera.Record.Strings.TryGetValue(SeatRecordKey, out var text) || string.IsNullOrEmpty(text)) return new(StringComparer.Ordinal);
        SeatDeath[]? list;
        try { list = JsonSerializer.Deserialize<SeatDeath[]>(text, SeatJson); }
        catch (JsonException e) { throw new QualificationRecoveryRequired("The committed seat record is unreadable: " + e.Message); }
        if (list is null || list.Any(d => d is null || string.IsNullOrEmpty(d.Seat) || d.Person == 0 || d.Revision < 1) || list.Select(d => d.Seat).Distinct().Count() != list.Length)
            throw new QualificationRecoveryRequired("The committed seat record is malformed");
        return list.ToDictionary(d => d.Seat, StringComparer.Ordinal);
    }

    static string SeatRecordText(IEnumerable<SeatDeath> deaths) => JsonSerializer.Serialize(deaths.OrderBy(d => d.Seat, StringComparer.Ordinal).ToArray(), SeatJson);

    static void WriteSeatRecord(SaveGame save, IReadOnlyCollection<SeatDeath> deaths)
    {
        if (deaths.Count == 0) save.Camera.Record.Strings.Remove(SeatRecordKey);
        else save.Camera.Record.Strings[SeatRecordKey] = SeatRecordText(deaths);
    }

    /// <summary>A saved character's medical state read through the game's own reader for a saved character (null when it cannot be read).</summary>
    bool? SavedDead(SaveCharacter c)
    {
        var races = new Dictionary<string, Meitou.Data.Gameplay.Bodies.RaceData?>(StringComparer.Ordinal);
        var parts = new Dictionary<string, Meitou.Data.Gameplay.Bodies.BodyPartTemplate?>(StringComparer.Ordinal);
        var read = SavedCharacters.Read(c, c.Platoon.Name, content.Data, null, races, parts, null);
        return read is null ? null : read.Medical is { Dead: true };
    }

    /// <summary>
    /// What a seat's person is in a world just loaded from the committed checkpoint: a live player character (Live), or a committed death (Deceased),
    /// with the evidence. Anything else is refused (QualificationRecoveryRequired) with the reason: missing save data, a corrupted binding or an
    /// unexplained absence is never taken for a death.
    /// </summary>
    (string Character, string Evidence, string? Name, long Revision) ClassifySeat(string seat, QualificationPerson person, LiveWorld loaded, Dictionary<string, SeatDeath> record)
    {
        string Who() => $"Seat {seat} (person {person.Number})";
        record.TryGetValue(seat, out var death);
        if (death is not null && death.Person != person.Number)
            throw new QualificationRecoveryRequired($"{Who()}: the committed seat record names person {death.Person} for this seat (corrupted binding)");
        var body = loaded.Resolve(person, next: true);
        if (body.Status == "Ambiguous") throw new QualificationRecoveryRequired($"{Who()}: held by more than one body");
        var saved = loaded.Loaded!.Source.Characters.Where(c => SavedPerson(c) == person).ToArray();
        if (saved.Length > 1) throw new QualificationRecoveryRequired($"{Who()}: saved {saved.Length} times");
        if (body.Status == "Resolved")
        {
            var cold = loaded.World.Characters.Cold(body.Id.Slot)!;
            if (!cold.IsPlayer) throw new QualificationRecoveryRequired($"{Who()}: held by a character that is not a player character ({cold.Name}): corrupted binding or a changed owner");
            if (death is not null && !ReplicaBodies.IsDead(cold))
                throw new QualificationRecoveryRequired($"{Who()}: the committed seat record holds its death at revision {death.Revision}, but the world holds it alive");
            // The engine's load never makes a player character that is dead in the save; one that is would be a dead body in the world.
            if (ReplicaBodies.IsDead(cold)) return (SeatDeceased, "dead in the world as loaded", cold.Name, death?.Revision ?? durable.Current.Checkpoint.Revision);
            return (SeatLive, cold.Medical is { Incapacitated: true } ? "a live player character, down (unconscious)" : "a live player character", cold.Name, -1);
        }
        // Not in the world. The engine's load leaves out exactly one kind of player character: one dead in the save.
        if (saved.Length == 1)
        {
            var c = saved[0];
            bool inPlayerPlatoon = loaded.Loaded!.PlayerPlatoons.Any(p => ReferenceEquals(p.Platoon, c.Platoon));
            if (!inPlayerPlatoon) throw new QualificationRecoveryRequired($"{Who()}: saved in platoon '{c.Platoon.Name}', which is not the player's, and not in the world");
            bool? dead = SavedDead(c);
            if (dead is null) throw new QualificationRecoveryRequired($"{Who()}: its saved record cannot be read");
            if (dead == false) throw new QualificationRecoveryRequired($"{Who()}: saved alive but not made by the load (unloaded or unreadable character)");
            bool noted = loaded.Loaded.Notes.Any(n => n.StartsWith(c.Platoon.Name + ": ", StringComparison.Ordinal) && n.Contains(" is dead in the save; not made", StringComparison.Ordinal));
            return (SeatDeceased, $"its saved record is dead (platoon '{c.Platoon.Name}'{(noted ? ", the engine's load noted it and did not make it" : "")})"
                + (death is not null ? $"; the committed seat record holds the death since revision {death.Revision}" : ""), c.Name, death?.Revision ?? durable.Current.Checkpoint.Revision);
        }
        // No body and no record: only a committed seat record can say that this was a death (the engine's corpse rule removed the body and the next
        // save left the record out, as the original game does). Without one this is missing save data or a corrupted binding.
        if (death is not null) return (SeatDeceased, $"the committed seat record holds the death since revision {death.Revision}; the body has since gone (the engine's corpse rule)", death.Name, death.Revision);
        throw new QualificationRecoveryRequired($"{Who()}: not in the world, not in the committed save, and no committed death (missing save data or a corrupted binding)");
    }

    /// <summary>Every seat and its character, for the state sent to players.</summary>
    SeatState[] SeatStates() => [.. seats.Select(s => new SeatState(s.Player, s.Person.ToString(), s.Character, s.Name, s.DeathRevision > 0 ? s.DeathRevision : null))];

    /// <summary>A seat that can act: its character is in the world and has not died.</summary>
    static bool HasLivingCharacter(Seat s) => s.Character == SeatLive;

    /// <summary>
    /// After each tick: a seat's character that has died (the engine's medical state), a dead one whose body has gone, and a live one that has left the
    /// world without dying (an anomaly, refused, never taken for a death). Reads only.
    /// </summary>
    void ObserveSeats()
    {
        var w = live.World; var table = w.Characters; var changed = new List<string>();
        foreach (var s in seats)
        {
            if (s.Character == SeatDeceased && s.DiedTick < 0) continue;   // deceased at the load: nothing in this world can change it
            bool present = ledger.TryFind(s.Person.Number, out int slot) && table.Cold(slot) is { } c0 && c0.QualificationPerson == s.Person;
            var cold = present ? table.Cold(slot)! : null;
            if (present) s.LastAt = table.Previous[slot].Position;
            if (s.Character == SeatLive)
            {
                if (cold is not null && ReplicaBodies.IsDead(cold))
                {
                    s.Character = SeatDead; s.DiedTick = w.Tick; s.Name = cold.Name; changed.Add(s.Player);
                    // The hits the engine resolved on it in the last minute, as evidence of how it died.
                    var hits = recentHits.Where(h => h.Victim == s.Person.Number && h.Tick >= w.Tick - 1800).ToArray();
                    Log(new { kind = "seat-character-died", seat = s.Player, person = s.Person.Number, name = cold.Name, tick = w.Tick, at = Round3(s.LastAt),
                        committed = false, blood = cold.Medical?.Blood, hits = hits.Length, attackers = hits.Select(h => h.Attacker).Distinct().Order(),
                        detail = "the seat keeps its place without a living character; the death becomes durable with the next commit" });
                }
                else if (cold is null)
                {
                    s.Character = SeatMissing; changed.Add(s.Player);
                    Log(new { kind = "seat-character-missing", seat = s.Player, person = s.Person.Number, tick = w.Tick, at = Round3(s.LastAt),
                        detail = "gone from the live world without a death the host saw: its orders are refused and no commit is taken until it is back" });
                }
            }
            else if (s.Character == SeatMissing && cold is not null && !ReplicaBodies.IsDead(cold))
            {
                s.Character = SeatLive; changed.Add(s.Player);
                Log(new { kind = "seat-character-back", seat = s.Player, person = s.Person.Number, tick = w.Tick });
            }
            else if (s.Character is SeatDead or SeatDeceased && cold is null && s.GoneTick < 0)
            {
                s.GoneTick = w.Tick;
                Log(new { kind = "seat-body-gone", seat = s.Player, person = s.Person.Number, tick = w.Tick, diedTick = s.DiedTick, character = s.Character,
                    detail = "the engine removed the body (its corpse rule); the death stays in the committed seat record" });
            }
        }
        if (changed.Count == 0) return;
        Reseat("seat " + string.Join(",", changed));
        BroadcastSeats();
    }

    static float[]? Round3(Vector3? v) => v is { } p ? [MathF.Round(p.X, 1), MathF.Round(p.Y, 1), MathF.Round(p.Z, 1)] : null;

    /// <summary>Every connected player is told when a seat's character changes (unsolicited `seat` message with the state).</summary>
    void BroadcastSeats()
    {
        if (peers.Count == 0) return;
        var state = Snapshot(check: false);
        foreach (var peer in peers)
        {
            var mine = seats.FirstOrDefault(s => ReferenceEquals(s.Peer, peer));
            peer.Send(new(Wire.Version, PlayWire.SeatKind, Guid.Empty, mine?.Character ?? SeatLive, state, Detail: SeatDetail(mine)));
        }
    }

    /// <summary>What a seat's player is told about its character in plain words.</summary>
    static string? SeatDetail(Seat? s) => s?.Character switch
    {
        SeatDead => $"Your character {s.Name} has died. This seat stays yours without a living character: you can watch; orders are refused.",
        SeatDeceased => $"Your character {s.Name} is dead (committed at revision {s.DeathRevision}). This seat stays yours without a living character: you can watch; orders are refused.",
        SeatMissing => "Your character is not in the world; orders are refused until the host finds it again.",
        _ => null,
    };

    /// <summary>The refusal of an order from a seat that has no living character, or null when the seat can act.</summary>
    Response? RefuseCharacterless(Peer peer, Request request)
    {
        var seat = seats.FirstOrDefault(s => ReferenceEquals(s.Peer, peer));
        if (seat is null || HasLivingCharacter(seat)) return null;
        string status = seat.Character == SeatMissing ? "CharacterMissing" : "Deceased";
        Log(new { kind = "seat-order-refused", seat = seat.Player, request = request.Kind, status, character = seat.Character, tick = live.World.Tick });
        return new(Wire.Version, "result", request.RequestId, status, Snapshot(), Detail: SeatDetail(seat));
    }

    /// <summary>
    /// Before a capture is encoded: the committed seat record for the candidate at <paramref name="revision"/>. A seat whose character died in this
    /// execution must be saved dead, or gone after the host saw the death; a deceased seat's character must not be saved alive; a missing one stops the
    /// commit (the world rolls back to the last revision in which it was there).
    /// </summary>
    List<SeatDeath> SeatRecordFor(SaveGame save, long revision)
    {
        var deaths = new List<SeatDeath>();
        foreach (var s in seats)
        {
            Require(s.Character != SeatMissing, $"Seat {s.Player}'s character left the live world without a death the host saw");
            if (s.Character == SeatLive) continue;
            var saved = save.Characters.Where(c => SavedPerson(c) == s.Person).ToArray();
            Require(saved.Length <= 1, $"Seat {s.Player}'s character is saved more than once");
            if (saved.Length == 1) Require(SavedDead(saved[0]) == true, $"Seat {s.Player}'s character is dead in the world but saved alive");
            else Require(s.Character == SeatDeceased || s.GoneTick >= 0, $"Seat {s.Player}'s character died but is missing from the capture with no observed removal");
            deaths.Add(new(s.Player, s.Person.Number, s.Name ?? saved.FirstOrDefault()?.Name ?? "", s.Character == SeatDeceased ? s.DeathRevision : revision));
        }
        return deaths;
    }

    /// <summary>After a commit was published: a seat whose character died in this execution now has a committed death. True when one did.</summary>
    bool SeatsCommitted(long revision)
    {
        bool any = false;
        foreach (var s in seats.Where(s => s.Character == SeatDead))
        {
            s.Character = SeatDeceased; s.DeathRevision = revision; any = true;
            Log(new { kind = "seat-deceased", seat = s.Player, person = s.Person.Number, name = s.Name, revision, diedTick = s.DiedTick, bodyGone = s.GoneTick >= 0,
                detail = "the committed revision holds the death; the seat stays without a living character" });
        }
        return any;
    }

    /// <summary>The engine's hits of the last minute (victim, attacker, tick), for the evidence of a seat's death.</summary>
    readonly List<(ulong Victim, ulong Attacker, long Tick)> recentHits = [];
    void KeepHit(ulong victim, ulong attacker, long tick)
    {
        if (victim == 0) return;
        recentHits.Add((victim, attacker, tick));
        if (recentHits.Count > 4096) recentHits.RemoveRange(0, 2048);
    }
}

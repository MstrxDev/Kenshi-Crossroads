// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later. Compiled into the headless host, the headless replica and the Meitou client.
// The engine side of lifecycle replication (docs/c11-npc-lifecycle.md), on the pinned v0.17.2 engine and its own save format:
//   host     Describe: one live person written as the game writes a character into a save (SaveCapture's own character writer, the person
//            key included by the identity extension), as a one-character platoon file;
//   replica  Make: that file read back and made in the world by the game's own load path for a saved character (SavedCharacters.Read and
//            Make, which also restore the person key); Kill: the engine's own death function (MedicalState.Kill, as the dev console's kill);
//            Remove: the table's own removal, as the engine removes a corpse.
// A replica never allocates a person number here: the key comes from the host's description, and a made body whose key is not the described
// one is removed again and reported.
using System.Numerics;
using System.Reflection;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Save;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

static class ReplicaBodies
{
    // The last tick's buffer (CharacterTable._previous; the two buffers swap every tick, so it is read each time). Written only outside a tick, where
    // the engine itself writes both (CharacterTable.Spawn).
    static readonly FieldInfo PreviousField = typeof(CharacterTable).GetField("_previous", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("CharacterTable._previous not found at this pin");
    public static void SetPrevious(CharacterTable table, int slot, in CharacterHot hot) => ((CharacterHot[])PreviousField.GetValue(table)!)[slot] = hot;

    /// <summary>Whether a character is dead: the medical state says so, or its body has started to lie (the engine marks both).</summary>
    public static bool IsDead(CharacterCold cold) => cold.DiedTick >= 0 || cold.Medical is { Dead: true };

    /// <summary>The keyed bodies of <paramref name="world"/>: every live slot whose person key belongs to <paramref name="worldId"/>.</summary>
    public static List<ReplicaBody> Bodies(World world, Guid worldId, bool next = false)
    {
        var table = world.Characters; var hot = next ? table.Next : table.Previous;
        var list = new List<ReplicaBody>();
        for (int s = 0; s < table.HighWater; s++)
            if (hot[s].Alive && table.Cold(s) is { QualificationPerson: { } p } cold && p.World == worldId)
                list.Add(new(p.Number, s, hot[s].Generation, hot[s].Position, IsDead(cold), cold.IsPlayer));
        return list;
    }

    #region Host

    // SaveCapture's own character writer (private at this pin). Looked up on first use, so a replica, which never describes, never needs it.
    static MethodInfo? writeCharacter;
    static MethodInfo WriteCharacter => writeCharacter ??= typeof(SaveCapture).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
        .SingleOrDefault(m => m.Name == "WriteCharacter" && m.GetParameters() is { Length: 13 } p && p[9].ParameterType == typeof(CharacterId) && m.ReturnType == typeof(SaveCharacter))
        ?? throw new InvalidOperationException("SaveCapture.WriteCharacter(..., CharacterId, ...) not found at this pin");
    static readonly IReadOnlyDictionary<string, FcsRecord> NoBuildings = new Dictionary<string, FcsRecord>();

    /// <summary>Start-up self-check of the host side: the character writer is where this code expects it.</summary>
    public static void CheckHost() => _ = WriteCharacter;
    /// <summary>Start-up self-check of the replica side: the allocator watermark and the table's last-tick buffer are where this code expects them.</summary>
    public static void CheckReplica() { _ = Watermark; _ = PreviousField; }

    /// <summary>
    /// The person in <paramref name="slot"/> as a one-character platoon file of the game's own save format. Host only, between ticks (the last
    /// tick's state is the one written).
    /// </summary>
    public static PersonDescription Describe(World world, PopulationData data, SaveClock clock, Guid execution, int slot, Dictionary<string, RaceData?> races)
    {
        var table = world.Characters;
        var cold = table.Cold(slot) ?? throw new ArgumentException("No character in that slot");
        if (cold.QualificationPerson is not { } person) throw new ArgumentException("The character has no person key");
        var hot = table.Previous[slot];
        var id = new CharacterId(slot, hot.Generation);
        var faction = cold.Faction >= 0 && cold.Faction < data.Factions.Count ? data.Factions[cold.Faction] : null;
        var squad = cold.SquadId >= 0 ? world.Squads.Find(cold.SquadId) : null;
        string platoonName = cold.Save?.PlatoonName is { Length: > 0 } saved ? saved : squad?.SaveName ?? $"crossroads-squad-{cold.SquadId}";
        var builder = new SaveBuilder();
        var platoon = builder.AddPlatoon(platoonName, faction?.Name ?? "", faction?.Id ?? "", squad?.TemplateId ?? "", hot.Position);
        WriteCharacter.Invoke(null, [builder, world, data, new SaveCaptureOptions(), clock, NoBuildings, races, platoon, null, id, faction?.Id ?? "", squad?.Leader == id, false]);
        return new(execution, world.Tick, person.Number, world.QualificationNext, cold.SquadId, cold.Faction, IsDead(cold) ? Lifecycle.Dead : Lifecycle.Alive, platoonName, platoon.File!.ToBytes());
    }

    #endregion

    #region Replica

    // The identity extension's allocator watermark (World.qualificationNext). The engine reads a saved person key only below it.
    static readonly FieldInfo Watermark = typeof(World).GetField("qualificationNext", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("World.qualificationNext not found: the identity extension is not in this build");

    /// <summary>
    /// The replica's world takes the host's allocator watermark, so that the engine accepts the person keys the host has issued since this replica's
    /// checkpoint. Never lowered. A replica allocates no number of its own (its template squads are made empty, ReplicaGate.BeforeSpawnSquad).
    /// </summary>
    public static bool AcceptWatermark(World world, ulong hostNext)
    {
        if (world.QualificationWorld is null || hostNext <= world.QualificationNext) return false;
        Watermark.SetValue(world, hostNext);
        return true;
    }

    /// <summary>The squads a replica makes for the bodies it is given, one per host squad, so that the game's interface finds a squad for each.</summary>
    public sealed class Squads
    {
        readonly Dictionary<int, int> local = [];   // host squad -> replica squad
        public void Clear() => local.Clear();

        public Squad For(World world, PersonDescription d, Vector3 at)
        {
            if (local.TryGetValue(d.Squad, out int id) && world.Squads.Find(id) is { } existing) return existing;
            var squad = new Squad { Id = world.Squads.NextId(), TemplateId = "", Name = d.PlatoonName, Faction = d.Faction, Position = at, HomeCentre = new(at.X, at.Z) };
            world.Squads.Add(squad);
            local[d.Squad] = squad.Id;
            return squad;
        }
    }

    /// <summary>
    /// Makes the described person in the world at the frame's place and facing, through the game's own load path for a saved character. Serial
    /// phases or outside a tick. Returns the body, or null with the reason in <paramref name="refusal"/>.
    /// </summary>
    public static CharacterId? Make(World world, PopulationData data, CharacterAssembly assembly, Guid worldId, PersonDescription d, FramePerson at, Squads squads,
        Dictionary<string, RaceData?> races, Dictionary<string, BodyPartTemplate?> parts, List<string> notes, out string? refusal)
    {
        refusal = null;
        var context = world.Saved;
        if (context is null) { refusal = "the world was not loaded from a save"; return null; }
        AcceptWatermark(world, d.Watermark);
        var file = SaveFile.Read(d.Platoon);
        var platoon = new SavePlatoon(new FcsRecord { Type = (int)FcsRecordType.Platoon, Name = d.PlatoonName, StringId = d.PlatoonName }, file);
        SaveGame.BuildCharacters(platoon);
        if (platoon.Characters is not [var sc]) { refusal = $"the description holds {platoon.Characters.Count} characters"; return null; }
        if (world.ReadQualificationPerson(sc.GameState) is not { } key || key != new QualificationPerson(worldId, d.Number)) { refusal = "the description's person key is not the described person"; return null; }
        var made = SavedCharacters.Read(sc, d.PlatoonName, data, context.Appearances, races, parts, notes.Add);
        if (made is null) { refusal = "the game data lacks the character's record"; return null; }
        var squad = squads.For(world, d, at.Position);
        var id = SavedCharacters.Make(world, made, d.PlatoonName, squad, d.Faction, context.PlayerFaction, false, at.Position, at.Yaw, CharacterTask.Idle, SpeedMode.Walk,
            data, assembly, context, null, notes);
        var cold = world.Characters.Cold(id.Slot);
        if (cold?.QualificationPerson != key)
        {
            world.Characters.Remove(id);
            refusal = "the made body does not carry the described person key";
            return null;
        }
        squad.Members.Add(id);
        if (squad.Leader.IsNone) squad.Leader = id;
        ref var hot = ref world.Characters.Next[id.Slot];
        hot.Position = at.Position; hot.Yaw = at.Yaw; hot.Velocity = at.Velocity; hot.Goal = at.Goal; hot.Task = at.Task; hot.Mode = at.Mode;
        if (world.Characters.Phase == TablePhase.Outside) SetPrevious(world.Characters, id.Slot, hot);
        return id;
    }

    /// <summary>The engine's own death function on the replica's body (the dev console's kill): dead, stopped. Nothing for a body already dead.</summary>
    public static bool Kill(World world, int slot)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { Medical: { } medical } cold) return false;
        var deaths = new List<MedicalEvent>();
        medical.Kill(deaths);
        if (cold.DiedTick < 0) cold.DiedTick = world.Tick;
        MovementSystem.Stop(table, slot);
        table.Next[slot].Velocity = Vector3.Zero;
        if (table.Phase == TablePhase.Outside) SetPrevious(table, slot, table.Next[slot]);
        return true;
    }

    /// <summary>The body leaves the replica's world, as the engine removes a corpse (its unique binding released first).</summary>
    public static bool Remove(World world, ReplicaBody body)
    {
        var id = new CharacterId(body.Slot, body.Generation);
        if (!world.Characters.TryResolveNext(id, out _)) return false;
        world.Uniques.Left(id);
        return world.Characters.Remove(id);
    }

    #endregion
}

// Kenshi: Crossroads C11 assignment 3. GPL-3.0-or-later. Compiled into the headless host, the headless replica and the Meitou client.
// The engine side of real-world co-op play (docs/c11-coop-combat.md), on the pinned engine and its own save format:
//   host     Fighter: what the engine's combat system holds for a person's animation (CombatSystem.StateOf: the technique playing and its start,
//            the last hit, the hit reaction, the stun) and the cold state the animation system reads (in combat, running in, drawn weapon, get-up
//            and stagger holds, kneeling at a treatment). Ground: the loose items of the interest.
//   replica  ApplyFighter: that state written where the replica world's own animation system reads it (the combat system's state arrays, which
//            its gated phases never change, and the same cold fields), on the replica's tick line. ApplyBody: a person's medical state and
//            inventory read back through the game's own load path for a saved character (SavedCharacters.Read, SavedKit.ToInventory) onto the
//            existing body, then the engine's own equipment refresh (CharacterAssembly.RefreshEquipment: fighter, drawn weapon, worn look).
//            ReconcileGround: the replica world's loose items made equal to the host's list through the engine's own item factory.
// A replica decides nothing here: it presents what the host computed.
using System.Numerics;
using System.Reflection;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Save;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

static class CoopBodies
{
    /// <summary>How long a hit stays in a fighter's presentation after it landed (host ticks): the hit reaction clips are shorter.</summary>
    public const int HitShown = 150;

    #region Host

    /// <summary>
    /// The combat presentation of the person in <paramref name="slot"/> at the world's last finished tick, or null when it shows nothing of a fight
    /// (not in combat, no technique, no recent hit, no stun, get-up, stagger or treatment).
    /// </summary>
    public static FighterState? Fighter(World world, CombatSystem combat, AnimationSystem? animation, int slot, Func<int, int, ulong> personOf)
    {
        var table = world.Characters; var hot = table.Previous[slot];
        if (table.Cold(slot) is not { QualificationPerson: { } person } cold) return null;
        var id = new CharacterId(slot, hot.Generation);
        var s = combat.StateOf(id);
        long now = world.Tick;
        bool attacking = s.AttackTech >= 0 && s.AttackTicks > 0 && now - s.AttackStart <= s.AttackTicks;
        bool reacting = s.ReactTech >= 0 && s.ReactTicks > 0 && now - s.ReactStart <= s.ReactTicks;
        bool hit = s.HitTick >= 0 && now - s.HitTick <= HitShown;
        bool stumbling = s.StumbleClip >= 0 && now - s.StumbleStart <= HitShown;
        long stun = s.StunUntil - now, up = cold.GettingUpUntil - now, staggered = cold.StaggeredUntil - now;
        if (!cold.InCombat && !attacking && !reacting && !hit && !stumbling && stun <= 0 && up <= 0 && staggered <= 0 && !cold.TreatKneels && cold.DrawnWeapon == WeaponKinds.None)
            return null;
        var flags = (cold.InCombat ? FighterFlags.InCombat : 0) | (cold.CombatRunning ? FighterFlags.CombatRunning : 0) | (s.Down ? FighterFlags.Down : 0)
            | (s.Crawl ? FighterFlags.Crawl : 0) | (s.HitHeavy ? FighterFlags.HitHeavy : 0) | (s.HitBehind ? FighterFlags.HitBehind : 0) | (cold.TreatKneels ? FighterFlags.TreatKneels : 0);
        ulong target = s.TargetSlot >= 0 ? personOf(s.TargetSlot, s.TargetGeneration) : 0;
        string Technique(int index) => index >= 0 && index < combat.Techniques.Count ? combat.Techniques[index].StringId : "";
        string clip = stumbling && animation is not null && s.StumbleClip < animation.Library.Definitions.Count ? animation.Library.Definitions[s.StumbleClip].Name : "";
        return new FighterState(person.Number, flags, (ushort)cold.DrawnWeapon, target,
            attacking ? Technique(s.AttackTech) : "", attacking ? FighterState.Clamp(now - s.AttackStart) : (short)-1, attacking ? FighterState.Clamp(s.AttackTicks) : (short)0,
            reacting ? Technique(s.ReactTech) : "", reacting ? FighterState.Clamp(now - s.ReactStart) : (short)-1, reacting ? FighterState.Clamp(s.ReactTicks) : (short)0,
            hit ? FighterState.Clamp(now - s.HitTick) : (short)-1, (sbyte)Math.Clamp(s.HitPart, -1, 127),
            clip, clip.Length > 0 ? FighterState.Clamp(now - s.StumbleStart) : (short)-1,
            FighterState.Clamp(Math.Max(0, stun)), FighterState.Clamp(Math.Max(0, up)), FighterState.Clamp(Math.Max(0, staggered)));
    }

    /// <summary>The loose items within the interest, as the host's world holds them.</summary>
    public static List<GroundEntry> Ground(World world, Func<Vector3, bool> inside)
    {
        var list = new List<GroundEntry>();
        foreach (var g in world.GroundItems.All)
            if (inside(g.Position)) list.Add(new(g.Id, g.Item.Record, g.Item.Quantity, g.Item.Quality, g.Item.MaterialId, g.Position, g.Rotation));
        return list;
    }

    #endregion

    #region Replica

    static readonly FieldInfo ReadSlots = typeof(CombatSystem).GetField("_read", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("CombatSystem._read not found at this pin");
    static readonly FieldInfo WriteSlots = typeof(CombatSystem).GetField("_write", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("CombatSystem._write not found at this pin");

    /// <summary>Start-up self-check of the replica side: the combat state arrays are where this code expects them.</summary>
    public static void CheckReplica() { _ = ReadSlots; _ = WriteSlots; }

    /// <summary>The replica's own technique and clip indices, by the host's names (the two engines read the same game data).</summary>
    public sealed class Names(CombatSystem? combat, AnimationSystem? animation)
    {
        readonly Dictionary<string, int> techniques = combat is null ? [] : combat.Techniques.Select((t, i) => (t.StringId, i)).GroupBy(x => x.StringId).ToDictionary(g => g.Key, g => g.First().i);
        readonly Dictionary<string, int> clips = animation is null ? [] : animation.Library.Definitions.Select((d, i) => (d.Name, i)).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First().i);
        public long Unknown;
        public int Technique(string id) { if (id.Length == 0) return -1; if (techniques.TryGetValue(id, out int i)) return i; Unknown++; return -1; }
        public int Clip(string name) { if (name.Length == 0) return -1; if (clips.TryGetValue(name, out int i)) return i; Unknown++; return -1; }
    }

    static CombatSlot[] Slots(CombatSystem combat, FieldInfo field, int size)
    {
        var slots = (CombatSlot[])field.GetValue(combat)!;
        if (slots.Length >= size) return slots;
        int had = slots.Length;
        Array.Resize(ref slots, size + 64);
        for (int i = had; i < slots.Length; i++) slots[i] = CombatSlot.Fresh(-1);
        field.SetValue(combat, slots);
        return slots;
    }

    /// <summary>
    /// Writes the host's combat presentation of a person onto its body in <paramref name="slot"/>, on the replica's tick line (<paramref name="tick"/>
    /// shows the frame's host tick). <paramref name="f"/> null: the person shows nothing of a fight (any earlier state is cleared).
    /// </summary>
    public static void ApplyFighter(World world, CombatSystem? combat, Names names, int slot, FighterState? f, long tick, (int Slot, int Generation) target)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { } cold) return;
        int generation = table.Next[slot].Generation;
        if (f is not { } s)
        {
            cold.InCombat = false; cold.CombatRunning = false; cold.TreatKneels = false;
            if (cold.DrawnWeapon != WeaponKinds.None) cold.DrawnWeapon = WeaponKinds.None;
            if (combat is not null)
                foreach (var field in new[] { ReadSlots, WriteSlots })
                {
                    var slots = Slots(combat, field, table.HighWater);
                    slots[slot] = CombatSlot.Fresh(generation);
                }
            return;
        }
        cold.InCombat = s.Flags.HasFlag(FighterFlags.InCombat);
        cold.CombatRunning = s.Flags.HasFlag(FighterFlags.CombatRunning);
        cold.TreatKneels = s.Flags.HasFlag(FighterFlags.TreatKneels);
        cold.DrawnWeapon = (WeaponKinds)s.Drawn;
        cold.GettingUpUntil = s.GettingUpLeft > 0 ? tick + s.GettingUpLeft : 0;
        cold.StaggeredUntil = s.StaggeredLeft > 0 ? tick + s.StaggeredLeft : 0;
        if (combat is null) return;
        var c = CombatSlot.Fresh(generation);
        c.TargetSlot = target.Slot; c.TargetGeneration = target.Generation;
        c.Down = s.Flags.HasFlag(FighterFlags.Down); c.Crawl = s.Flags.HasFlag(FighterFlags.Crawl);
        int attack = names.Technique(s.Attack);
        if (attack >= 0 && s.AttackTicks > 0) { c.AttackTech = attack; c.AttackStart = (int)(tick - s.AttackAge); c.AttackTicks = s.AttackTicks; c.AttackEnd = c.AttackStart + s.AttackTicks; }
        int react = names.Technique(s.React);
        if (react >= 0 && s.ReactTicks > 0) { c.ReactTech = react; c.ReactStart = (int)(tick - s.ReactAge); c.ReactTicks = s.ReactTicks; }
        if (s.HitAge >= 0) { c.HitTick = (int)(tick - s.HitAge); c.HitPart = s.HitPart; c.HitHeavy = s.Flags.HasFlag(FighterFlags.HitHeavy); c.HitBehind = s.Flags.HasFlag(FighterFlags.HitBehind); }
        int clip = names.Clip(s.Stumble);
        if (clip >= 0 && s.StumbleAge >= 0) { c.StumbleClip = clip; c.StumbleStart = (int)(tick - s.StumbleAge); }
        if (s.StunLeft > 0) c.StunUntil = (int)(tick + s.StunLeft);
        foreach (var field in new[] { ReadSlots, WriteSlots })
        {
            var slots = Slots(combat, field, table.HighWater);
            slots[slot] = c;
        }
    }

    /// <summary>
    /// The host's body state of a person onto its existing body here: the medical state and the inventory as the game's own load path reads them
    /// from the person's save record, then the engine's equipment refresh. False (with the reason) when the state does not belong to the body.
    /// </summary>
    public static bool ApplyBody(World world, PopulationData data, CharacterAssembly assembly, Guid worldId, int slot, BodyState state,
        Dictionary<string, RaceData?> races, Dictionary<string, BodyPartTemplate?> parts, List<string> notes, out string? refusal)
    {
        refusal = null;
        var d = state.Person;
        if (world.Characters.Cold(slot) is not { } cold || cold.QualificationPerson != new QualificationPerson(worldId, d.Number)) { refusal = "the body is not the described person"; return false; }
        var file = SaveFile.Read(d.Platoon);
        var platoon = new SavePlatoon(new Meitou.Data.Fcs.FcsRecord { Type = (int)Meitou.Data.Fcs.FcsRecordType.Platoon, Name = d.PlatoonName, StringId = d.PlatoonName }, file);
        SaveGame.BuildCharacters(platoon);
        if (platoon.Characters is not [var sc]) { refusal = $"the state holds {platoon.Characters.Count} characters"; return false; }
        if (world.ReadQualificationPerson(sc.GameState) is not { } key || key != new QualificationPerson(worldId, d.Number)) { refusal = "the state's person key is not the described person"; return false; }
        var read = SavedCharacters.Read(sc, d.PlatoonName, data, null, races, parts, notes.Add);
        if (read is null) { refusal = "the game data lacks the character's record"; return false; }
        if (read.Medical is { } medical) cold.Medical = medical;
        if (sc.Inventory is not null && read.Race is { } race)
        {
            cold.Inventory = SavedKit.ToInventory(read.Items, data.Items, notes, read.Record, race.StringId);
            assembly.RefreshEquipment(cold);
        }
        return true;
    }

    /// <summary>
    /// The replica world's loose items made equal to the host's list: within the interest (less <paramref name="margin"/>) an item the list does
    /// not hold is taken away, and every listed item that no item here matches is made by the engine's own item factory and laid where the host's
    /// lies. Returns how many were taken and made.
    /// </summary>
    public static (int Taken, int Made, int Refused) ReconcileGround(World world, PopulationData data, GroundList list, Func<Vector3, float, bool> inside, float margin)
    {
        var wanted = new Dictionary<string, List<GroundEntry>>(StringComparer.Ordinal);
        foreach (var e in list.Items) { string k = GroundList.Key(e); if (!wanted.TryGetValue(k, out var l)) wanted[k] = l = []; l.Add(e); }
        int taken = 0, made = 0, refused = 0;
        foreach (var g in world.GroundItems.All.ToArray())
        {
            var entry = new GroundEntry(g.Id, g.Item.Record, g.Item.Quantity, g.Item.Quality, g.Item.MaterialId, g.Position, g.Rotation);
            if (wanted.TryGetValue(GroundList.Key(entry), out var same) && same.Count > 0) { same.RemoveAt(same.Count - 1); continue; }
            if (!inside(g.Position, margin)) continue;
            if (world.GroundItems.Take(g.Id) is not null) taken++;
        }
        foreach (var e in wanted.Values.SelectMany(l => l))
        {
            if (data.Items.Create(e.Record, e.Quantity, e.Quality) is not { } item) { refused++; continue; }
            item.Quality = e.Quality; item.MaterialId = e.Material;
            world.GroundItems.Load(item, e.Position, e.Rotation);
            made++;
        }
        return (taken, made, refused);
    }

    /// <summary>The loose items of a world within an interest, as entries (a replica's own, for its digest).</summary>
    public static GroundEntry[] GroundOf(World world, Func<Vector3, bool> inside) =>
        [.. world.GroundItems.All.Where(g => inside(g.Position)).Select(g => new GroundEntry(g.Id, g.Item.Record, g.Item.Quantity, g.Item.Quality, g.Item.MaterialId, g.Position, g.Rotation))];

    #endregion
}

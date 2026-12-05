// Kenshi: Crossroads C11, NL7 correction. GPL-3.0-or-later.
// The engine's save capture of a saved NPC whose corpse leaves the world between two saves, without a Kenshi world: the pinned upstream's own
// synthetic test town (tests/Meitou.Tests/Simulation/SyntheticTown.cs at the pin, compiled in unchanged) is saved, loaded, and its saved platoons
// are made. Then three of their members are killed:
//   X: its corpse is removed by the engine's own corpse rule (BodySystem, 12 game hours after the death, unaccelerated);
//   Z: control arm. Its corpse is removed with the two calls of the uncorrected corpse rule (Uniques.Left, then the table's Remove), without
//      the correction's SavedPopulation.Destroyed. This is how the engine removed every corpse before src/Crossroads.Replica/Engine/
//      corpse-removal-v0.17.2.diff;
//   Y: killed late, so its corpse is still in the world at the save.
// Then the world is saved, the save is loaded into new worlds (restart), the town is unloaded and loaded again (storage and return), and the
// first save is loaded again (what a failed commit restores). Identity here is the save's own character handle (platoon and slot): the synthetic
// world has no Crossroads person keys. The checks use only public engine calls, so this file also compiles against the uncorrected engine for an
// A/B run (docs/c11-npc-lifecycle.md section 6).
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Save;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using Meitou.Tests.Simulation;
using System.Numerics;
using SimWorld = Meitou.Simulation.World;

namespace Crossroads.Play.Tests;

static class SaveCaptureChecks
{
    /// <summary>A saved character: its platoon and slot (the handle's <c>I</c>), its whole handle, and its name.</summary>
    readonly record struct Key(string Platoon, int Slot, Hand Handle, string Name)
    {
        public override string ToString() => $"{Name} ({Platoon} slot {Slot})";
    }

    static SimWorld NewWorld(PopulationData data)
    {
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var systems = SyntheticTown.Standard(data, walk, StandardParts.Population | StandardParts.Player | StandardParts.Movement | StandardParts.Body,
            new PopulationSettings { CheckEveryTicks = 1, UnloadGraceSeconds = 10 });
        return new SimWorld(new WorldSettings { Seed = 11, Threads = 1, PublishSnapshots = false }, walk, systems.Systems);
    }

    static void Dispose(SimWorld world)
    {
        world.Dispose();
        foreach (var s in world.Systems) (s as IDisposable)?.Dispose();
    }

    static SaveGame RoundTrip(SaveGame save, string root)
    {
        string folder = Path.Combine(root, Guid.NewGuid().ToString("N")[..8], QuickSave.Name);
        save.Write(folder);
        return SaveGame.Load(folder);
    }

    /// <summary>Focus on the town and let the population make what the save holds there.</summary>
    static void Make(SimWorld w)
    {
        w.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = w.Tick });
        for (int i = 0; i < 20 && !w.PreparePopulation(SyntheticTown.Centre); i++) { }
        w.RunTicks(10);
    }

    static bool Dead(CharacterCold c) => c.DiedTick >= 0 || c.Medical is { Dead: true };
    static bool DeadIn(SaveCharacter c) => c.Medical?.Bools.GetValueOrDefault("dead") == true;
    static Key KeyOf(SavedPlatoon p, SavedMember m) => new(p.Name, m.Slot, m.Source.Handle, m.Source.Name);

    /// <summary>The character of the save at <paramref name="k"/>'s platoon and slot (null: not in the file).</summary>
    static SaveCharacter? Find(SaveGame s, Key k) => s.Platoons.FirstOrDefault(p => p.Name == k.Platoon)?.Characters.FirstOrDefault(c => c.Handle.I == k.Slot);

    /// <summary>The characters in the world made from a saved character, by its platoon and slot.</summary>
    static Dictionary<(string, int), List<CharacterCold>> InWorld(SimWorld w)
    {
        var made = new Dictionary<(string, int), List<CharacterCold>>();
        for (int s = 0; s < w.Characters.HighWater; s++)
        {
            if (!w.Characters.Previous[s].Alive || w.Characters.Cold(s) is not { Save: { } link } cold) continue;
            if (!made.TryGetValue((link.PlatoonName, link.Slot), out var list)) made[(link.PlatoonName, link.Slot)] = list = [];
            list.Add(cold);
        }
        return made;
    }

    /// <summary>The members of the save's NPC platoons whose characters are in the world and alive, in platoon and slot order.</summary>
    static List<(SavedPlatoon P, SavedMember M)> Living(SimWorld w) =>
        [.. w.Saved!.Platoons.SelectMany(p => p.Members.Select(m => (P: p, M: m)))
            .Where(x => !x.M.Live.IsNone && w.Characters.IsAlive(x.M.Live) && w.Characters.Cold(x.M.Live.Slot) is { } c && !Dead(c))
            .OrderBy(x => x.P.Name, StringComparer.Ordinal).ThenBy(x => x.M.Slot)];

    public static void Run(Action<string, bool, string> check)
    {
        var data = SyntheticTown.Data(SyntheticTown.Database(anatomy: true));
        string root = Path.Combine(Path.GetTempPath(), "crossroads-sc", Guid.NewGuid().ToString("N")[..8]);
        var worlds = new List<SimWorld>();
        SimWorld New() { var w = NewWorld(data); worlds.Add(w); return w; }
        try
        {
            // ---- the checkpoint: the town made and saved (its squads become the save's NPC platoons) ----
            var a = New();
            a.Systems.OfType<PopulationSystem>().Single().StartPlayer(a, NewGameStart.From(data.Db.Find("40-t")!));
            a.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = 0 });
            a.RunTicks(40);
            var s0 = RoundTrip(SaveCapture.Capture(a, data, new SaveClock(3, 7, 45), null), root);

            // ---- loaded, its saved platoons made ----
            var b = New();
            var loadedB = SaveLoader.Load(b, s0, data);
            Make(b);
            var living = Living(b);
            bool linked = living.All(x => b.Characters.Cold(x.M.Live.Slot)!.Save is { } l && l.PlatoonName == x.P.Name && l.Slot == x.M.Slot);
            // Three guards, none leading its squad (a leader's death passes the lead on, which is not what these checks are about).
            var picks = living.Where(x => data.Db.Find(x.M.Source.RecordId) is { Type: FcsRecordType.Character }
                && b.Squads.Find(b.Characters.Cold(x.M.Live.Slot)!.SquadId)?.Leader != x.M.Live).Take(3).ToList();
            check("SC1 saved platoons made from the save", linked && picks.Count == 3 && Find(s0, KeyOf(picks[0].P, picks[0].M)) is { } x0 && !DeadIn(x0),
                $"{b.Saved!.Platoons.Count} saved platoons, {living.Count} living members made from their saved characters, each linked to its platoon and slot; "
                + $"picked {string.Join(", ", picks.Select(p => KeyOf(p.P, p.M)))}");
            if (picks.Count < 3) return;
            var (x, z, y) = (KeyOf(picks[0].P, picks[0].M), KeyOf(picks[1].P, picks[1].M), KeyOf(picks[2].P, picks[2].M));
            var (xMember, xId, zId, yId) = (picks[0].M, picks[0].M.Live, picks[1].M.Live, picks[2].M.Live);

            // ---- X and Z die after the checkpoint; their platoons stay in the world ----
            b.Commands.Enqueue(new DebugKill([xId, zId]) { Tick = b.Tick });
            for (int i = 0; i < 60 && !(b.Characters.Cold(xId.Slot) is { DiedTick: >= 0 } && b.Characters.Cold(zId.Slot) is { DiedTick: >= 0 }); i++) b.RunTick();
            long diedX = b.Characters.Cold(xId.Slot)?.DiedTick ?? -1;
            bool zDead = b.Characters.Cold(zId.Slot) is { } zc && Dead(zc);

            // Z, control arm: the uncorrected corpse rule's two calls, between ticks (where the host's test command makes them).
            if (zDead) { b.Uniques.Left(zId); b.Characters.Remove(zId); }

            // X: the engine's own corpse rule, unaccelerated (BodySystem.SlowWorld: Uniques.Left, the correction's Destroyed, Remove).
            long corpseTicks = BodySystem.CorpseTicksOf(b), started = b.Tick;
            while (b.Characters.IsAlive(xId) && b.Tick - started < corpseTicks + 600) b.RunTicks(200);
            bool xGone = !b.Characters.IsAlive(xId);
            check("SC2 the engine's corpse rule removed X's corpse; Z's was removed the uncorrected way",
                diedX >= 0 && zDead && xGone && !b.Characters.IsAlive(zId) && b.Platoons.Find(picks[0].P.PlatoonId) is { State: PlatoonState.Loaded },
                $"X = {x} died at tick {diedX}; its corpse left the world by tick {b.Tick} ({b.Tick - diedX} ticks after the death, the rule's limit is {corpseTicks}), "
                + $"its platoon still in the world; saved member marked gone: {xMember.Gone}. Z = {z}: corpse removed by the control arm");

            // ---- Y dies now: its corpse is still in the world at the save ----
            b.Commands.Enqueue(new DebugKill([yId]) { Tick = b.Tick });
            b.RunTicks(30);
            bool yCorpse = b.Characters.IsAlive(yId) && Dead(b.Characters.Cold(yId.Slot)!);
            var expected = Living(b).Select(m => KeyOf(m.P, m.M)).ToList();

            // ---- the next save ----
            var s1 = RoundTrip(SaveCapture.Capture(b, data, loadedB.Clock, loadedB), root);
            var s1x = Find(s1, x);
            check("SC3 a corpse removed by the engine's rule is absent from the next save", s1x is null && !s1.Characters.Any(c => c.Handle == x.Handle),
                s1x is null ? $"{x} is not in its platoon's file, and no character of the save has its handle"
                    : $"{x} is still in its platoon's file, {(DeadIn(s1x) ? "dead" : "alive (dead false)")}: the defect of docs/c11-npc-lifecycle.md section 6");
            var s1z = Find(s1, z);
            check("SC4 control arm: a corpse removed without the correction's call is written back alive", s1z is not null && !DeadIn(s1z),
                s1z is null ? $"{z} is not in the file" : $"{z} is in its platoon's file, {(DeadIn(s1z) ? "dead" : "alive")}, as the uncorrected engine wrote every such corpse: the check can see the defect");
            var s1y = Find(s1, y);
            check("SC5 a corpse still in the world is saved dead", yCorpse && s1y is not null && DeadIn(s1y),
                $"{y}: {(s1y is null ? "not in the file" : DeadIn(s1y) ? "in its platoon's file, dead" : "in its platoon's file, alive")}");
            var missing = expected.Where(k => Find(s1, k) is not { } c || DeadIn(c)).ToList();
            int twice = s1.Characters.GroupBy(c => c.Handle).Count(g => g.Count() > 1);
            check("SC6 every other living member saved once, alive; no handle twice", missing.Count == 0 && twice == 0,
                $"{expected.Count} living members of the saved platoons, {missing.Count} missing or dead in the save{(missing.Count > 0 ? ": " + string.Join(", ", missing) : "")}; "
                + $"{s1.Characters.Count()} characters in the save, {twice} handles held twice");

            // ---- restart: the save loaded into a new world, the town made ----
            var c1 = New();
            var loadedC = SaveLoader.Load(c1, s1, data);
            Make(c1);
            var madeC = InWorld(c1);
            bool cx = madeC.ContainsKey((x.Platoon, x.Slot)) || c1.Saved!.Platoons.Any(p => p.Name == x.Platoon && p.Members.Any(m => m.Slot == x.Slot));
            var cy = madeC.GetValueOrDefault((y.Platoon, y.Slot));
            var notMade = expected.Where(k => madeC.GetValueOrDefault((k.Platoon, k.Slot)) is not [{ } one] || Dead(one)).ToList();
            int dup = madeC.Count(kv => kv.Value.Count > 1);
            check("SC7 restart: the removed person is not made, the corpse is made dead, every other member once",
                !cx && cy is [{ } yc] && Dead(yc) && notMade.Count == 0 && dup == 0,
                $"{x}: {(cx ? "made again" : "not made, and no saved member of its platoon has its slot")}; "
                + $"{y}: {(cy is [{ } cyc] ? Dead(cyc) ? "made as a corpse" : "made alive" : $"{cy?.Count ?? 0} bodies")}; "
                + $"{expected.Count - notMade.Count} of {expected.Count} other members made once, alive; {dup} saved characters made twice");

            // ---- storage and return: the town unloads (its saved platoons are stored) and loads again ----
            var far = new Vector3(-50000, 0, -50000);
            var player = c1.Squads.Find(c1.Player.Squad);
            c1.Commands.Enqueue(new FocusCommand(far) { Tick = c1.Tick });
            c1.RunTick();
            foreach (var m in player?.Members ?? []) c1.Characters.Place(m.Slot, far + new Vector3(30, 0, 0), 0);
            c1.RunTicks(350);
            var savedC = c1.Saved!.Platoons.Where(p => p.Touched).ToList();
            var stored = savedC.SelectMany(p => p.Members.Where(m => m.Position is not null && !m.Gone).Select(m => (P: p, M: m))).ToList();
            bool allStored = savedC.All(p => p.Members.All(m => m.Live.IsNone));
            var storedAlive = stored.Where(s => !s.M.Dead).Select(s => KeyOf(s.P, s.M)).ToList();
            // Y's corpse is either stored with its platoon (kept dead, made again as a corpse) or, when its zone left the world first, removed by the
            // engine's "corpse unloaded" rule (BodySystem) and so gone for good. Both are the engine's own outcomes; it may never come back alive.
            var yMember = c1.Saved!.Platoons.FirstOrDefault(p => p.Name == y.Platoon)?.Members.FirstOrDefault(m => m.Slot == y.Slot);
            bool yStoredDead = yMember is { Dead: true, Gone: false, Position: not null }, yGone = yMember is { Gone: true };
            foreach (var m in player?.Members ?? []) c1.Characters.Place(m.Slot, SyntheticTown.Centre + new Vector3(200, 0, 0), 0);
            Make(c1);
            c1.RunTicks(50);
            var back = InWorld(c1);
            var lost = storedAlive.Where(k => back.GetValueOrDefault((k.Platoon, k.Slot)) is not [{ } one] || Dead(one) || one.Name != k.Name).ToList();
            var by = back.GetValueOrDefault((y.Platoon, y.Slot));
            bool yRight = yStoredDead ? by is [{ } ybc] && Dead(ybc) : yGone && by is null;
            check("SC8 storage and return: stored members come back as themselves; the corpse never alive; the removed person never",
                allStored && storedAlive.Count > 0 && lost.Count == 0 && yRight && !back.ContainsKey((x.Platoon, x.Slot)) && back.All(kv => kv.Value.Count == 1),
                $"{savedC.Count} saved platoons stored with the town ({stored.Count} members, {storedAlive.Count} alive); "
                + $"back: {storedAlive.Count - lost.Count} of {storedAlive.Count} under the same platoon, slot and name{(lost.Count > 0 ? "; not back: " + string.Join(", ", lost) : "")}; "
                + $"Y {(yStoredDead ? "stored as a corpse" : yGone ? "removed with its zone (corpse unloaded)" : "neither stored dead nor removed")}, then "
                + $"{(by is [{ } byc] ? Dead(byc) ? "back as a corpse" : "back ALIVE" : "not back")}; X {(back.ContainsKey((x.Platoon, x.Slot)) ? "made" : "absent")}; "
                + $"{back.Count(kv => kv.Value.Count > 1)} saved characters made twice");
            var s2 = RoundTrip(SaveCapture.Capture(c1, data, loadedC.Clock, loadedC), root);
            var s2y = Find(s2, y);
            check("SC9 the save after the return: the removed person still absent, the corpse dead or gone, no handle twice",
                Find(s2, x) is null && (yStoredDead ? s2y is not null && DeadIn(s2y) : s2y is null) && s2.Characters.GroupBy(c => c.Handle).All(g => g.Count() == 1),
                $"{x}: {(Find(s2, x) is null ? "absent" : "present")}; {y}: {(s2y is { } c2 ? DeadIn(c2) ? "dead" : "alive" : "absent")}; {s2.Characters.Count()} characters");

            // ---- a failed commit: the host loads the previous checkpoint again; the marker lived only in the world that removed the corpse ----
            var d = New();
            SaveLoader.Load(d, s0, data);
            Make(d);
            var madeD = InWorld(d);
            bool restored = new[] { x, y, z }.All(k => madeD.GetValueOrDefault((k.Platoon, k.Slot)) is [{ } one] && !Dead(one))
                && d.Saved!.Platoons.SelectMany(p => p.Members).All(m => !m.Gone);
            check("SC10 the previous checkpoint loaded again: X, Y and Z alive, no member marked gone", restored,
                $"{string.Join("; ", new[] { x, y, z }.Select(k => $"{k}: {(madeD.GetValueOrDefault((k.Platoon, k.Slot)) is [{ } one] ? Dead(one) ? "dead" : "alive" : "not made")}"))}");
        }
        finally
        {
            foreach (var w in worlds) Dispose(w);
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}

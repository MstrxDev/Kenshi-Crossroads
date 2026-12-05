// Kenshi: Crossroads C11 assignment 7. GPL-3.0-or-later.
// Person 208's 426.7-unit rise (GFX5, run 20261127-015704, host tick 23112; docs/c11-a7-upstream-integration.md section 4). A character the
// navmesh has no layer within reach of took the LOWEST layer at its spot as its height (NavmeshWalkability's stand rule), so a walker on ground
// the mesh leaves out (the strip at the foot of a steep bank, a hole a solid cuts) under a bridge or an overhang was put on the floor overhead
// in one step: MovementSystem.Place's rule for one "already off every surface near its height ... steps down onto what is below" took that layer.
// The stored engine diff src/Crossroads.Replica/Engine/overhead-layer-v0.24.0.diff takes the highest layer under the character instead, and with
// every layer overhead the terrain, as off the mesh (GroundHeight's own rule: "the highest surface at most StandRise above it").
// OL runs on a synthetic zone without a Kenshi world (a hole under a deck 427 above the ground, reached by a ramp): the walkability's answers,
// a follower of a squad steering straight through the hole as person 208 did, legitimate climbs onto the deck, a stale height over two layers,
// and the made-on-the-mesh rule kept. OLW asks the incident's own spot on the real zones (it reads the Kenshi installation, never writes to it).
using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using SimWorld = Meitou.Simulation.World;

namespace Crossroads.Play.Tests;

static class OverheadLayerChecks
{
    const float Deck = SyntheticZone.GroundY + 427;

    static string P(Vector3 v) => $"({v.X:0.0}, {v.Y:0.0}, {v.Z:0.0})";
    static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    /// <summary>The mesh layers at (x, z) (the polygons over or under the point), lowest first: the uncorrected rule took the first.</summary>
    static List<float> Layers(NavWorld world, float x, float z)
    {
        var heights = new List<float>();
        world.HeightsAt(x, z, heights);
        heights.Sort();
        return heights;
    }

    /// <summary>X/Z distance from (x, z) to the nearest kept polygon whose height is within 40 of <paramref name="y"/>.</summary>
    static float OffMesh(NavWorld world, float x, float y, float z) =>
        world.TryFindPolygon(new Vector3(x, y, z), 60, out _, out var p, heightSlack: 40) ? Vector2.Distance(new(p.X, p.Z), new(x, z)) : float.PositiveInfinity;

    /// <summary>
    /// A world with the real movement system over <paramref name="walk"/>, and a squad: a leader standing and a follower whose Follow task the
    /// movement system steps (no AI: the follow is the task itself, as a population squad's members get it).
    /// </summary>
    sealed class Squad2 : IDisposable
    {
        public readonly SimWorld World;
        public readonly CharacterId Leader, Follower;
        readonly Director _director = new();
        public Squad2(IWalkability walk, Vector3 leader, Vector3 follower)
        {
            World = new SimWorld(new WorldSettings { Seed = 1, Threads = 1, PublishSnapshots = false, MinPartitionSize = 1 }, walk,
                [_director, new MovementSystem(new PathService(walk, true))]);
            var squad = new Squad { Id = World.Squads.NextId(), TemplateId = "t", Faction = 1 };
            World.Squads.Add(squad);
            Leader = Spawn(squad, leader, CharacterTask.Idle);
            Follower = Spawn(squad, follower, CharacterTask.Follow);
            squad.Leader = Leader;
        }
        CharacterId Spawn(Squad squad, Vector3 at, CharacterTask task)
        {
            var cold = new CharacterCold { Name = task.ToString(), Faction = 1, SquadId = squad.Id };
            var id = World.Characters.Spawn(new CharacterHot { Position = at, Health = 100, MaxSpeed = 60, WalkSpeed = 15, Mode = SpeedMode.Run, Task = (byte)task, TaskTime = 1 }, cold, 0);
            squad.Members.Add(id);
            return id;
        }
        public Vector3 At(CharacterId id) => World.Characters.Previous[id.Slot].Position;
        /// <summary>Runs <paramref name="act"/> in the next tick's serial input phase, as the engine's own systems give orders.</summary>
        public void Do(Action<SimWorld> act) => _director.Due.Enqueue(act);
        public void Dispose() => World.Dispose();
    }

    sealed class Director : ITickSystem
    {
        public readonly Queue<Action<SimWorld>> Due = new();
        public void Inputs(SimWorld world, IReadOnlyList<SimCommand> commands) { while (Due.TryDequeue(out var act)) act(world); }
    }

    /// <summary>
    /// Runs <paramref name="ticks"/> ticks and returns the follower's heights after each, its largest rise in one tick and its distance walked.
    /// </summary>
    static (List<Vector3> Track, float MaxRise, float Walked) Follow(Squad2 s, int ticks)
    {
        var track = new List<Vector3> { s.At(s.Follower) };
        float maxRise = float.MinValue, walked = 0;
        for (int i = 0; i < ticks; i++)
        {
            s.World.RunTick();
            var at = s.At(s.Follower);
            maxRise = MathF.Max(maxRise, at.Y - track[^1].Y);
            walked += Flat(at, track[^1]);
            track.Add(at);
        }
        return (track, maxRise, walked);
    }

    public static void Run(Action<string, bool, string> check)
    {
        // The scene: ground at 10; a solid 300 x 240 cuts the ground mesh away (no mesh on or in it); a deck at 437 spans over it and the ground
        // round it, reached from the ground by a ramp of about 25 degrees at its east end.
        var s = new SyntheticZone(new(32, 32));
        float cx = s.X0 + 2300, cz = s.Z0 + 2300;
        s.Box(new(cx, 0, cz - 120), new(cx + 300, 60, cz + 120));
        s.Quad(new(cx - 200, Deck, cz - 200), new(cx + 800, Deck, cz + 200));
        s.Ramp(cx + 800, Deck, cx + 1700, SyntheticZone.GroundY, cz - 60, cz + 60);
        var walk = s.Walk(out var world);

        // A spot 2.6 off the ground mesh inside the cut, as person 208's (2.6 off its ground polygon), at a height 6 over the terrain (its stale
        // height: 450.57 over the terrain's 444.64).
        float fx = cx - 60;
        while (fx < cx + 40 && OffMesh(world, fx, SyntheticZone.GroundY, cz) < 2.6f) fx += 0.05f;
        var spot = new Vector3(fx, SyntheticZone.GroundY + 6, cz);
        var layers = Layers(world, spot.X, spot.Z);
        bool scene = layers.Count == 1 && MathF.Abs(layers[0] - Deck) < 2 && !walk.IsWalkable(spot.X, spot.Z, spot.Y) && walk.IsWalkable(spot.X, spot.Z);

        // OL1: the walkability's answers there for a character at its own height: the ground under it (the terrain), not the deck overhead.
        {
            bool stands = walk.TryStand(spot.X, spot.Z, spot.Y, out float y);
            float ground = walk.GroundHeight(spot.X, spot.Z, spot.Y);
            check("OL1 a character on ground the mesh leaves out under a deck 427 above: its ground is the terrain under it, not the deck",
                scene && !stands && MathF.Abs(y - SyntheticZone.GroundY) < 0.5f && MathF.Abs(ground - SyntheticZone.GroundY) < 0.5f,
                $"spot {P(spot)}, {OffMesh(world, spot.X, SyntheticZone.GroundY, spot.Z):0.0} off the ground mesh; mesh layers there [{string.Join(", ", layers.Select(h => h.ToString("0.0")))}] "
                + $"(the scene needs the deck's alone: {scene}; the uncorrected rule took the lowest, {(layers.Count > 0 ? layers[0] : float.NaN):0.0}); "
                + $"TryStand {stands} height {y:0.0}; GroundHeight {ground:0.0} (terrain {SyntheticZone.GroundY})");
        }

        // OL2: person 208's step, through the real movement system: a follower of a squad steering straight at its aim (within 50 of it: no path,
        // so the rule for walking out of a hole along a path does not apply) from that spot deeper under the deck. It stays on the ground: no rise
        // past a step, at the terrain's height, and it walks (the rule was exercised).
        {
            using var squad = new Squad2(walk, new Vector3(spot.X + 60, SyntheticZone.GroundY, cz), spot);
            var (track, maxRise, walked) = Follow(squad, 90);
            var end = track[^1];
            float topY = track.Max(p => p.Y);
            check("OL2 a squad follower steering through ground the mesh leaves out under the deck stays on the ground (person 208's step)",
                scene && maxRise <= NavmeshWalkability.StandRise && topY <= spot.Y + NavmeshWalkability.StandRise && MathF.Abs(end.Y - SyntheticZone.GroundY) < 0.5f && walked >= 5,
                $"from {P(spot)} toward its leader at {P(squad.At(squad.Leader))}: walked {walked:0.0} in 90 ticks, ends at {P(end)}; highest {topY:0.0}, largest rise in one tick {maxRise:0.00} "
                + $"(at most {NavmeshWalkability.StandRise}); the uncorrected engine put it on the deck at {Deck:0}");
        }

        // OL3: legitimate vertical movement kept: a walker sent to a point on the deck with its height (GoToAt) walks up the ramp and arrives on
        // it, gaining the 427 units step by step.
        {
            using var squad = new Squad2(walk, new Vector3(cx + 2100, SyntheticZone.GroundY, cz + 300), new Vector3(cx + 1900, SyntheticZone.GroundY, cz));
            var goal = new Vector3(cx + 500, Deck, cz);
            squad.Do(w => MovementSystem.GoToAt(w.Characters, squad.Follower.Slot, goal, SpeedMode.Run));
            var (track, maxRise, _) = Follow(squad, 1500);
            var end = track[^1];
            check("OL3 legitimate climbs are kept: a walker sent onto the deck with its height walks up the ramp and arrives on it",
                Flat(end, goal) <= MovementSystem.ArriveRadius + 1 && MathF.Abs(end.Y - Deck) < 2 && maxRise < 10,
                $"from {P(track[0])} to {P(goal)}: ends at {P(end)} ({Flat(end, goal):0.0} from the goal), largest rise in one tick {maxRise:0.00}");
        }

        // OL4: a stale height over two layers (the ground at 10 and the deck at 437 beside the cut, a character at 600, none in reach): it comes
        // down onto the highest layer under it, the deck, as GroundHeight's rule says ("the highest surface at most StandRise above it"); the
        // uncorrected rule took the lowest and dropped it through the deck to the ground.
        {
            var high = new Vector3(cx + 500, 600, cz);
            var two = Layers(world, high.X, high.Z);
            bool stands = walk.TryStand(high.X, high.Z, high.Y, out float y);
            float ground = walk.GroundHeight(high.X, high.Z, high.Y);
            check("OL4 a stale height over two layers comes down onto the higher one under it, not through it to the lowest",
                two.Count == 2 && !stands && MathF.Abs(y - Deck) < 1 && MathF.Abs(ground - Deck) < 1,
                $"at {P(high)}: layers [{string.Join(", ", two.Select(h => h.ToString("0.0")))}]; TryStand {stands} height {y:0.0}; GroundHeight {ground:0.0} (the deck {Deck:0})");
        }

        // OL5: the made-on-the-mesh rule is unchanged (IWalkability.SeatHeight, docs/game/pathfinding.md "Made on the mesh"): a character made at the
        // spot under the deck is still seated on its column's nearest surface however far up, the deck; one made on the ground keeps its height.
        {
            float? seat = walk.SeatHeight(spot.X, spot.Z, SyntheticZone.GroundY);
            float? onGround = walk.SeatHeight(cx - 300, cz, SyntheticZone.GroundY);
            check("OL5 the made-on-the-mesh rule is kept: a character made under the deck where the mesh has no ground is seated on the deck",
                scene && seat is { } h && MathF.Abs(h - Deck) < 2 && onGround is null,
                $"made at {P(spot with { Y = SyntheticZone.GroundY })}: seated at {(seat is { } v ? v.ToString("0.0") : "its own height")}; made on the ground at x {cx - 300:0}: {(onGround is { } g ? g.ToString("0.0") : "keeps its height")}");
        }
    }

    /// <summary>
    /// OLW: person 208's own spot on the real zones the host had loaded (zone 22.32 and its loaded neighbours; 22.31 was dropped then), through the
    /// host's navmesh service (NavSystem with Meitou's shared cache, as the host builds it): the state the host recorded at tick 23111 and the
    /// step it made at 23112.
    /// </summary>
    public static void RunKenshi(Action<string, bool, string> check, string kenshi, string modsCfg)
    {
        var from = new Vector3(-42250.875f, 450.56937f, 4220.634f);
        var to = new Vector3(-42251f, 877.3163f, 4220.951f);
        ModList.UseModsCfg(modsCfg);
        var install = GameInstall.Open(kenshi);
        var order = LoadOrder.FromInstall(install);
        var db = GameDatabase.Load(order);
        var levels = WorldLevelData.Load(install, order, includeInteriors: true);
        var map = TerrainHeightmap.Open(install);
        var gate = new Lock();
        Func<float, float, float> height = (x, z) => { lock (gate) return map.HeightAt(x, z); };
        ResidentRuins.Apply(db, levels, new BuildingLayouts(db, levels.Interiors));
        using var nav = new NavSystem(install, db, levels, height);
        ZoneCoordinate[] zones = [new(21, 31), new(21, 32), new(22, 32), new(23, 32), new(21, 33), new(22, 33), new(23, 33)];
        Task.WaitAll([.. zones.Select(z => nav.LoadZone(z))], TimeSpan.FromMinutes(10));
        var walk = new NavAdapter(nav.Walkability);
        var world = nav.Walkability.World;

        var layers = Layers(world, to.X, to.Z);
        float off = OffMesh(world, from.X, from.Y, from.Z);
        float terrain = walk.TerrainHeight(to.X, to.Z);
        bool scene = layers.Count == 1 && MathF.Abs(layers[0] - 877.5f) < 1 && off > NavmeshWalkability.EdgeTolerance && !walk.IsWalkable(from.X, from.Z, from.Y);
        bool stands = walk.TryStand(to.X, to.Z, from.Y, out float y);
        float ground = walk.GroundHeight(to.X, to.Z, from.Y);
        check("OLW1 person 208's spot (zone 22.32, host tick 23112): the walkability gives the ground under it, not the layer 427 overhead",
            scene && !stands && MathF.Abs(y - terrain) < 0.5f && MathF.Abs(ground - terrain) < 0.5f,
            $"the host's state at 23111 {P(from)}: {off:0.0} off the ground mesh (edge tolerance {NavmeshWalkability.EdgeTolerance}); mesh layers at the step's end [{string.Join(", ", layers.Select(h => h.ToString("0.0")))}] "
            + $"(the scene: {scene}); terrain {terrain:0.00}; TryStand {stands} height {y:0.00}; GroundHeight {ground:0.00} (the host went to {to.Y:0.00})");

        // The step itself through the real movement system on the real mesh: the follower at the host's position and height, its leader 60 on along
        // its step's direction (its aim within 50: it steers straight, as person 208 did on its Follow task).
        var dir = Vector2.Normalize(new Vector2(to.X - from.X, to.Z - from.Z));
        var lead = new Vector2(from.X, from.Z) + dir * 60;
        var leader = new Vector3(lead.X, walk.GroundHeight(lead.X, lead.Y, from.Y), lead.Y);
        using var squad = new Squad2(walk, leader, from);
        var (track, maxRise, walked) = Follow(squad, 60);
        float topY = track.Max(p => p.Y);
        check("OLW2 person 208's step replayed by the movement system on the real mesh: the follower stays on the canyon floor",
            scene && maxRise <= NavmeshWalkability.StandRise && topY <= from.Y + NavmeshWalkability.StandRise && track[^1].Y < from.Y + NavmeshWalkability.StandRise && walked >= 1,
            $"from {P(from)} toward its leader at {P(leader)}: walked {walked:0.0} in 60 ticks, ends at {P(track[^1])}, on the ground mesh {walk.IsOnSurface(track[^1].X, track[^1].Z, track[^1].Y)}; "
            + $"highest {topY:0.00}, largest rise in one tick {maxRise:0.00} (the host's: {to.Y - from.Y:0.00})");
    }
}

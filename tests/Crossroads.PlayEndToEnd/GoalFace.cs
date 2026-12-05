// Kenshi: Crossroads C11 assignment 6. GPL-3.0-or-later.
// The goal-face correction (src/Crossroads.Replica/Engine/goal-face-v0.24.0.diff; docs/c11-a6-tester-readiness.md section 13.1; rebased onto
// Meitou v0.24.0 in C11 A7, docs/c11-a7-upstream-integration.md section 3, where GF5 tells it from upstream's fallback). Meitou looks
// for a walk's goal polygon within 30 units on X/Z (NavQuery.GoalSnap); the original looks for its goal face in a box of half size 300 round the
// goal, else straight above or below (docs/game/pathfinding.md "The goal face", Verified). Since upstream's unreachable-goal rule (#1244) a
// goal with no polygon within 30 got no path at all, so a walk to a point on a bank or a rock face beside walkable ground never moved: seat B
// stood still for 15,000 ticks on the W route (Stage 3, run 20261126-110030). GF checks the rule on a synthetic zone without a Kenshi world (with
// the controls that keep #1244: a goal shut out behind a closed door, and a face only on ground the walker cannot reach, still get no path).
// WNAV asks the four paths that failed in Stage 3 on the real zones (it reads the Kenshi installation, never writes to it).
using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace Crossroads.Play.Tests;

static class GoalFaceChecks
{
    /// <summary>
    /// The original's goal face, computed here on its own from the published mesh (not through the engine's TryFindGoalFace): the kept polygon
    /// whose point nearest the goal is nearest it in 3D within a box of half size 300 round it (docs/game/pathfinding.md "The goal face").
    /// </summary>
    static (string Zone, int Polygon, Vector3 Point)? OriginalFace(NavWorld world, Vector3 goal)
    {
        (string, int, Vector3)? best = null; float bestD = float.MaxValue;
        for (int s = 0; s < world.ZoneCount; s++)
        {
            var m = world.Mesh(s);
            for (int i = 0; i < m.PolygonCount; i++)
            {
                if (!m.Kept[i]) continue;
                var c = m.Centre(i);
                if (MathF.Abs(c.X - goal.X) > 800 || MathF.Abs(c.Z - goal.Z) > 800) continue;
                var q = NavWorld.ClosestPoint(m, i, goal);
                if (MathF.Abs(q.X - goal.X) > 300 || MathF.Abs(q.Z - goal.Z) > 300 || MathF.Abs(q.Y - goal.Y) > 300) continue;
                float d = Vector3.Distance(q, goal);
                if (d < bestD) { bestD = d; best = ($"{m.ZoneX}.{m.ZoneZ}", i, q); }
            }
        }
        return best;
    }

    static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
    static string P(Vector3 v) => $"({v.X:0}, {v.Y:0}, {v.Z:0})";

    public static void Run(Action<string, bool, string> check)
    {
        // GF1: a goal inside a solid rock 120 units from its side. Meitou's own 30-unit snap finds nothing; the original's face is the ground beside
        // the rock, which the walker's ground reaches: a navmesh path there.
        {
            var s = new SyntheticZone(new(32, 32));
            float cx = s.X0 + 2300, cz = s.Z0 + 2300;
            s.Box(new(cx - 150, 0, cz - 150), new(cx + 150, 200, cz + 150));
            var walk = s.Walk(out var world);
            var from = new Vector3(cx - 700, 10, cz - 40);
            var goal = new Vector3(cx + 30, 10, cz - 40);   // 180 inside the rock's west side, 120 from its south side
            bool snap30 = world.TryFindPolygon(goal, NavQuery.GoalSnap, out _, out _);
            var path = walk.FindPath(from, goal);
            var end = path.Found ? path.Points[^1] : default;
            bool onMesh = path.Found && world.TryFindPolygon(end, 1, out _, out _);
            check("GF1 a goal off the mesh beside walkable ground: the path goes to the original's goal face (Meitou's 30-unit snap finds none)",
                !snap30 && path.Found && !path.Unreachable && !path.IsProvisional && onMesh && Flat(end, goal) is > 100 and <= 300 && path.Points.Count >= 3,
                $"no polygon within {NavQuery.GoalSnap} of the goal {P(goal)} ({(snap30 ? "one found: the scene is wrong" : "none")}); path found {path.Found}, unreachable {path.Unreachable}, "
                + (path.Found ? $"{path.Points.Count} points, provisional {path.IsProvisional}, ends at {P(end)} on the mesh ({onMesh}), {Flat(end, goal):0} from the goal (the rock's nearest side)" : "no path"));
        }

        // GF2: #1244 kept. A goal on the mesh behind a closed door (shut out): no path, unreachable, nothing walks at it.
        // GF3: a goal off the mesh whose only face within the box lies behind that door: no path either (the face is not the walker's ground).
        {
            var s = new SyntheticZone(new(32, 32));
            float cx = s.X0 + 2300, cz = s.Z0 + 2300;
            s.Box(new(s.X0 - 72, 0, cz - 10), new(cx - 20, 80, cz + 10));
            s.Box(new(cx + 20, 0, cz - 10), new(s.G.ZoneMax.X + 72, 80, cz + 10));
            s.Door("gate-1", cx - 20, cz - 10, cx + 20, cz + 10);
            s.Box(new(cx - 400, 0, cz + 160), new(cx + 400, 200, cz + 900));   // a rock north of the wall: its south side faces the door's side
            var walk = s.Walk(out var world);
            var a = new Vector3(cx, 10, cz - 300);
            var shutGoal = new Vector3(cx, 10, cz + 100);
            var rockGoal = new Vector3(cx, 10, cz + 260);   // 100 inside the rock; its nearest face is the strip between wall and rock
            bool openShut = walk.FindPath(a, shutGoal).Found, openRock = walk.FindPath(a, rockGoal).Found;
            walk.Doors.Close("gate-1");
            var shut = walk.FindPath(a, shutGoal);
            var rock = walk.FindPath(a, rockGoal);
            check("GF2 #1244 kept: a goal on the mesh shut out behind a closed door gets no path (unreachable)", openShut && !shut.Found && shut.Unreachable,
                $"door open: goal {P(shutGoal)} reachable ({openShut}); door closed: found {shut.Found}, unreachable {shut.Unreachable}");
            // The negative control of the correction: a face behind the closed door is never walked at (with the door open the corrected engine
            // walks to it: the detail shows it; the engine without the correction finds no goal polygon either way).
            check("GF3 a goal off the mesh whose goal face lies only on ground the walker cannot reach gets no path either",
                !rock.Found && rock.Unreachable && !world.TryFindPolygon(rockGoal, NavQuery.GoalSnap, out _, out _),
                $"goal {P(rockGoal)} inside the rock (no polygon within {NavQuery.GoalSnap}); door closed: found {rock.Found}, unreachable {rock.Unreachable}; door open: reachable {openRock}");
        }

        // GF4: no face within the box nor straight under the goal (deep inside a rock 800 wide): no goal polygon, no path, as before and as the original.
        {
            var s = new SyntheticZone(new(32, 32));
            float cx = s.X0 + 2300, cz = s.Z0 + 2300;
            s.Box(new(cx - 400, 0, cz - 400), new(cx + 400, 200, cz + 400));
            var walk = s.Walk(out var world);
            var inside = new Vector3(cx, 10, cz);
            bool face = OriginalFace(world, inside) is not null;
            var p = walk.FindPath(new Vector3(cx - 900, 10, cz), inside);
            check("GF4 a goal with no face within the original's box nor under it gets no path", !face && !p.Found,
                $"goal {P(inside)} 400 inside a rock: a face in the original's box {face}, path found {p.Found}");
        }

        // GF5 (C11 A7): the original's box is a box (half size 300 on each axis, Verified), not a circle. Two rocks leave walkable ground near the
        // goal only in the box's corner, 311 or more from the goal on the ground plane: the original's goal face is there and the walk goes to it.
        // Upstream's fallback since v0.23.3 (#1421, c5d4f37: the polygon within 300 on X/Z) finds none there, so the scene itself is checked for
        // that first: this is the case that tells the two rules apart.
        {
            var s = new SyntheticZone(new(32, 32));
            float cx = s.X0 + 2300, cz = s.Z0 + 2300;
            s.Box(new(cx - 400, 0, cz - 400), new(cx + 220, 200, cz + 400));
            s.Box(new(cx + 220, 0, cz - 400), new(cx + 400, 200, cz + 220));
            var walk = s.Walk(out var world);
            var goal = new Vector3(cx, 10, cz);
            bool snap30 = world.TryFindPolygon(goal, NavQuery.GoalSnap, out _, out _);
            bool circle = world.TryFindPolygon(goal, NavQuery.GoalFloorReach, out _, out _, heightSlack: NavQuery.GoalFloorReach);
            var face = OriginalFace(world, goal);
            var facePoint = face?.Point ?? default;
            var path = walk.FindPath(new Vector3(cx + 900, 10, cz), goal);
            var end = path.Found ? path.Points[^1] : default;
            bool inBox = MathF.Abs(end.X - goal.X) <= 300 && MathF.Abs(end.Z - goal.Z) <= 300;
            check("GF5 a goal whose only face lies in the corner of the original's box (beyond 300 on the ground plane): the path goes to that face",
                !snap30 && !circle && face is not null && Flat(facePoint, goal) > 300 && path.Found && !path.Unreachable && !path.IsProvisional
                    && inBox && Flat(end, facePoint) < 2 && path.Points.Count >= 2,
                $"goal {P(goal)}: a polygon within {NavQuery.GoalSnap} {snap30}, within {NavQuery.GoalFloorReach} on the ground plane {circle} (the scene needs neither); "
                + $"the original's face {(face is null ? "none" : $"at {P(facePoint)}, {Flat(facePoint, goal):0} on the ground plane")}; path found {path.Found}, unreachable {path.Unreachable}, "
                + (path.Found ? $"{path.Points.Count} points, provisional {path.IsProvisional}, ends at {P(end)} (in the box {inBox}, {Flat(end, facePoint):0.0} from the face)" : "no path"));
        }
    }

    /// <summary>
    /// WNAV: the four walks that found no path in Stage 3 (run 20261126-110030, seat B on the W route), on the zones the host had loaded then,
    /// through the host's own navmesh service and path call (MovementSystem asks NavAdapter with the walker's radius): each now has a navmesh path
    /// to the original's goal face, which lies on the walker's own ground.
    /// </summary>
    public static void RunKenshi(Action<string, bool, string> check, string kenshi, string modsCfg)
    {
        ModList.UseModsCfg(modsCfg);
        var install = GameInstall.Open(kenshi);
        var order = LoadOrder.FromInstall(install);
        var db = GameDatabase.Load(order);
        var levels = WorldLevelData.Load(install, order, includeInteriors: true);
        var map = TerrainHeightmap.Open(install);
        var gate = new Lock();
        Func<float, float, float> height = (x, z) => { lock (gate) return map.HeightAt(x, z); };
        ResidentRuins.Apply(db, levels, new BuildingLayouts(db, levels.Interiors));
        (string Zones, Vector3 From, Vector2 Goal, long Tick)[] cases =
        [
            ("19.30 19.31 19.32 19.33 20.30 20.31 20.32 20.33 21.30 21.31 21.32 21.33 22.31 22.32 22.33", new(-47349.3f, 417.18408f, 5092.1826f), new(-46967, 4787), 22457),
            ("19.30 19.31 19.32 19.33 20.30 20.31 20.32 20.33 21.30 21.31 21.32 21.33 22.31 22.32 22.33", new(-47349.3f, 417.18408f, 5092.1826f), new(-46799, 5092), 26987),
            ("19.31 19.32 19.33 20.31 20.32 20.33 21.31 21.32 21.33 22.31 22.32 22.33", new(-45713, 881, 4882), new(-45221, 5128), 37539),
            ("19.31 19.32 19.33 20.31 20.32 20.33 21.31 21.32 21.33 21.34 22.31 22.32 22.33 22.34 23.32 23.33 23.34", new(-44641, 1407, 5112), new(-44940, 5084), 50415),
        ];
        int n = 0;
        foreach (var group in cases.GroupBy(c => c.Zones))
        {
            using var nav = new NavSystem(install, db, levels, height);
            var zones = group.Key.Split(' ').Select(z => z.Split('.')).Select(p => new ZoneCoordinate(int.Parse(p[0]), int.Parse(p[1]))).ToArray();
            Task.WaitAll([.. zones.Select(z => nav.LoadZone(z))], TimeSpan.FromMinutes(10));
            var adapter = new NavAdapter(nav.Walkability);
            var world = nav.Walkability.World;
            foreach (var c in group)
            {
                n++;
                var goal = new Vector3(c.Goal.X, nav.Walkability.GroundHeight(c.Goal.X, c.Goal.Y, c.From.Y), c.Goal.Y);
                bool snap30 = world.TryFindPolygon(goal, NavQuery.GoalSnap, out _, out _);
                var face = OriginalFace(world, goal);
                var facePoint = face?.Point ?? default;
                var path = adapter.FindPath(c.From, goal, NavAgent.Human.Radius, WaterCost.Uniform(7));
                var end = path.Found ? path.Points[^1] : default;
                check($"WNAV{n} Stage 3's no-path at tick {c.Tick}: seat B's walk from ({c.From.X:0}, {c.From.Y:0}, {c.From.Z:0}) to ({c.Goal.X:0}, {c.Goal.Y:0}) has a navmesh path to the goal face",
                    !snap30 && face is not null && path.Found && !path.Unreachable && !path.IsProvisional && Flat(end, facePoint) < 2 && path.Points.Count >= 2,
                    $"the goal (height {goal.Y:0}) has no polygon within {NavQuery.GoalSnap} ({!snap30}); the original's face is {Vector3.Distance(facePoint, goal):0} away ({Flat(facePoint, goal):0} on the ground plane) at {P(facePoint)} "
                    + $"(zone {face?.Zone}, polygon {face?.Polygon}); path found {path.Found}, unreachable {path.Unreachable}, {path.Points?.Count ?? 0} points, ends at {(path.Found ? P(end) : "-")}");
            }
        }
    }
}

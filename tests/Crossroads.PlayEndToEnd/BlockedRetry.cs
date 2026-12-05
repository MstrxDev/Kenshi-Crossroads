// Kenshi: Crossroads FG4. GPL-3.0-or-later.
// The engine's blocked-walker rule, without a Kenshi world: a walker that cannot take its next step asks for its path again a limited number
// of times and then gives the walk up. A path asked for again from where the walker was blocked must not clear the count. On the navmesh part
// the pinned engine's own rule does this (upstream #1054: the count starts again only once the walker has left the spot, BlockedAt); on the
// provisional part of a long route the Crossroads correction does (src/Crossroads.Replica/Engine/blocked-retry-v0.22.2-nightly.20261123.2.diff,
// ProvisionalBlockedAt). Each defect check has a control arm that makes the walker look as if it had always left the blocked spot before every
// tick, which is how the engine behaved before either rule.
using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using SimWorld = Meitou.Simulation.World;

namespace Crossroads.Play.Tests;

static class NavChecks
{
    /// <summary>Flat ground with a programmable wall and route. A route begins with the point the walker stands at, as a navmesh path does.</summary>
    sealed class Ground : IWalkability
    {
        public Func<float, float, bool> Wall = (_, _) => false;
        public Func<Vector3, Vector3, PathResult>? Route;
        public int Searches;
        public float GroundHeight(float x, float z) => 0;
        public bool IsWalkable(float x, float z) => !Wall(x, z);
        public PathResult FindPath(Vector3 from, Vector3 to) { Searches++; return Route?.Invoke(from, to) ?? Through(from, to); }
        public static PathResult Through(Vector3 from, Vector3 to, int? exact = null)
        {
            var step = to - from; step = step.Length() > 1e-3f ? Vector3.Normalize(step) * 0.5f : Vector3.Zero;
            var path = new PathResult([from, from + step, to]);
            return exact is { } e ? path with { Exact = e } : path;
        }
    }

    /// <summary>Gives a walker its goal the way the engine's own systems do: in a serial phase of the tick (MovementSystem.GoTo), before movement.</summary>
    sealed class Director : ITickSystem
    {
        public readonly Queue<Action<SimWorld>> Due = new();
        public void Inputs(SimWorld world, IReadOnlyList<SimCommand> commands) { while (Due.TryDequeue(out var act)) act(world); }
    }

    sealed record Rig(SimWorld World, Ground Ground, Director Director, CharacterId Id) : IDisposable
    {
        public CharacterCold Cold => World.Characters.Cold(Id.Slot)!;
        public CharacterHot Hot => World.Characters.Previous[Id.Slot];
        public Vector2 At => new(Hot.Position.X, Hot.Position.Z);
        public void GoTo(float x, float z, CharacterId? who = null) => Director.Due.Enqueue(w => MovementSystem.GoTo(w.Characters, (who ?? Id).Slot, new(x, z), SpeedMode.Run));
        /// <summary>
        /// Runs ticks, at least two, until <paramref name="until"/>. <paramref name="forget"/> is the control arm: the engine as it was, which
        /// never knew where a walker was blocked (both spots set infinitely far away, so the walker always counts as having left them).
        /// </summary>
        public void Run(int ticks, bool forget = false, Func<bool>? until = null)
        {
            for (int i = 0; i < ticks && !(i >= 2 && until?.Invoke() == true); i++)
            {
                if (forget) { Cold.BlockedAt = new(float.PositiveInfinity); Cold.ProvisionalBlockedAt = new(float.PositiveInfinity); }
                World.RunTick();
            }
        }
        public void Dispose() => World.Dispose();
    }

    static CharacterId Spawn(SimWorld world, Vector3 at, bool player) => world.Characters.Spawn(
        new CharacterHot { Position = at, Health = 100, MaxSpeed = 60, WalkSpeed = 15, Mode = SpeedMode.Run }, new CharacterCold { Name = player ? "player" : "walker", IsPlayer = player }, 0);

    static Rig Make(bool player = false, Vector3 at = default)
    {
        var ground = new Ground(); var director = new Director();
        var world = new SimWorld(new WorldSettings { Seed = 1, Threads = 1, PublishSnapshots = false, MinPartitionSize = 1 }, ground, [director, new MovementSystem(new PathService(ground, true))]);
        return new(world, ground, director, Spawn(world, at, player));
    }

    static readonly Func<float, float, bool> Strip = (x, _) => x > 50 && x < 60;                       // a wall across every way east
    static readonly Func<float, float, bool> Block = (x, z) => x > 50 && x < 60 && MathF.Abs(z) < 80;   // a wall with a way round

    public static void Run(Action<string, bool, string> check)
    {
        int seconds = 30;   // ticks per second at the engine's own rate

        // ---- NAV1: the defect. A walker whose path leads into a wall, nothing changing. ----
        int fixedSearches, controlSearches; string fixedEnd; float stoodAt;
        using (var r = Make()) { r.Ground.Wall = Strip; r.GoTo(200, 0); r.Run(20 * seconds); fixedSearches = r.Ground.Searches; fixedEnd = $"{(CharacterTask)r.Hot.Task}/{r.Cold.WalkEnd}"; stoodAt = r.At.X; }
        using (var r = Make()) { r.Ground.Wall = Strip; r.GoTo(200, 0); r.Run(20 * seconds, forget: true); controlSearches = r.Ground.Searches; }
        check("NAV1 a blocked walker with nothing changed asks 3 more times, then gives the walk up", fixedSearches == 1 + MovementSystem.BlockedRepathLimit && fixedEnd == "Idle/Failed" && stoodAt is > 40 and <= 50
            && controlSearches > 15 * seconds,
            $"{fixedSearches} path searches in 20 s (the first and {MovementSystem.BlockedRepathLimit} tries), then {fixedEnd} at x {stoodAt:0.0} before the wall; the control arm (the engine as it was) made {controlSearches}");

        // ---- NAV2: the same on the provisional part of a long route. ----
        int provisional, provisionalControl; string provisionalEnd;
        using (var r = Make()) { r.Ground.Wall = Strip; r.Ground.Route = (a, b) => Ground.Through(a, b, 2); r.GoTo(200, 0); r.Run(40 * seconds); provisional = r.Ground.Searches; provisionalEnd = $"{(CharacterTask)r.Hot.Task}/{r.Cold.WalkEnd}"; }
        using (var r = Make()) { r.Ground.Wall = Strip; r.Ground.Route = (a, b) => Ground.Through(a, b, 2); r.GoTo(200, 0); r.Run(40 * seconds, forget: true); provisionalControl = r.Ground.Searches; }
        check("NAV2 a walker blocked on a provisional route gives up at its limit", provisional <= 12 && provisionalEnd == "Idle/Failed" && provisionalControl > 30 * seconds,
            $"{provisional} path searches in 40 s (the limit is {MovementSystem.ProvisionalBlockedLimit} blocked tries, and a provisional walker also asks every {MovementSystem.ProvisionalRepathSeconds:0} s on the way), then {provisionalEnd}; the control arm made {provisionalControl}");

        // ---- NAV3: an unreachable destination is still one search and a failed walk. ----
        using (var r = Make())
        {
            r.Ground.Route = (_, _) => PathResult.NotFound; r.GoTo(200, 0); r.Run(10 * seconds);
            check("NAV3 an unreachable destination: one search, the walk fails", r.Ground.Searches == 1 && (CharacterTask)r.Hot.Task == CharacterTask.Idle && r.Cold is { PathFailed: true, WalkEnd: WalkEnd.Failed } && r.At == Vector2.Zero,
                $"{r.Ground.Searches} search in 10 s; {(CharacterTask)r.Hot.Task}, path failed, walk end {r.Cold.WalkEnd}; the walker did not move");
        }

        // ---- NAV4: a legitimate destination change after a blocked walk; then the wall again gets its full tries. ----
        using (var r = Make())
        {
            r.Ground.Wall = Strip; r.GoTo(200, 0); r.Run(20 * seconds);
            int before = r.Ground.Searches; var blockedAt = r.At;
            r.GoTo(-100, 0); r.Run(30 * seconds, until: () => (CharacterTask)r.Hot.Task == CharacterTask.Idle);
            bool arrived = Vector2.Distance(r.At, new(-100, 0)) <= MovementSystem.ArriveRadius && r.Cold.WalkEnd != WalkEnd.Failed; int forWest = r.Ground.Searches - before, countAfter = r.Cold.BlockedRepaths;
            r.GoTo(200, 0); r.Run(30 * seconds); int forEast = r.Ground.Searches - before - forWest;
            // From the very spot it was blocked at, a different goal is a different walk: its tries are its own.
            int beforeSame = r.Ground.Searches; r.GoTo(200, 40); r.Run(10 * seconds); int forOther = r.Ground.Searches - beforeSame;
            check("NAV4 a new destination is walked; a blocked walk given again gets its full tries", arrived && forWest == 1 && countAfter == 0 && forEast == 1 + MovementSystem.BlockedRepathLimit
                && forOther == 1 + MovementSystem.BlockedRepathLimit && (CharacterTask)r.Hot.Task == CharacterTask.Idle,
                $"blocked at x {blockedAt.X:0.0}; sent west: {forWest} search, arrived, blocked count {countAfter}; sent at the wall again: {forEast} searches; another goal from the blocked spot: {forOther} searches");
        }

        // ---- NAV5: navigation that changes. A way round found on asking again; a wall that goes away under a held player order. ----
        using (var r = Make())
        {
            r.Ground.Wall = Block;
            r.Ground.Route = (a, b) => r.Ground.Searches == 1 ? Ground.Through(a, b) : new PathResult([a, new(45, 0, 100), new(65, 0, 100), b]);
            r.GoTo(200, 0); r.Run(60 * seconds, until: () => (CharacterTask)r.Hot.Task == CharacterTask.Idle);
            bool round = Vector2.Distance(r.At, new(200, 0)) <= MovementSystem.ArriveRadius && r.Cold.WalkEnd != WalkEnd.Failed;
            using var held = Make(player: true);
            held.Ground.Wall = Strip; held.World.Commands.Enqueue(new MoveOrder([held.Id], new Vector3(200, 0, 0)) { Tick = 0 });
            held.Run(22 * seconds); int whileHeld = held.Ground.Searches; bool kept = (CharacterTask)held.Hot.Task == CharacterTask.GoTo && held.Cold.OrderMove && held.At.X <= 50;
            held.Ground.Wall = (_, _) => false;
            held.Run(20 * seconds, until: () => (CharacterTask)held.Hot.Task == CharacterTask.Idle);
            bool through = Vector2.Distance(held.At, new(200, 0)) <= MovementSystem.ArriveRadius;
            check("NAV5 a way round is taken; a held player order goes on when the wall is gone", round && r.Ground.Searches == 2 && r.Cold.BlockedRepaths == 0 && kept && whileHeld is >= 6 and <= 9 && through,
                $"blocked once, the second search led round the wall and the walker arrived ({r.Ground.Searches} searches, blocked count {r.Cold.BlockedRepaths}); a player's move order was kept at the wall for 22 s ({whileHeld} searches: "
                + $"the first, {MovementSystem.BlockedRepathLimit} tries, then one every {MovementSystem.BlockedRetrySeconds:0} s) and arrived once the wall was removed");
        }

        // ---- NAV6: a walk interrupted and a new goal. The interruption is the engine's own task end, as a player's stop order runs it
        // (PlayerSystem.Stop: TaskStart.End with TaskEnd.Stopped, in a serial phase). ----
        using (var r = Make())
        {
            r.GoTo(600, 0); r.Run(1 * seconds); float moved = r.At.X;
            r.Director.Due.Enqueue(w => Meitou.Simulation.Ai.TaskStart.End(w, r.Id.Slot, Meitou.Simulation.Ai.TaskEnd.Stopped)); r.Run(2 * seconds);
            bool stopped = (CharacterTask)r.Hot.Task == CharacterTask.Idle && r.Hot.Velocity.Length() == 0; var rest = r.At; int afterStop = r.Ground.Searches;
            r.GoTo(rest.X, 150); r.Run(30 * seconds, until: () => (CharacterTask)r.Hot.Task == CharacterTask.Idle);
            check("NAV6 an interrupted walk stops; the next goal is walked", moved > 5 && stopped && afterStop == 1 && r.Ground.Searches == 2 && Vector2.Distance(r.At, new(rest.X, 150)) <= MovementSystem.ArriveRadius,
                $"walked {moved:0.0} units, stopped by a stop order at x {rest.X:0.0} ({afterStop} search so far), then walked to its new goal ({r.Ground.Searches} searches in all)");
        }

        // ---- NAV7: a player's ordered walk is tick for tick the same with a blocked walker retrying beside it. ----
        List<Vector3> Walk(bool withBlocked)
        {
            using var r = Make(player: true, at: new(-500, 0, 0));
            r.Ground.Wall = Strip;
            if (withBlocked) r.GoTo(200, 0, Spawn(r.World, default, false));
            r.World.Commands.Enqueue(new MoveOrder([r.Id], new Vector3(-500, 0, 300)) { Tick = 0 });
            var trail = new List<Vector3>();
            for (int i = 0; i < 20 * seconds; i++) { r.World.RunTick(); trail.Add(r.Hot.Position); }
            return trail;
        }
        var alone = Walk(false); var beside = Walk(true);
        check("NAV7 a player's ordered walk is unchanged by a blocked walker elsewhere", alone.SequenceEqual(beside) && Vector2.Distance(new(alone[^1].X, alone[^1].Z), new(-500, 300)) <= MovementSystem.ArriveRadius
            && alone.Distinct().Count() > 20,
            $"{alone.Count} ticks compared position by position, equal; the player arrived {Vector2.Distance(new(alone[^1].X, alone[^1].Z), new(-500, 300)):0.00} from its target in both");
    }
}

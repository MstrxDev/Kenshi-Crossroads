// Kenshi: Crossroads C11 assignment 7. GPL-3.0-or-later.
// Navigation zone builds (docs/c11-a7-upstream-integration.md section 5.1). Meitou v0.23.2's tile builder let a DotRecast exception in a tile's
// polygon step fail the whole zone's build (zone 14.35); v0.24.0 (2aa2396) partitions such a tile monotone, and a tile refused monotone too is
// left without polygons. The stored engine diff src/Crossroads.Replica/Engine/tile-refusal-v0.24.0.diff makes that last case recorded and reported
// (the build's record, the engine's log, the zone's record for the host), and keeps such a mesh out of the cache so it is reported on every load.
// The host's NavCoverage asks for a zone whose build failed once per residency, as the game's host does, never on every step.
// NZ runs without a Kenshi world (a synthetic zone; a stand-in navmesh service for NavCoverage). NZW builds the real zones (it reads the Kenshi
// installation, never writes to it; a scratch navmesh cache under build/play).
using System.Numerics;
using Crossroads.Play;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;
using SimWorld = Meitou.Simulation.World;

namespace Crossroads.Play.Tests;

static class NavZoneChecks
{
    /// <summary>A stand-in navmesh service: each zone's build succeeds or throws as told; counts the requests.</summary>
    sealed class Zones : INavZones
    {
        public readonly HashSet<ZoneCoordinate> Throws = [], Live = [];
        public readonly Dictionary<ZoneCoordinate, string[]> Refused = [];
        public readonly Dictionary<ZoneCoordinate, int> Requests = [];
        public Task<NavZoneReady> LoadZone(ZoneCoordinate zone)
        {
            Requests[zone] = Requests.GetValueOrDefault(zone) + 1;
            if (Throws.Contains(zone)) return Task.FromException<NavZoneReady>(new IndexOutOfRangeException("Index was outside the bounds of the array."));
            Live.Add(zone);
            return Task.FromResult(new NavZoneReady(zone, NavMeshOrigin.Built, 1, 100));
        }
        public bool IsLive(ZoneCoordinate zone) => Live.Contains(zone);
        public void UnloadZones(IReadOnlyCollection<ZoneCoordinate> zones) { foreach (var z in zones) Live.Remove(z); }
        public string[] RefusedTiles(ZoneCoordinate zone) => Refused.TryGetValue(zone, out var r) ? r : [];
    }

    sealed class Flat : IWalkability
    {
        public float GroundHeight(float x, float z) => 0;
        public bool IsWalkable(float x, float z) => true;
        public PathResult FindPath(Vector3 from, Vector3 to) => new([from, to]);
    }

    static int Count(NavCoverage c, string state) => c.Events.Count(e => e.GetType().GetProperty("state")?.GetValue(e) as string == state);

    public static void Run(Action<string, bool, string> check)
    {
        // ---- NZ1-NZ3: the host's coverage over a zone whose build fails, through NavCoverage itself. ----
        {
            var good = new ZoneCoordinate(20, 31); var bad = new ZoneCoordinate(14, 35); var spare = new ZoneCoordinate(21, 31);
            var zones = new Zones(); zones.Throws.Add(bad); zones.Refused[spare] = ["tile at (-1, -1): InvalidOperationException: refused"];
            var coverage = new NavCoverage(zones);
            using var world = new SimWorld(new WorldSettings { Seed = 1, Threads = 1, PublishSnapshots = false, MinPartitionSize = 1 }, new Flat(), []);
            ZoneCoordinate[] wantedBoth = [good, bad];
            for (int i = 0; i < 300; i++) coverage.Update(wantedBoth, world);
            int failedRows = Count(coverage, "failed");
            check("NZ1 a zone whose build fails is asked for once while it stays wanted (as the game's host keeps it), not on every step; the others go live",
                zones.Requests.GetValueOrDefault(bad) == 1 && failedRows == 1 && !coverage.IsReady(bad) && coverage.IsReady(good) && coverage.FailedZones.Contains(bad) && coverage.Failures == 1,
                $"300 steps wanting {bad} (its build throws) and {good}: {bad} asked for {zones.Requests.GetValueOrDefault(bad)} time(s), {failedRows} failed row(s), gate open {coverage.IsReady(bad)}; "
                + $"{good} live {coverage.IsReady(good)} ({zones.Requests.GetValueOrDefault(good)} request); failed zones [{string.Join(", ", coverage.FailedZones)}]");

            // Unwanted for longer than the cache time, it is forgotten; wanted anew, it is asked for once more (a new residency).
            ZoneCoordinate[] onlyGood = [good];
            for (long i = 0; i <= NavCoverage.CacheTicks + 1; i++) coverage.Update(onlyGood, world);
            bool forgotten = !coverage.FailedZones.Contains(bad);
            for (int i = 0; i < 50; i++) coverage.Update(wantedBoth, world);
            check("NZ2 dropped and wanted anew, the failed zone is asked for again once (one more residency), and fails safe again",
                forgotten && zones.Requests.GetValueOrDefault(bad) == 2 && Count(coverage, "failed") == 2 && !coverage.IsReady(bad),
                $"unwanted for {NavCoverage.CacheTicks + 2} steps: forgotten {forgotten}; wanted for 50 more: asked for {zones.Requests.GetValueOrDefault(bad)} time(s) in all, failed rows {Count(coverage, "failed")}");

            ZoneCoordinate[] withSpare = [good, spare];
            for (int i = 0; i < 3; i++) coverage.Update(withSpare, world);
            var row = coverage.Events.LastOrDefault(e => e.GetType().GetProperty("zone")?.GetValue(e) as string == spare.ToString());
            int tiles = row?.GetType().GetProperty("refusedTiles")?.GetValue(row) is int t ? t : -1;
            check("NZ3 a zone that goes live with tiles its build left without polygons is reported: its nav-zone row names them and it is counted",
                coverage.IsReady(spare) && tiles == 1 && coverage.RefusedZones.Contains(spare),
                $"{spare} live {coverage.IsReady(spare)}; its row: refusedTiles {tiles}; refused zones [{string.Join(", ", coverage.RefusedZones)}]");
        }

        // ---- NZ4: the engine's record of a tile DotRecast refuses in every partition (the test seam stands for the geometry that makes it throw). ----
        {
            var s = new SyntheticZone(new(32, 32));
            var probe = new Vector3(s.X0 + 2300, SyntheticZone.GroundY, s.Z0 + 2300);
            float tileWorld = new NavBuildSettings().TileCells * new NavBuildSettings().CellSize;
            s.G.Seeds.Add(new(s.X0 + 500, SyntheticZone.GroundY, s.Z0 + 500));
            var settings = new NavBuildSettings { Threads = 4 };
            var whole = ZoneNavMeshBuilder.Build(s.G, settings, out var wholeTimes);
            bool meshedBefore = NavWorld.Empty.With(whole.WithoutPruned()).TryGroundHeight(probe.X, probe.Z, out _);
            NavTileBuilder.RefuseForTest = (x0, z0) => probe.X >= x0 && probe.X < x0 + tileWorld && probe.Z >= z0 && probe.Z < z0 + tileWorld;
            ZoneNavMesh refusedMesh; NavBuildTimes refusedTimes;
            try { refusedMesh = ZoneNavMeshBuilder.Build(s.G, settings, out refusedTimes); }
            finally { NavTileBuilder.RefuseForTest = null; }
            var refusedWorld = NavWorld.Empty.With(refusedMesh.WithoutPruned());
            bool holeThere = !refusedWorld.TryGroundHeight(probe.X, probe.Z, out _);
            bool elsewhere = refusedWorld.TryGroundHeight(probe.X + tileWorld, probe.Z, out _);
            string reason = refusedTimes.Refusals.FirstOrDefault() ?? "";
            check("NZ4 a tile refused in every partition: the zone still builds, the tile has no polygons, and the build's record names it and what refused it",
                wholeTimes.RefusedTiles == 0 && meshedBefore && refusedTimes.RefusedTiles == 1 && holeThere && elsewhere && reason.Contains("InvalidOperationException"),
                $"without the refusal: {wholeTimes.RefusedTiles} refused, the probe point meshed {meshedBefore}; with it: {refusedTimes.RefusedTiles} refused ({reason}), "
                + $"the point meshed {!holeThere}, the next tile meshed {elsewhere}; polygons {whole.PolygonCount} -> {refusedMesh.PolygonCount}");
        }
    }

    /// <summary>
    /// NZW: the real zones. Zone 14.35 (the build v0.23.2 failed: DotRecast's IndexOutOfRangeException in a tile's polygon step) builds whole and is
    /// walkable; a tile of a real zone refused in every partition (the test seam) is reported by the navmesh service, kept out of the cache and
    /// reported again on the next load; built whole again, it is cached and the record cleared.
    /// </summary>
    public static void RunKenshi(Action<string, bool, string> check, string kenshi, string modsCfg, string scratch)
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
        if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
        Directory.CreateDirectory(scratch);
        var cache = new NavMeshCache(scratch);

        var hung = new ZoneCoordinate(14, 35);
        using (var nav = new NavSystem(install, db, levels, height, cache: cache))
        {
            var task = nav.LoadZone(hung);
            try { task.Wait(TimeSpan.FromMinutes(5)); } catch (AggregateException) { }
            var (ox, oz) = WorldLayout.ZoneOrigin(hung);
            int walkable = 0;
            for (int i = 1; i < 16; i++) for (int k = 1; k < 16; k++) if (nav.Walkability.World.TryGroundHeight((float)ox + i * WorldLayout.ZoneSize / 16f, (float)oz + k * WorldLayout.ZoneSize / 16f, out _)) walkable++;
            bool reported = nav.RefusedTiles.ContainsKey(hung);
            check("NZW1 zone 14.35, whose build v0.23.2 failed (DotRecast's exception in a tile's polygon step), builds whole on the pin and is walkable",
                task.IsCompletedSuccessfully && task.Result.Polygons > 1000 && !reported && walkable > 100,
                task.IsCompletedSuccessfully ? $"{task.Result.Polygons} polygons, {task.Result.Origin}, {task.Result.Milliseconds:0} ms; tiles left without polygons: {(reported ? string.Join("; ", nav.RefusedTiles[hung]) : "none")}; "
                    + $"{walkable} of 225 sample points over it on the mesh" : $"build {task.Status}: {task.Exception?.GetBaseException().Message}");
        }

        var zone = new ZoneCoordinate(22, 32);
        var (zx, zz) = WorldLayout.ZoneOrigin(zone);
        float tileWorld = new NavBuildSettings().TileCells * new NavBuildSettings().CellSize;
        var tile = new Vector2((float)zx + 3 * tileWorld, (float)zz + 3 * tileWorld);
        string file = cache.PathOf(zone.X, zone.Y);
        (NavMeshOrigin, int, bool)[] loads = new (NavMeshOrigin, int, bool)[3];
        // The engine's own log of each load (its error stream, where it names a zone whose build threw), read here rather than left on the test's.
        var logs = new string[3];
        var stream = Console.Error;
        for (int i = 0; i < 3; i++)
        {
            var log = new StringWriter();
            Console.SetError(TextWriter.Synchronized(log));
            if (i < 2) NavTileBuilder.RefuseForTest = (x0, z0) => MathF.Abs(x0 - tile.X) < 1 && MathF.Abs(z0 - tile.Y) < 1;
            try
            {
                using var nav = new NavSystem(install, db, levels, height, cache: cache);
                var r = nav.LoadZone(zone).GetAwaiter().GetResult();
                loads[i] = (r.Origin, nav.RefusedTiles.TryGetValue(zone, out var t) ? t.Length : 0, File.Exists(file));
            }
            finally { NavTileBuilder.RefuseForTest = null; Console.SetError(stream); }
            logs[i] = log.ToString().Trim();
        }
        string wanted = $"zone {zone.X}.{zone.Y}: 1 tile(s) left without polygons";
        bool logged = logs[0].Contains(wanted) && logs[1].Contains(wanted) && !logs[2].Contains("left without polygons");
        check("NZW2 a real zone with a tile refused in every partition is logged, reported and not cached, so every load builds and reports it; built whole, it is cached",
            loads[0] == (NavMeshOrigin.Built, 1, false) && loads[1] == (NavMeshOrigin.Built, 1, false) && loads[2] == (NavMeshOrigin.Built, 0, true) && logged,
            $"zone {zone}, the tile at ({tile.X:0}, {tile.Y:0}) refused: first load {loads[0].Item1}, {loads[0].Item2} refused, cached {loads[0].Item3}; second {loads[1].Item1}, "
            + $"{loads[1].Item2} refused, cached {loads[1].Item3}; without the refusal: {loads[2].Item1}, {loads[2].Item2} refused, cached {loads[2].Item3}; "
            + $"the engine's log: \"{logs[0]}\" | \"{logs[1]}\" | \"{logs[2]}\"");

        // NZW3: the shared cache across navmesh builders (71-75 since v0.23.2's 70). A file's header carries the settings hash, into which the
        // builder's version is folded (NavMeshCache.SettingsHash): a file another builder wrote (here: this zone's file with that field changed, as
        // the previous builder's carries a different one) is not read but built again and rewritten; the next load reads it, and the mesh read is
        // the mesh built, vertex for vertex.
        var other = new ZoneCoordinate(22, 33);
        string otherFile = cache.PathOf(other.X, other.Y);
        (NavMeshOrigin Origin, double Ms, Vector3[] Vertices, int Polygons) Load()
        {
            using var nav = new NavSystem(install, db, levels, height, cache: cache);
            var r = nav.LoadZone(other).GetAwaiter().GetResult();
            var mesh = nav.Walkability.World.Find(other)!;
            return (r.Origin, r.Milliseconds, mesh.Vertices.ToArray(), mesh.PolygonCount);
        }
        var built = Load();
        var bytes = File.ReadAllBytes(otherFile);
        uint written = BitConverter.ToUInt32(bytes, 20);
        BitConverter.GetBytes(written ^ 0x5A5A5A5Au).CopyTo(bytes, 20);   // magic, format, zone X, zone Z, building hash, then the settings hash
        File.WriteAllBytes(otherFile, bytes);
        var stale = Load();
        uint rewritten = BitConverter.ToUInt32(File.ReadAllBytes(otherFile), 20);
        var cached = Load();
        bool same = cached.Polygons == built.Polygons && cached.Vertices.AsSpan().SequenceEqual(built.Vertices);
        check("NZW3 the navmesh cache across builders: another builder's file is rebuilt, not read; rewritten, it is read back as the very mesh built",
            built.Origin == NavMeshOrigin.Built && stale.Origin == NavMeshOrigin.Built && rewritten == written && cached.Origin == NavMeshOrigin.Cache && same,
            $"zone {other} (builder {NavMeshCache.BuilderVersion}): built {built.Polygons} polygons in {built.Ms:0} ms; with another builder's settings hash: {stale.Origin} in {stale.Ms:0} ms, "
            + $"the file's hash then {(rewritten == written ? "the current one again" : "still foreign")}; next load {cached.Origin} in {cached.Ms:0} ms, {cached.Polygons} polygons, "
            + $"vertex for vertex the built mesh {same}");
    }
}

// Kenshi: Crossroads FG5. GPL-3.0-or-later; links MeitouClient (GPL-3.0-or-later).
// The host's navmesh follows the zones the population asks for, as the game's own host does (Meitou.Game GameHost.UpdateNav).
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace Crossroads.Play;

/// <summary>
/// C11 A7: what <see cref="NavCoverage"/> asks of the navmesh service: <see cref="NavSystem"/> in every host (<see cref="NavSystemZones"/>); a test's
/// own stand-in in the engine-free checks (tests/Crossroads.PlayEndToEnd/NavZoneChecks.cs).
/// </summary>
public interface INavZones
{
    /// <summary>Asks for a zone's mesh (from the cache, else built); the task completes when it is live, or faults when its build threw.</summary>
    Task<NavZoneReady> LoadZone(ZoneCoordinate zone);
    /// <summary>Whether the zone's mesh is part of the live walkable world.</summary>
    bool IsLive(ZoneCoordinate zone);
    /// <summary>Drops zones from the live world (off the tick: it republishes the combined mesh).</summary>
    void UnloadZones(IReadOnlyCollection<ZoneCoordinate> zones);
    /// <summary>The tiles a zone's build left without polygons (DotRecast refused every partition), with what refused each; none: empty.</summary>
    string[] RefusedTiles(ZoneCoordinate zone);
}

/// <summary>The host's navmesh service (<see cref="NavSystem"/>) as <see cref="INavZones"/>.</summary>
public sealed class NavSystemZones(NavSystem nav) : INavZones
{
    public Task<NavZoneReady> LoadZone(ZoneCoordinate zone) => nav.LoadZone(zone);
    public bool IsLive(ZoneCoordinate zone) => nav.Walkability.World.Contains(zone);
    public void UnloadZones(IReadOnlyCollection<ZoneCoordinate> zones) => nav.UnloadZones(zones);
    public string[] RefusedTiles(ZoneCoordinate zone) => nav.RefusedTiles.TryGetValue(zone, out var r) ? r : [];
}

/// <summary>
/// FG5 (docs/fg5-coverage.md). Up to FG4 the host built the navmesh of the zones round the squad leader once, at load, and never again: a zone the
/// population activated later ran on the open-ground stand-in, and with no zone gate the population placed residents there. This class is the host's
/// half of the game's own rule:
/// <list type="bullet">
/// <item>every zone the population asks for (<c>PopulationSystem.ActiveZones</c>, the requested set: the viewers' blocks, the player characters'
/// boxes, the towns' zones) is loaded on Meitou's navmesh builder thread (its cache, else built), as <c>LoadWantedZones</c> does: once while it is
/// wanted (C11 A7: also when its build failed, as the game's <c>NavZones</c> keeps a zone whose build threw; the zone stays out of the population's
/// zone gate and is asked for again only once it was dropped and is wanted anew, never on every step);</item>
/// <item>the population takes a zone as loaded only once its mesh is live (<see cref="IsReady"/> is its <c>PopulationSystem.ZoneGate</c>, as
/// the game sets it). Readiness changes only in <see cref="Update"/>, which the host calls between ticks, so it never changes inside a tick;</item>
/// <item>the walkers whose way crosses a zone that went live ask for their path again (<see cref="RepathCommand"/>, as <c>SendRepath</c>);</item>
/// <item>a zone nobody asked for during <see cref="CacheTicks"/>, or the oldest past <see cref="CacheZones"/>, is dropped (the game's
/// <c>NavCacheSeconds</c> and <c>NavCacheZones</c>, counted in ticks).</item>
/// </list>
/// What the population asks for is the engine's decision; nothing here keeps a zone active. C11 A7: a zone that went live with tiles its build left
/// without polygons is reported (its <c>nav-zone</c> row names them), never taken in silently.
/// </summary>
public sealed class NavCoverage(INavZones nav)
{
    public NavCoverage(NavSystem nav) : this(new NavSystemZones(nav)) { }

    /// <summary>The game's NavCacheSeconds (120 s) at 30 ticks a second.</summary>
    public const long CacheTicks = 120 * 30;
    /// <summary>The game's NavCacheZones.</summary>
    public const int CacheZones = 60;

    readonly HashSet<ZoneCoordinate> ready = [];
    readonly Dictionary<ZoneCoordinate, Task<NavZoneReady>> pending = [];
    readonly Dictionary<ZoneCoordinate, long> wanted = [];
    /// <summary>C11 A7: zones whose build failed during their current residency (not asked for again until dropped and wanted anew).</summary>
    readonly HashSet<ZoneCoordinate> failed = [];
    /// <summary>C11 A7: live zones whose build left tiles without polygons.</summary>
    readonly HashSet<ZoneCoordinate> refused = [];
    HashSet<ZoneCoordinate> unloading = [];
    Task unload = Task.CompletedTask;
    long step;

    /// <summary>Log lines for the host (zone ready, failed, dropped), drained by it.</summary>
    public readonly List<object> Events = [];
    public long Loaded, Dropped, Repaths, Failures;
    public double LoadMsMax;

    /// <summary>The population's zone gate: the zone's mesh went live before the current tick began.</summary>
    public bool IsReady(ZoneCoordinate zone) => ready.Contains(zone);
    public int ReadyCount => ready.Count;
    public int PendingCount => pending.Count;
    public IReadOnlyCollection<ZoneCoordinate> ReadyZones => ready;
    /// <summary>C11 A7: the zones whose build failed in their current residency.</summary>
    public IReadOnlyCollection<ZoneCoordinate> FailedZones => failed;
    /// <summary>C11 A7: the live zones whose build left tiles without polygons.</summary>
    public IReadOnlyCollection<ZoneCoordinate> RefusedZones => refused;

    /// <summary>Loads the zones and waits for them: before a world's first tick, behind what the game shows as its loading screen.</summary>
    public void LoadNow(IEnumerable<ZoneCoordinate> zones)
    {
        if (unloading.Count > 0) { unload.Wait(); unloading = []; }
        foreach (var zone in zones)
        {
            if (!zone.IsInsideGrid) continue;
            wanted[zone] = step;
            if (ready.Contains(zone) || failed.Contains(zone)) continue;
            var task = pending.Remove(zone, out var running) ? running : nav.LoadZone(zone);
            try { task.Wait(); } catch (AggregateException) { }
            // A zone that fails behind the loading screen fails the load, as the game's transition does (GameHost.Transition), once recorded.
            if (!Took(zone, task, null, waited: true) && task.IsFaulted) throw task.Exception!.GetBaseException();
        }
    }

    /// <summary>
    /// One step, between two ticks of <paramref name="world"/>: asks for the zones the population wants (<paramref name="wantedZones"/>, its
    /// <c>ActiveZones</c>), takes in the meshes that went live, drops stale ones.
    /// </summary>
    public void Update(IEnumerable<ZoneCoordinate> wantedZones, World world)
    {
        step++;
        if (unloading.Count > 0 && unload.IsCompleted) unloading = [];
        foreach (var zone in wantedZones)
        {
            wanted[zone] = step;
            if (ready.Contains(zone) || pending.ContainsKey(zone) || failed.Contains(zone) || unloading.Contains(zone) || !zone.IsInsideGrid) continue;
            pending[zone] = nav.LoadZone(zone);
        }

        HashSet<ZoneCoordinate>? live = null;
        if (pending.Count > 0)
        {
            foreach (var (zone, task) in pending.Where(p => p.Value.IsCompleted).ToList())
            {
                pending.Remove(zone);
                if (Took(zone, task, world.Tick, waited: false)) (live ??= []).Add(zone);
            }
        }

        // The walkers on their way through a zone that went live ask again: their path may have crossed it on the stand-in.
        if (live is not null) { world.Commands.Enqueue(new RepathCommand { Tick = world.Tick, Zones = live }); Repaths++; }

        // A failed zone nobody asked for during CacheTicks is forgotten, as the game drops it from NavZones: wanted anew, it is asked for again.
        foreach (var zone in failed.Where(z => step - wanted.GetValueOrDefault(z) > CacheTicks).ToList()) { failed.Remove(zone); wanted.Remove(zone); }

        // The game's cache rule: a zone unwanted for CacheTicks goes, and the oldest unwanted ones past CacheZones. One batch at a time, off the tick
        // (dropping republishes the combined mesh). A zone wanted now is never dropped.
        if (unloading.Count > 0 || ready.Count == 0) return;
        int idle = 0; bool expired = false;
        foreach (var zone in ready)
        {
            long at = wanted.GetValueOrDefault(zone);
            if (at == step) continue;
            idle++; expired |= step - at > CacheTicks;
        }
        if (!expired && idle <= CacheZones) return;
        var unwanted = ready.Where(z => wanted.GetValueOrDefault(z) != step).OrderBy(z => wanted.GetValueOrDefault(z)).ThenBy(z => z.X).ThenBy(z => z.Y).ToList();
        var stale = unwanted.Where(z => step - wanted.GetValueOrDefault(z) > CacheTicks).ToList();
        int over = unwanted.Count - stale.Count - CacheZones;
        if (over > 0) stale.AddRange(unwanted.Except(stale).Take(over));
        if (stale.Count == 0) return;
        foreach (var zone in stale) { ready.Remove(zone); refused.Remove(zone); wanted.Remove(zone); Dropped++; }
        unloading = [.. stale];
        unload = Task.Run(() => nav.UnloadZones(stale));
        Events.Add(new { kind = "nav-zone", state = "dropped", tick = world.Tick, zones = stale.Select(z => z.ToString()) });
    }

    /// <summary>
    /// A finished request: live (the gate opens; tiles left without polygons are named), or failed (kept out of the gate, not asked for again in this
    /// residency). True when it went live.
    /// </summary>
    bool Took(ZoneCoordinate zone, Task<NavZoneReady> task, long? tick, bool waited)
    {
        if (task.IsCompletedSuccessfully && nav.IsLive(zone))
        {
            ready.Add(zone); Loaded++;
            LoadMsMax = Math.Max(LoadMsMax, task.Result.Milliseconds);
            string[] tiles = nav.RefusedTiles(zone);
            if (tiles.Length > 0) refused.Add(zone); else refused.Remove(zone);
            Events.Add(new { kind = "nav-zone", zone = zone.ToString(), state = "ready", tick, waited, origin = task.Result.Origin.ToString(), ms = Math.Round(task.Result.Milliseconds),
                refusedTiles = tiles.Length, refusals = tiles.Length > 0 ? tiles : null });
            return true;
        }
        if (task.IsFaulted) { failed.Add(zone); Failures++; }
        Events.Add(new { kind = "nav-zone", zone = zone.ToString(), state = task.IsFaulted ? "failed" : "cancelled", tick, waited, error = task.Exception?.GetBaseException().Message });
        return false;
    }
}

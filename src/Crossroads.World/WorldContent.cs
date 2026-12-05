// Kenshi: Crossroads FG1 slice. GPL-3.0-or-later; links MeitouClient v0.17.2 (GPL-3.0-or-later).
// Headless world content and world construction, following upstream's own headless recipe (tools/Meitou.Tools/ProbeWorld.cs).
using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Gameplay;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using World = Meitou.Simulation.World;

namespace Crossroads.Play;

/// <summary>Everything read from the Kenshi installation, once per process. Read-only: nothing is written under the install.</summary>
sealed class WorldContent
{
    public required GameDatabase Db { get; init; }
    public required PopulationData Data { get; init; }
    public required IWalkability Walk { get; init; }
    public NavSystem? Nav { get; init; }
    public required double LoadMs { get; init; }
    public double NavMs { get; private set; }
    /// <summary>FG5: the navmesh follows the zones the population asks for (null without a navmesh).</summary>
    public NavCoverage? Coverage { get; private init; }
    /// <summary>
    /// Test-only control arm (CROSSROADS_TEST_COVERAGE=leader, never set outside the tests): the FG4 rule, with the stock camera focus on the squad
    /// leader, no viewers, the navmesh built once round the leader at load and no zone gate. It shows what the FG5 checks would see without the
    /// correction.
    /// </summary>
    public bool Fg4Coverage { get; set; }
    /// <summary>C11 A6: the authoritative game data this host loaded (GameDataIdentity): its base files and load order, compared with each hello's.</summary>
    public string DataIdentity { get; private init; } = "";

    public static WorldContent Load(string installRoot, string modsCfg, bool navmesh)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        ModList.UseModsCfg(modsCfg);
        var install = GameInstall.Open(installRoot);
        var order = LoadOrder.FromInstall(install);
        var db = GameDatabase.Load(order);
        var levels = WorldLevelData.Load(install, order, includeInteriors: true);
        var map = TerrainHeightmap.Open(install);
        var gate = new Lock();
        Func<float, float, float> height = (x, z) => { lock (gate) return map.HeightAt(x, z); };
        var layouts = new BuildingLayouts(db, levels.Interiors);
        var buildings = TownBuildings.Build(db, levels, layouts, (x, z) => height((float)x, (float)z));
        var biomes = BiomeMap.Create(db, WeatherAreas.Load(install));
        var data = PopulationData.Create(db, levels.Towns().ToList(), new GeneratedAppearances(db, install.Root), biomes: biomes,
            buildings: buildings, roads: levels.Roads(), townZones: levels.TownZones(), level: levels.Level);
        NavSystem? nav = null;
        if (navmesh)
        {
            ResidentRuins.Apply(db, levels, layouts);
            nav = new NavSystem(install, db, levels, height);
            nav.Walkability.Roads = data.Roads;
            data.Layouts = layouts;
            data.Sight = new Meitou.Simulation.Perception.BuildingSight(install, db, levels, layouts);
        }
        IWalkability walk = nav is null ? new OpenGroundWalkability(height) : new NavAdapter(nav.Walkability);
        return new WorldContent { Db = db, Data = data, Walk = walk, Nav = nav, LoadMs = watch.Elapsed.TotalMilliseconds, Coverage = nav is null ? null : new NavCoverage(nav),
            DataIdentity = GameDataIdentity.Of(install.Root, db.Files) };
    }

    /// <summary>
    /// Builds (or reads from Meitou's own cache) the navmesh of the 3 x 3 zones round a point, synchronously: before a world's first tick, as the
    /// game's loading screen does. Later zones arrive through <see cref="NavCoverage"/>.
    /// </summary>
    public void LoadZonesAround(Vector3 at)
    {
        if (Coverage is null) return;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Coverage.LoadNow(ZoneActivation.ZonesAround(at, 1));
        NavMs += watch.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// Path queries run inside the tick (<c>SynchronousPaths</c>, the engine's determinism-test mode): an order's path is answered in the tick
    /// that takes the order, which the accepted FG1-FG3 checks rely on. Its cost is the host tick-rate finding (docs/fg3-two-seats.md 3a): a
    /// character that asks for a path on every tick costs every tick its search. <paramref name="pathThreads"/> with
    /// CROSSROADS_PLAY_ASYNC_PATHS=1 gives a ticked world the engine's own path threads instead, as the game has: an experiment, off by default.
    /// </summary>
    public (World World, StandardSystemSet Systems) NewWorld(int threads, bool pathThreads = false)
    {
        var set = StandardSystems.Build(Data, Walk, new StandardSystemOptions
        {
            SynchronousPaths = !(pathThreads && Environment.GetEnvironmentVariable("CROSSROADS_PLAY_ASYNC_PATHS") == "1"),
            Population = new PopulationSettings { Background = false },
        });
        var world = new World(new WorldSettings { Seed = 1, Threads = threads, MinPartitionSize = 32, PublishSnapshots = false }, Walk, set.Systems);
        if (Walk is Meitou.Simulation.Locks.IDoorGate doors) world.Fixtures.Doors = doors;
        return (world, set);
    }

    public static SaveClock Clock(World world)
    {
        long minutes = checked((long)Math.Floor(world.GameHours * 60));
        return new((int)(minutes / 1440), (int)(minutes / 60 % 24), (int)(minutes % 60));
    }

    /// <summary>
    /// A commit's capture. C11 A6: a shared world's checkpoint keeps every dead body the world holds (<see cref="SaveCaptureOptions.KeepsWorldDead"/>);
    /// <paramref name="originalDeadRule"/> is the test-only diagnosis of the original's saver rule (the `capture-check` command), never a commit's.
    /// </summary>
    public SaveGame Capture(World world, LoadedSave? loaded, bool originalDeadRule = false) =>
        SaveCapture.Capture(world, Data, Clock(world), loaded, new SaveCaptureOptions { DataFiles = [.. Db.Files], KeepsWorldDead = !originalDeadRule });
}

/// <summary>One simulated world: created new for genesis, otherwise always loaded from a committed checkpoint.</summary>
sealed class LiveWorld : IDisposable
{
    public required World World { get; init; }
    public required StandardSystemSet Systems { get; init; }
    public LoadedSave? Loaded { get; init; }
    readonly WorldContent content;
    LiveWorld(WorldContent content) => this.content = content;

    /// <summary>
    /// A world loaded from a committed checkpoint. <paramref name="activate"/>: it will be ticked, so its population is prepared before the first tick.
    /// FG5: <paramref name="viewers"/> names the characters that each centre a block of active zones (<see cref="PopulationSystem.Viewers"/>); the
    /// host passes one per connected seat, or every seat's character when none is connected.
    /// </summary>
    public static LiveWorld FromSave(WorldContent content, SaveGame save, int threads, bool activate, Func<LiveWorld, IReadOnlyList<CharacterId>>? viewers = null)
    {
        // Only a world that will be ticked (activate) can take path threads; a candidate loaded for verification is never ticked.
        var (world, set) = content.NewWorld(threads, pathThreads: activate);
        try
        {
            var loaded = SaveLoader.Load(world, save, content.Data, new SaveLoadOptions { Appearances = content.Data.Appearances });
            var live = new LiveWorld(content) { World = world, Systems = set, Loaded = loaded };
            if (activate) live.Activate(viewers?.Invoke(live));
            return live;
        }
        catch { world.Dispose(); throw; }
    }

    /// <summary>
    /// FG3: <paramref name="seats"/> = 2 doubles the stock start's squad list (the Wanderer template when the start lists nobody), so the
    /// start squad has one character per seat. Everything else is the stock default start. Since the pinned engine makes a start's further squad
    /// template a squad of its own (upstream #826, as the original does), the second seat's character then joins the first squad by the player's
    /// own squad-screen commands (MoveToSquadCommand, then RemoveSquadCommand for the emptied squad), applied in the first tick.
    /// </summary>
    public static LiveWorld Genesis(WorldContent content, Guid id, int threads, int seats = 1)
    {
        var (world, set) = content.NewWorld(threads);
        try
        {
            world.ConfigureQualificationIdentity(id);
            var start = NewGameStart.Find(NewGameStart.LoadAll(content.Db), NewGameStart.DefaultName)
                ?? throw new InvalidOperationException("The stock default start is missing");
            if (seats == 2)
            {
                IReadOnlyList<Meitou.Data.Gameplay.RecordLink> one = start.Squad.Count > 0 ? start.Squad : [new(PopulationSystem.WandererSquadId, 0, 0, 0)];
                start = start with { Squad = [.. one, .. one] };
            }
            var squad = set.Population!.StartPlayer(world, start);
            var others = seats == 2 ? SquadManagement.PlayerSquads(world).Where(s => s.Id != squad.Id).ToList() : [];
            foreach (var other in others)
            {
                foreach (var member in other.Members.ToList()) world.Commands.Enqueue(new MoveToSquadCommand(member, squad.Id) { Tick = world.Tick });
                world.Commands.Enqueue(new RemoveSquadCommand(other.Id) { Tick = world.Tick });
            }
            var live = new LiveWorld(content) { World = world, Systems = set };
            live.Activate(null);
            return live;
        }
        catch { world.Dispose(); throw; }
    }

    bool activated;

    /// <summary>
    /// Prepares the population before the first tick. <paramref name="viewers"/> null: the stock single camera at the squad leader (genesis).
    /// Otherwise each viewer centres its own block (FG5), and the stock camera focus is not told: it would move no zones.
    /// The navmesh round each viewer, and of every zone the population then asks for, is waited for here, as behind the game's loading screen; the
    /// population takes a zone only once its mesh is ready (the zone gate, as the game sets it).
    /// </summary>
    void Activate(IReadOnlyList<CharacterId>? viewers)
    {
        activated = true;
        var population = Systems.Population!;
        if (content.Fg4Coverage) viewers = null;
        else if (content.Coverage is { } coverage) population.ZoneGate = coverage.IsReady;
        // C11 A3: a world whose every seat's character is dead has an empty player squad and no leader; the population's focus then names the squad's
        // saved place, which with viewers (FG5) moves no zones: such a world makes no simulation focus of its own.
        var at = Leader.IsNone ? World.Squads.Find(World.Player.Squad)?.Position ?? Vector3.Zero : LeaderPosition(next: true);
        if (viewers is null)
        {
            content.LoadZonesAround(at);
            World.Commands.Enqueue(new FocusCommand(at) { Tick = World.Tick });
        }
        else
        {
            population.Viewers = viewers;
            foreach (var id in viewers) content.LoadZonesAround(World.Characters.Next[id.Slot].Position);
            if (viewers.Count > 0) at = World.Characters.Next[viewers[0].Slot].Position;
        }
        bool ready = false;
        for (int i = 0; i < 400 && !ready; i++)
        {
            ready = World.PreparePopulation(at);
            if (!ready && !content.Fg4Coverage && content.Coverage is { } waiting) waiting.LoadNow(population.ActiveZones);
        }
        if (!ready) throw new InvalidOperationException("The saved population did not activate");
    }

    public CharacterId Leader => World.Squads.Find(World.Player.Squad)?.Leader ?? CharacterId.None;
    public Vector3 LeaderPosition(bool next = false) =>
        Leader.IsNone ? World.Squads.Find(World.Player.Squad)?.Position ?? Vector3.Zero
        : next ? World.Characters.Next[Leader.Slot].Position : World.Characters.Previous[Leader.Slot].Position;

    /// <summary>
    /// One simulation tick. World.RunTick advances the game clock itself by one tick of game time; FG1 added the same amount again here,
    /// so the host's clock ran at twice game speed (FG2 finding). The game's own session sets the clock before each tick instead.
    /// </summary>
    public void Tick()
    {
        // FG5: between two ticks, the navmesh follows what the population asked for at its last look (NavCoverage).
        if (activated && !content.Fg4Coverage && content.Coverage is { } coverage) coverage.Update(Systems.Population!.ActiveZones, World);
        World.RunTick();
    }

    public IEnumerable<int> Alive()
    {
        for (int s = 0; s < World.Characters.HighWater; s++)
            if (World.Characters.Previous[s].Alive && World.Characters.Cold(s) is not null) yield return s;
    }

    public (string Status, CharacterId Id) Resolve(QualificationPerson person, bool next = false)
    {
        var found = new List<CharacterId>();
        var hot = next ? World.Characters.Next : World.Characters.Previous;
        for (int s = 0; s < World.Characters.HighWater; s++)
            if (hot[s].Alive && World.Characters.Cold(s)?.QualificationPerson == person) found.Add(new(s, hot[s].Generation));
        return found.Count switch { 0 => ("Unresolved", CharacterId.None), 1 => ("Resolved", found[0]), _ => ("Ambiguous", CharacterId.None) };
    }

    public SaveGame Capture(bool originalDeadRule = false) => content.Capture(World, Loaded, originalDeadRule);

    public void Dispose()
    {
        World.Dispose();
        foreach (var system in World.Systems) (system as IDisposable)?.Dispose();
    }
}

// Kenshi: Crossroads FG1 slice. GPL-3.0-or-later.
// The authoritative host: one continuously ticking real Kenshi world.
// FG3: two invitation-bound seats, one Move in flight per person, and a joint commit of the operations in flight (docs/fg3-two-seats.md).
// Sequence and acknowledgment rule: REVISED-PROPOSAL.md section 3.3. `admitted` is provisional; a receipt or the status
// Accepted / RecoveredAccepted / Duplicate is sent only after the witness head equals the published candidate.
// C11 NPC lifecycle (docs/c11-npc-lifecycle.md): every tick the lifecycle ledger classifies who entered, died in or left the live world; frames
// carry each person's life state, the interest they cover and the recent events; replicas ask for the bodies they lack and get each person in the
// game's own save format. All of it observes the live world; none of it changes the world or any durable record.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
using System.Threading.Channels;
using Crossroads.Protocol;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

sealed partial class PlayHost : IDisposable
{
    // FG2: the replica runs no simulation of its own, so everything it can see must come from here. 4 km round the seat's character
    // covers the active zones; a character outside it is not streamed and stands still on the replica.
    public const float InterestRadius = 40000;
    public const float MinMove = 12, MaxMove = 600;
    const string Actor = "fixture-authority";
    const int WitnessCheckTicks = 150;   // 5 s at 30 Hz

    readonly WorldContent content;
    readonly DurableWorld durable;
    readonly Guid world;
    readonly Seat[] seats;
    readonly int threads;
    readonly Action<string> fault;
    readonly object gate = new();
    readonly HashSet<Peer> peers = [];
    readonly List<Subscriber> subscribers = [];
    /// <summary>C11 A4: a control connection silent this long is lost (PlayWire.Silence).</summary>
    readonly double heartbeatSilence = PlayWire.Silence();
    readonly Dictionary<QualificationPerson, int> attempts = [];
    readonly CancellationTokenSource failed = new();
    Exception? failure;
    LiveWorld live;
    Guid execution = Guid.NewGuid();
    // FG3: the operations in flight, in host admission order. Together they are the commit group. Sealed by the first arrival.
    readonly List<Flight> flights = [];
    bool groupSealed;
    long admissions;
    byte[]? checkpointBytes; string? checkpointDigest;
    // C11: the lifecycle ledger of the current execution, and the replicas' requests for bodies (read on the state connections, served in Step).
    readonly LifecycleLedger ledger = new();
    readonly ConcurrentQueue<(Subscriber Subscriber, ulong[] Numbers)> describeQueue = new();
    readonly List<(Subscriber Subscriber, ulong[] Numbers)> describeCarry = [];   // host thread only
    readonly Dictionary<string, RaceData?> describeRaces = new(StringComparer.Ordinal);
    long described, describeAbsent, describeFailed, describeRequests, describeBytes; double describeMs;
    /// <summary>C11 test control only (CROSSROADS_TEST_LIFECYCLE=1, never set outside the tests): the folder its commands are read from.</summary>
    readonly string? testControlDir;
    /// <summary>C11 A6, test-only (`omit-next-capture`): persons the next commit's check treats as left out of its capture, to show it refuses.</summary>
    readonly HashSet<ulong> omitNextCapture = [];
    long testPoll;
    const int DescriptionsPerTick = 24;
    long sinceWitness, npcMoves; Vector3[]? npcBaseline;
    readonly List<double> tickMs = [];
    // FG3: the whole step under the host gate (tick, operations, witness check, stream), and the real tick rate, per report window.
    readonly List<double> stepMs = [];
    long windowStarted = Stopwatch.GetTimestamp(), windowTicks, windowHolds; double windowHoldMs;
    long frameBytes, frames;

    sealed record Flight(long Sequence, QualificationOperation Operation, CharacterId Id, Vector3 Target, Vector3 From, long Deadline)
    {
        public required Peer Peer; public required Request Request;   // the connection that gets the answer; replaced when the owner asks again
        public int MovedTicks, BestRun, Run, Still; public Vector3 Last = From; public long Started = Stopwatch.GetTimestamp();
        public List<float[]> Path = [];
        public bool Arrived; public long ArrivalTick, ArrivedStamp;
        /// <summary>C11 A3: a co-op action (PlayHost.Coop.cs); null for a Move. `Arrived` then means the action has ended.</summary>
        public ActionState? Action;
        /// <summary>C11 A3: the host tick the operation was admitted at.</summary>
        public long StartTick = -1;
    }

    /// <summary>A seat: one invitation, one person, at most one connection. The binding is the instance's and never moves between seats.</summary>
    public sealed record SeatConfig(string Player, string Invite, ulong? Person);
    sealed class Seat(string player, string invite)
    {
        public string Player = player, Invite = invite; public QualificationPerson Person; public Peer? Peer;
        // C11 A3 (persistent player seats, PlayHost.Seats.cs): what the seat's character is (SeatLive, SeatDead, SeatDeceased, SeatMissing), its name,
        // the tick it died in this execution, the tick its body went, the revision that first committed its death, and where it was last seen.
        public string Character = SeatLive; public string? Name; public long DiedTick = -1, GoneTick = -1, DeathRevision = -1; public Vector3? LastAt;
    }

    // Test-only stream faults (CROSSROADS_PLAY_STREAM, comma separated): skip (one frame in four is never sent), burst (ten frames held,
    // then delivered together), stale (frames that must be refused: an old tick, a repeated tick, another execution, another world, an older revision;
    // every position in them is displaced by 500 units so an applied one cannot go unnoticed).
    readonly HashSet<string> streamFaults;
    readonly bool trace;
    readonly List<byte[]> held = [];
    Guid previousExecution;
    long skippedFrames, delayedFrames, poisonedFrames;
    int lastStreamed;
    readonly Dictionary<ulong, (long Tick, Vector3 At)> streamedAt = [];   // test-only control arm (jump-rule 1: the record before the correction)
    // C11 A6 closure: the test trace's record of one-tick steps, observed after every engine tick (TickWorld); jumpLegacy: the control arm.
    readonly HostSteps hostSteps = new();
    bool jumpLegacy;

    readonly SeatConfig[] seatConfig;

    public PlayHost(WorldContent content, DurableWorld durable, Guid world, SeatConfig[] seats, int threads, Action<string> fault, string? streamFaults = null, bool trace = false,
        string? testControlDir = null)
    {
        this.content = content; this.durable = durable; this.world = world; this.threads = threads; this.fault = fault; this.testControlDir = testControlDir;
        if (seats.Length is < 1 or > 2 || seats.Select(s => s.Player).Distinct().Count() != seats.Length || seats.Select(s => s.Invite).Distinct().Count() != seats.Length
            || seats.Any(s => s.Invite.Length < 16) || seats.Where(s => s.Person is not null).Select(s => s.Person).Distinct().Count() != seats.Count(s => s.Person is not null))
            throw new ArgumentException("Seats need distinct names, distinct invitations and distinct persons");
        seatConfig = seats; this.seats = [.. seats.Select(s => new Seat(s.Player, s.Invite))];
        this.streamFaults = [.. (streamFaults ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        this.trace = trace;
        ReplicaBodies.CheckHost();   // C11: the save format's character writer is where the describe service expects it
        live = Load();
        // Zone builds from here on share the processor with the ticking world, as in the game once its loading screen is gone.
        if (content.Nav is { } nav) nav.Covered = false;
    }

    #region Coverage

    // FG5 (docs/fg5-coverage.md): the active world is centred by viewers, not by the squad leader. Each connected seat's character is a viewer of its
    // own (PopulationSystem.Viewers, the multi-seat coverage extension); with no seat connected, every seat's character is (the unattended world keeps
    // progressing round each player's character). Nothing here depends on one seat: a seat's coverage is its own character's position.
    IReadOnlyList<CharacterId> viewers = [];
    string[] viewerSeats = [];
    bool unattended = true;

    // A seat's person in a world being loaded (Seat.Person is filled in once the load is checked): the recorded one, or the squad leader's for an
    // FG1/FG2 instance.
    QualificationPerson? PersonOf(int seat, LiveWorld w) =>
        seats[seat].Person != default ? seats[seat].Person
        : seatConfig[seat].Person is { } number ? new QualificationPerson(world, number) : w.Leader.IsNone ? null : w.World.Characters.Cold(w.Leader.Slot)?.QualificationPerson;

    (CharacterId[] Ids, string[] Seats, bool Unattended) ViewersOf(LiveWorld w)
    {
        int[] connected = [.. Enumerable.Range(0, seats.Length).Where(i => seats[i].Peer is not null)];
        bool none = connected.Length == 0;
        var chosen = new List<(CharacterId, string)>();
        // C11 A3: only a living character centres coverage. A seat whose character has died (its corpse, or nothing after a load) is no viewer: a
        // characterless seat makes no simulation focus of its own.
        foreach (int i in none ? Enumerable.Range(0, seats.Length) : connected)
            if (PersonOf(i, w) is { } person && w.Resolve(person, next: true) is { Status: "Resolved" } body && w.World.Characters.Cold(body.Id.Slot) is { } c && !ReplicaBodies.IsDead(c))
                chosen.Add((body.Id, seats[i].Player));
        return ([.. chosen.Select(c => c.Item1)], [.. chosen.Select(c => c.Item2)], none);
    }

    /// <summary>Gives the live world the viewers the seats call for now: at load, at every join and every departure. Under the host gate.</summary>
    void Reseat(string reason)
    {
        if (content.Fg4Coverage) return;   // the test-only control arm keeps the FG4 rule (Step)
        var (ids, names, none) = ViewersOf(live);
        if (ids.SequenceEqual(viewers) && none == unattended) return;
        viewers = ids; viewerSeats = names; unattended = none;
        live.Systems.Population!.Viewers = ids;
        var w = live.World;
        Log(new { kind = "coverage-viewers", reason, tick = w.Tick, unattended = none, viewers = ids.Select((id, i) => new { seat = names[i], slot = id.Slot,
            at = new[] { MathF.Round(w.Characters.Previous[id.Slot].Position.X), MathF.Round(w.Characters.Previous[id.Slot].Position.Z) },
            zone = WorldLayout.ZoneOf(w.Characters.Previous[id.Slot].Position.X, w.Characters.Previous[id.Slot].Position.Z).ToString() }) });
    }

    IReadOnlyCollection<ZoneCoordinate>? lastLoaded;
    readonly Dictionary<int, SiteStatus> siteStatus = [];

    /// <summary>
    /// Evidence of what the engine decided, logged when it changes: the loaded zones (world.LoadedZones, replaced at each population look), the towns
    /// loaded and unloaded, and the navmesh zones. Reads only.
    /// </summary>
    void ObserveCoverage()
    {
        var w = live.World; var population = live.Systems.Population!;
        foreach (var e in content.Coverage?.Events ?? []) Log(e);
        content.Coverage?.Events.Clear();
        if (viewers.Any(id => !w.Characters.IsAlive(id))) Reseat("viewer-gone");
        if (ReferenceEquals(w.LoadedZones, lastLoaded) || w.LoadedZones is not { } loaded) return;
        var before = lastLoaded ?? [];
        string[] added = [.. loaded.Except(before).Select(z => z.ToString()).Order()], removed = [.. before.Except(loaded).Select(z => z.ToString()).Order()];
        lastLoaded = loaded;
        var towns = new List<object>();
        foreach (var site in content.Data.Sites)
        {
            var status = population.StatusOf(site.Index);
            if (siteStatus.TryGetValue(site.Index, out var was) ? was == status : status == SiteStatus.Unloaded) { siteStatus[site.Index] = status; continue; }
            siteStatus[site.Index] = status;
            towns.Add(new { site = site.Index, name = site.Town.Name, zone = site.Zone.ToString(), cover = site.Coverage.Select(z => z.ToString()), status = status.ToString(), people = TownPeople(site.Index) });
        }
        if (added.Length == 0 && removed.Length == 0 && towns.Count == 0) return;
        Log(new { kind = "zones-changed", tick = w.Tick, added, removed, loaded = loaded.Count, requested = population.ActiveZones.Count, towns,
            centres = Centres() });
    }

    // The persons of a town's own squads: the live members while it is loaded, the members its platoons keep (StoredSquad) while it is not. A town
    // made again must be made of the same persons (PopulationStored).
    ulong[] TownPeople(int site)
    {
        var w = live.World; var people = new List<ulong>();
        foreach (var platoon in w.Platoons.All)
        {
            if (platoon.Origin != site) continue;
            if (platoon.Stored is { } stored) people.AddRange(stored.Members.Select(m => m.Cold.QualificationPerson?.Number ?? 0));
            else if (w.Squads.Find(platoon.SquadId) is { } squad)
                foreach (var m in squad.Members)
                    if (w.Characters.IsAlive(m) && w.Characters.Cold(m.Slot)?.QualificationPerson is { } p) people.Add(p.Number);
        }
        people.Sort();
        return [.. people];
    }

    // The persons the engine holds out of the world, kept for their squad's return when their zones are active again: the members of a platoon's
    // StoredSquad (a squad the population made, unloaded), the living members of a platoon the checkpoint holds and that has no squad in the world
    // now (SavedPlatoon, rebuilt from its saved characters, person key included), and the squads an unloaded wild site keeps (KeepWild). A region
    // visited again must bring back these same persons.
    ulong[] HeldPeople()
    {
        var held = new List<ulong>();
        foreach (var p in live.World.Platoons.All)
        {
            if (p.Stored is { } stored) held.AddRange(stored.Members.Select(m => m.Cold.QualificationPerson?.Number ?? 0));
            else if (p.Saved is { } saved && p.SquadId < 0)
                held.AddRange(saved.Members.Where(m => !m.Dead && !m.Gone).Select(m => SavedPerson(m.Source)?.Number ?? 0));
        }
        var population = live.Systems.Population!;
        for (int site = 0; site < population.WildSites.Count; site++)
            foreach (var kept in population.KeptWildOf(site)) held.AddRange(kept.Stored.Members.Select(m => m.Cold.QualificationPerson?.Number ?? 0));
        return [.. held.Where(n => n > 0).Order()];
    }

    // Each viewer's block centre as the engine holds it, by seat.
    object[] Centres()
    {
        var centres = live.Systems.Population!.ViewerCentres;
        return [.. viewers.Select((id, i) => (object)new { seat = viewerSeats[i], centre = centres.TryGetValue(id, out var c) ? c.ToString() : null })];
    }

    // Per report window: for each seat, the non-player characters in the zones of its block (its viewer's 3 x 3, or its own zone when it is not a
    // viewer), how many are awake (not dormant), how many moved and how many asked for a path since the last report.
    // C11 A6 (W2.1's causal measures): with each NPC's path cursor and goal, and its AI's goal and plan step, so a window can tell an NPC carrying out
    // a plan it holds (cursor on, nearer its goal), one that planned again (a new request), the decision system choosing (a goal taken up anew, a
    // plan step changed), and one holding a path that neither moves nor advances (stuck) from one that simply rests.
    // C11 A6 closure (W2.1 clause b, owner decision of 2026-11-26): with each NPC's think record (ThinkMeter, from the engine's AiMind.Observed) and
    // the seats whose region held it (bit i: seat i), so a window counts a region's evaluations only by NPCs that were in that region at both ends.
    readonly record struct RegionMark(int Generation, Vector3 At, long Request, byte Task, int Cursor, Vector2 Goal, long GoalTick, int GoalType, int Step,
        ThinkMark Think, int In);
    readonly Dictionary<int, RegionMark> regionBaseline = [];
    /// <summary>
    /// C11 A6 diagnosis (test-only, CROSSROADS_TEST_REGION_TRACE=1): each report window, every NPC of each seat's region that moved, with what its AI
    /// decided and what its walk holds (`region-trace`), for the W2.1 investigation. Off: nothing is logged.
    /// </summary>
    static readonly bool RegionTrace = Environment.GetEnvironmentVariable("CROSSROADS_TEST_REGION_TRACE") == "1";
    object Regions() => Regions(live);
    object Regions(LiveWorld lw)
    {
        var w = lw.World; var centres = lw.Systems.Population!.ViewerCentres;
        var result = new List<object>();
        // Each seat's region now (null: the seat has no resolved character), for the counts and for the next window's membership bits.
        var regionOf = new Func<ZoneCoordinate, bool>?[seats.Length];
        int thinkEvery = ThinkMeter.ThinkEvery(w);
        for (int i = 0; i < seats.Length; i++)
        {
            if (seats[i].Person == default || lw.Resolve(seats[i].Person) is not { Status: "Resolved" } body) continue;
            var at = w.Characters.Previous[body.Id.Slot].Position;
            int v = Array.IndexOf(viewers.ToArray(), body.Id);
            ZoneCoordinate? centre = v >= 0 && centres.TryGetValue(body.Id, out var c) ? c : null;
            var own = WorldLayout.ZoneOf(at.X, at.Z);
            bool InRegion(ZoneCoordinate z) => centre is { } k ? Math.Abs(z.X - k.X) <= 1 && Math.Abs(z.Y - k.Y) <= 1 : z == own;
            regionOf[i] = InRegion;
            int npcs = 0, awake = 0, moved = 0, asked = 0, walking = 0, retasked = 0, advanced = 0, decided = 0, stuck = 0;
            // C11 A6 closure: the AI's evaluations (ThinkMeter) of the NPCs in this region at both ends of the window: evaluated (retained their goal,
            // or took one up anew: changed), ineligible (a held turn, or unable to evaluate at an end), stalled (able to at both ends, no held turn, no
            // evaluation in the whole window); entered = in the region now but not at the last report (their evaluations may have been elsewhere: not
            // counted for the region); unpaired = another character or a new mind since the last report.
            int minds = 0, eligible = 0, throughout = 0, retained = 0, changed = 0, ineligible = 0, stalled = 0, entered = 0, unpaired = 0;
            long evaluations = 0, turns = 0, heldTurns = 0, goalTakeUps = 0, lastEvaluation = -1;
            var stalledPeople = new List<ulong>();
            var people = new List<ulong>();
            List<object>? trace = RegionTrace ? [] : null;
            Dictionary<string, int>? still = RegionTrace ? [] : null;
            foreach (int s in lw.Alive())
            {
                var cold = w.Characters.Cold(s)!; var hot = w.Characters.Previous[s];
                if (cold.IsPlayer || !InRegion(WorldLayout.ZoneOf(hot.Position.X, hot.Position.Z))) continue;
                npcs++;
                if (cold.QualificationPerson is { } p) people.Add(p.Number);
                if (!hot.Dormant) awake++;
                if (hot.Velocity.LengthSquared() > 0.01f) walking++;
                var think = ThinkMeter.Mark(w, s);
                if (think.Mind is not null) { minds++; lastEvaluation = Math.Max(lastEvaluation, think.LastEvaluation); }
                if (think.Eligible) eligible++;
                if (!regionBaseline.TryGetValue(s, out var tb) || (tb.In & (1 << i)) == 0) { if (think.Mind is not null) entered++; }
                else if (think.Mind is not null)
                {
                    var (cls, e, t, h, g) = ThinkMeter.Classify(tb.Think, think);
                    if (cls is ThinkClass.Unpaired or ThinkClass.NoMind) unpaired++;
                    else
                    {
                        throughout++; evaluations += e; turns += t; heldTurns += h; goalTakeUps += g;
                        if (cls == ThinkClass.Retained) retained++;
                        else if (cls == ThinkClass.Changed) changed++;
                        else if (cls == ThinkClass.Ineligible) ineligible++;
                        else { stalled++; if (stalledPeople.Count < 20) stalledPeople.Add(think.Person); }
                    }
                }
                if (regionBaseline.TryGetValue(s, out var b) && b.Generation == hot.Generation)
                {
                    bool m = Vector3.Distance(b.At, hot.Position) > 1, q = b.Request != cold.PathRequest;
                    if (m) moved++;
                    if (q) asked++;
                    if (b.Task != hot.Task) retasked++;
                    // Advanced: moved along a plan it holds (the same request, its path cursor on, or nearer the same goal) or one it asked for anew.
                    float toGoal = Vector2.Distance(new(hot.Position.X, hot.Position.Z), hot.Goal), toGoalWas = Vector2.Distance(new(b.At.X, b.At.Z), b.Goal);
                    bool onPath = !q && (hot.PathCursor > b.Cursor || (hot.Goal == b.Goal && toGoal < toGoalWas - 1));
                    if (m && (q || onPath)) advanced++;
                    // Decided: the decision system took a goal up anew or changed the plan's step since the last report.
                    if (cold.Ai is { } ai && (ai.GoalTick != b.GoalTick || (int)(ai.Goal?.Task.Type ?? 0) != b.GoalType || (int)ai.Step != b.Step)) decided++;
                    // Stuck (diagnostic): holding a path, short of its goal, awake and up, yet neither moved, nor advanced its cursor, nor asked again.
                    if (!m && !q && (hot.Flags & (ushort)MoveFlags.HasPath) != 0 && hot.PathCursor == b.Cursor && toGoal > MovementSystem.ArriveRadius
                        && !hot.Dormant && !ReplicaBodies.IsDead(cold) && cold.Medical is not { Incapacitated: true }) stuck++;
                    if (trace is not null && m && trace.Count < 80)
                    {
                        var squad = w.Squads.All.FirstOrDefault(x => x.Id == cold.SquadId);
                        var platoon = squad is { PlatoonId: >= 0 } ? w.Platoons.Find(squad.PlatoonId) : null;
                        trace.Add(new { person = cold.QualificationPerson?.Number ?? 0, cold.Name, squad = cold.SquadId, leader = squad is not null && squad.Leader.Slot == s,
                            task = ((CharacterTask)hot.Task).ToString(), taskWas = ((CharacterTask)b.Task).ToString(), goal = cold.Ai?.Goal?.Task.Type.ToString(), step = cold.Ai?.Step.ToString(),
                            held = cold.Ai is { } mind ? $"{mind.HeldScore.Type}:{mind.HeldScore.Score:0.###}" : null, package = squad?.Ai?.Current?.Id,
                            hasPath = (hot.Flags & (ushort)MoveFlags.HasPath) != 0, cursor = hot.PathCursor, pathLength = cold.Path.Length, provisional = cold.PathExact < cold.Path.Length,
                            asked = q, request = cold.PathRequest, failed = cold.PathFailed, speed = MathF.Round(hot.Velocity.Length(), 2),
                            toGoal = MathF.Round(Vector2.Distance(new(hot.Position.X, hot.Position.Z), hot.Goal)), platoonTarget = platoon?.Target, platoonState = platoon?.State.ToString(),
                            from = new[] { MathF.Round(b.At.X), MathF.Round(b.At.Z) }, at = new[] { MathF.Round(hot.Position.X), MathF.Round(hot.Position.Z) } });
                    }
                    else if (still is not null && !m) { string k = ((CharacterTask)hot.Task).ToString(); still[k] = still.GetValueOrDefault(k) + 1; }
                }
            }
            people.Sort();
            if (trace is not null) Log(new { kind = "region-trace", tick = w.Tick, seat = seats[i].Player, centre = centre?.ToString(), npcs, moved, asked, retasked, advanced, decided, stuck, movers = trace, stillByTask = still });
            result.Add(new { seat = seats[i].Player, connected = seats[i].Peer is not null, viewer = v >= 0, centre = centre?.ToString(), zone = own.ToString(),
                at = new[] { MathF.Round(at.X), MathF.Round(at.Z) }, dormant = w.Characters.Previous[body.Id.Slot].Dormant, npcs, awake, walking, moved, asked, retasked,
                advanced, decided, stuck,
                think = new { every = thinkEvery, minds, eligible, throughout, evaluated = retained + changed, retained, changed, ineligible, stalled, entered, unpaired,
                    evaluations, turns, heldTurns, goalTakeUps, lastEvaluation, stalledPeople },
                people });
        }
        regionBaseline.Clear();
        foreach (int s in lw.Alive())
        {
            var hot = w.Characters.Previous[s]; var cold = w.Characters.Cold(s)!;
            var zone = WorldLayout.ZoneOf(hot.Position.X, hot.Position.Z);
            int inRegions = 0;
            for (int i = 0; i < seats.Length; i++) if (regionOf[i] is { } inRegion && inRegion(zone)) inRegions |= 1 << i;
            regionBaseline[s] = new RegionMark(hot.Generation, hot.Position, cold.PathRequest, hot.Task, hot.PathCursor, hot.Goal, cold.Ai?.GoalTick ?? -1,
                (int)(cold.Ai?.Goal?.Task.Type ?? 0), (int)(cold.Ai?.Step ?? 0), ThinkMeter.Mark(w, s), inRegions);
        }
        return result;
    }

    // Overlap evidence: every person key is held by exactly one live body, and no body is in two squads' member lists.
    (int Duplicates, int Shared) Uniqueness()
    {
        var w = live.World;
        int duplicates = live.Alive().Select(s => w.Characters.Cold(s)!.QualificationPerson).Where(p => p is not null).GroupBy(p => p).Count(g => g.Count() > 1);
        int shared = w.Squads.All.SelectMany(q => q.Members).GroupBy(m => m).Count(g => g.Count() > 1);
        return (duplicates, shared);
    }

    #endregion

    LiveWorld Load()
    {
        var watch = Stopwatch.StartNew();
        var loaded = LiveWorld.FromSave(content, durable.ReadFresh().Save, threads, activate: true, viewers: w => ViewersOf(w).Ids);
        var classified = new (string Character, string Evidence, string? Name, long Revision)[seats.Length];
        try
        {
            if (loaded.World.QualificationWorld != world) throw new QualificationRecoveryRequired("Restored identity/allocator invalid");
            RequireKeys(loaded);
            // C11 A3 (persistent player seats, PlayHost.Seats.cs): every seat's person is either exactly one live player character of this world or a
            // committed death (the character's own record saved dead, or the committed seat record); anything else is refused as before. A seat
            // without a recorded person (an FG1/FG2 instance) is the one this process bound, else the squad leader's, as it was: it has no record a
            // death could be confirmed by, so it needs a live leader.
            var record = ReadSeatRecord(loaded.Loaded!.Source);
            if (record.Keys.Any(k => !seats.Any(s => s.Player == k))) throw new QualificationRecoveryRequired("The committed seat record names a seat this instance does not have");
            for (int i = 0; i < seats.Length; i++)
            {
                QualificationPerson person;
                if (seats[i].Person != default) person = seats[i].Person;
                else if (seatConfig[i].Person is { } number) person = new QualificationPerson(world, number);
                else if (!loaded.Leader.IsNone && loaded.World.Characters.Cold(loaded.Leader.Slot)?.QualificationPerson is { } leader) person = leader;
                else throw new QualificationRecoveryRequired("The committed world has no identified player character");
                classified[i] = ClassifySeat(seats[i].Player, person, loaded, record);
                seats[i].Person = person;
            }
            if (seats.Select(s => s.Person).Distinct().Count() != seats.Length) throw new QualificationRecoveryRequired("Two seats resolve to one person");
            // A world with a live seat has a squad leader that is a player character with a person key; a world whose every seat is characterless
            // may have none (the player's squad is empty).
            if (classified.Any(c => c.Character == SeatLive) && (loaded.Leader.IsNone || loaded.World.Characters.Cold(loaded.Leader.Slot)?.QualificationPerson is null))
                throw new QualificationRecoveryRequired("The committed world has no identified player character");
        }
        catch { loaded.Dispose(); throw; }
        for (int i = 0; i < seats.Length; i++)
        {
            var (character, evidence, name, revision) = classified[i];
            seats[i].Character = character; seats[i].Name = name; seats[i].DiedTick = -1; seats[i].GoneTick = -1; seats[i].DeathRevision = character == SeatDeceased ? revision : -1;
            seats[i].LastAt = null;
            if (character == SeatDeceased)
                Log(new { kind = "seat-deceased-at-load", seat = seats[i].Player, person = seats[i].Person.Number, name, revision, evidence, loadedRevision = durable.Current.Checkpoint.Revision,
                    detail = "the seat stays without a living character: it may join and watch; every order is refused; nothing is made for it" });
        }
        ledger.Start(loaded.World, world, LifecycleLedger.PersonsOf(loaded.Loaded!.Source));
        while (describeQueue.TryDequeue(out _)) { }
        CoopReset();
        var seatAt = loaded.Leader.IsNone ? default : loaded.World.Characters.Next[loaded.Leader.Slot];
        // FG5: the viewers this world was prepared with (FromSave asked ViewersOf); the observation state starts again with the new world.
        (var ids, viewerSeats, unattended) = ViewersOf(loaded);
        viewers = content.Fg4Coverage ? [] : ids; lastLoaded = null; siteStatus.Clear(); regionBaseline.Clear();
        if (content.Fg4Coverage) viewerSeats = [];
        Log(new { kind = "world-loaded", revision = durable.Current.Checkpoint.Revision, durable.Current.Digest, execution,
            characters = loaded.Alive().Count(), ms = Math.Round(watch.Elapsed.TotalMilliseconds), navMs = Math.Round(content.NavMs),
            seat = loaded.Leader.IsNone ? null : new[] { seatAt.Position.X, seatAt.Position.Y, seatAt.Position.Z, seatAt.Yaw }, seats = seats.Select(s => SeatRecord(loaded, s)),
            seatStates = SeatStates(), playerCharacters = loaded.Alive().Count(x => loaded.World.Characters.Cold(x) is { IsPlayer: true }), next = loaded.World.QualificationNext,
            format = durable.Current.Checkpoint.Version,
            pathsInTick = loaded.World.Systems.OfType<MovementSystem>().First().Paths.IsSynchronous,
            bodies = ReceiptBodies(loaded), down = DownBodies(loaded),
            lifecycle = new { watermark = ledger.Watermark, inWorld = ledger.InWorld, testControl = testControlDir is not null,
                deadInWorld = loaded.Alive().Where(x => loaded.World.Characters.Cold(x) is { QualificationPerson: not null } c && ReplicaBodies.IsDead(c))
                    .Select(x => loaded.World.Characters.Cold(x)!.QualificationPerson!.Value.Number).Order() },
            coverage = new { mode = content.Fg4Coverage ? "fg4-leader" : "seats", unattended, viewers = viewerSeats, loaded = loaded.World.LoadedZones?.Select(z => z.ToString()).Order(), navZones = content.Coverage?.ReadyCount,
                centres = viewers.Select((id, i) => new { seat = viewerSeats[i], centre = loaded.Systems.Population!.ViewerCentres.TryGetValue(id, out var c) ? c.ToString() : null }),
                regions = Regions(loaded) } });
        return loaded;
    }

    // The host fences if any live player-faction character lacks a person key.
    /// <summary>
    /// The living persons with a key that a capture did not save, each described for diagnosis: number, name, player or not, squad and faction,
    /// the save platoon it was made from (and that member's state), held or carried, dead.
    /// </summary>
    static MissingPerson[] MissingFromCapture(LiveWorld live, IReadOnlyCollection<QualificationPerson> saved)
    {
        var w = live.World; var table = w.Characters; var set = saved as ISet<QualificationPerson> ?? saved.ToHashSet();
        var found = new List<MissingPerson>();
        foreach (int s in live.Alive())
        {
            if (table.Cold(s) is not { QualificationPerson: { } key } cold || set.Contains(key)) continue;
            var at = table.Next[s].Position;
            string link = cold.Save is { } l
                ? $"save platoon '{l.PlatoonName}' slot {l.Slot}" + (w.Saved?.MemberOf(l) is { } m ? $" (member gone {m.Gone}, dead {m.Dead}, live {(m.Live.IsNone ? "none" : m.Live.Slot.ToString(System.Globalization.CultureInfo.InvariantCulture))}, kept {m.Cold is not null})" : " (no member)")
                : "made in play";
            bool dead = ReplicaBodies.IsDead(cold);
            var squad = w.Squads.All.FirstOrDefault(q => q.Id == cold.SquadId);
            bool squadAlive = squad is not null && squad.Members.Any(m => table.IsAlive(m) && table.Cold(m.Slot) is { } c && !ReplicaBodies.IsDead(c));
            found.Add(new(s, key,
                $"{key.Number} {cold.Name}{(cold.IsPlayer ? " (player)" : "")} squad {cold.SquadId}{(squad is null ? " (gone)" : squadAlive ? "" : " (no one alive)")} faction {cold.Faction}, {link}, held {cold.InSomething}, carried {!cold.CarriedBy.IsNone}, dead {dead}, at {at.X:0},{at.Z:0}"));
        }
        return [.. found];
    }

    /// <summary>A person in the world (alive or a body) with a key that a capture did not save, described for diagnosis.</summary>
    sealed record MissingPerson(int Slot, QualificationPerson Person, string Text)
    {
        public override string ToString() => Text;
    }

    static void RequireKeys(LiveWorld w)
    {
        foreach (int s in w.Alive())
            if (w.World.Characters.Cold(s) is { IsPlayer: true, QualificationPerson: null } cold)
                throw new QualificationRecoveryRequired("Live player character without a person key: " + cold.Name);
    }

    static void Log(object line) => Console.WriteLine(Wire.Encode(line));

    // A seat's character as the world holds it: seat, person number, position, facing.
    static object SeatRecord(LiveWorld w, Seat s)
    {
        var body = w.Resolve(s.Person, next: true);
        if (body.Status != "Resolved") return new { seat = s.Player, person = s.Person.Number, at = Array.Empty<float>() };
        var hot = w.World.Characters.Next[body.Id.Slot];
        return new { seat = s.Player, person = s.Person.Number, at = new[] { hot.Position.X, hot.Position.Y, hot.Position.Z, hot.Yaw } };
    }

    // C11 A3: a seat's character's exact body state (medical state and inventory), as the commit records it.
    static object SeatBody(LiveWorld w, Seat s)
    {
        var body = w.Resolve(s.Person, next: true);
        return new { seat = s.Player, person = s.Person.Number, body = body.Status == "Resolved" && w.World.Characters.Cold(body.Id.Slot) is { } c ? BodyDigest.Exact(c) : null };
    }

    /// <summary>C11 A3: whether a place is inside the interest of the last frame streamed (any seat's character within the radius).</summary>
    Vector3[] lastCentres = [];
    bool InsideInterest(Vector3 at)
    {
        foreach (var c in lastCentres) if (Vector3.Distance(at, c) <= InterestRadius) return true;
        return false;
    }

    // C11 A3: the health of a player character as the C4 protocol states it (blood, down, dead, each part's flesh and stun out of its maximum).
    static HealthState? Health(CharacterCold cold) => cold.Medical is not { } m ? null
        : new(m.Blood, m.Incapacitated, m.Dead, [.. m.Parts.Select(p => new HealthPartState(p.Template.StringId, p.Flesh, p.Stun, p.MaxHp))]);

    #region Snapshot

    WorldState Snapshot(bool check = true)
    {
        if (check) durable.Check();
        var w = live.World; var current = durable.Current;
        var people = live.Alive().Where(s => w.Characters.Cold(s) is { IsPlayer: true, QualificationPerson: not null }).Select(s =>
        {
            var cold = w.Characters.Cold(s)!; var p = cold.QualificationPerson!.Value; var hot = w.Characters.Previous[s];
            return new PersonState(p.ToString(), cold.Name, cold.SquadId, cold.Save?.PlatoonName ?? "",
                new(hot.Position.X, hot.Position.Y, hot.Position.Z), new(p.ToString(), execution, s, hot.Generation, attempts.GetValueOrDefault(p)), Health: Health(cold),
                Items: cold.Inventory is { } inventory ? [.. inventory.All().Select(i => new ItemState(i.Record, i.Name, i.Section, i.X, i.Y, i.Quantity))] : null);
        }).OrderBy(p => p.Person, StringComparer.Ordinal).ToArray();
        var clock = WorldContent.Clock(w);
        return new(current.Checkpoint.World, execution, current.Checkpoint.Revision, current.Digest, w.Squads.All.Count(), people,
            current.Checkpoint.Receipts.Select(Project).ToArray(), Clock: new(clock.Day, clock.Hour, clock.Minute), Seats: SeatStates());
    }

    static Receipt Project(QualificationReceipt r) => new(r.Operation.Id, r.AcceptedRevision, r.Result.Person, r.Result.CreatedPlatoon,
        r.Result.SquadCount, r.PayloadHash);

    byte[] Checkpoint()
    {
        durable.Check();   // a committed checkpoint is exposed only after a witness check
        if (checkpointDigest != durable.Current.Digest)
        {
            using var bytes = new MemoryStream();
            using (var zip = new BrotliStream(bytes, CompressionLevel.Fastest, true))
                zip.Write(QualificationContainer.Encode(durable.Current.Checkpoint));
            checkpointBytes = bytes.ToArray(); checkpointDigest = durable.Current.Digest;
        }
        return checkpointBytes!;
    }

    #endregion

    #region Lifecycle

    // C11: the persons the engine holds out of the world in any state: HeldPeople's living ones and the corpses kept with them (a stored squad's dead,
    // a saved platoon's dead whose body has not gone, a kept wild squad's dead). A person who leaves the world into one of these is stored, not removed.
    HashSet<ulong> HeldAll()
    {
        var held = new HashSet<ulong>(HeldPeople());
        static ulong Of(CharacterCold cold) => cold.QualificationPerson?.Number ?? 0;
        foreach (var p in live.World.Platoons.All)
        {
            if (p.Stored is { } stored) held.UnionWith(stored.Dead.Select(m => Of(m.Cold)));
            else if (p.Saved is { } saved && p.SquadId < 0) held.UnionWith(saved.Members.Where(m => m.Dead && !m.Gone).Select(m => SavedPerson(m.Source)?.Number ?? 0));
        }
        var population = live.Systems.Population!;
        for (int site = 0; site < population.WildSites.Count; site++)
            foreach (var kept in population.KeptWildOf(site)) held.UnionWith(kept.Stored.Dead.Select(m => Of(m.Cold)));
        held.Remove(0);
        return held;
    }

    void ObserveLifecycle()
    {
        foreach (var c in ledger.Observe(live.World, world, HeldAll, Log))
        {
            Log(new { kind = "npc-lifecycle", tick = c.Event.Tick, seq = c.Event.Seq, @event = Lifecycle.Name(c.Event.Kind), person = c.Event.Number, name = c.Name,
                at = new[] { MathF.Round(c.At.X, 1), MathF.Round(c.At.Y, 1), MathF.Round(c.At.Z, 1) }, dead = c.Dead, squad = c.Squad, detail = c.Detail,
                inInterest = Near(c.At) });
            if (c.Event.Kind is Lifecycle.Returned or Lifecycle.Created) ObserveReceiptPerson(c.Event.Number, Lifecycle.Name(c.Event.Kind));   // C11 A3
        }
    }

    // Everything within the radius of any seat's character: the interest of the frame, the same for every replica. C11 A3: a seat's living character
    // only; a characterless seat watches what the living seats' interest holds and widens nothing.
    Vector3[] Centres(LiveWorld lw) =>
        [.. seats.Select(s => lw.Resolve(s.Person)).Where(r => r.Status == "Resolved" && lw.World.Characters.Cold(r.Id.Slot) is { } c && !ReplicaBodies.IsDead(c))
            .Select(r => lw.World.Characters.Previous[r.Id.Slot].Position)];
    bool Near(Vector3 at)
    {
        foreach (var c in Centres(live)) if (Vector3.Distance(at, c) <= InterestRadius) return true;
        return false;
    }

    // C11: the replicas' requests, served between ticks: each named person still in the live world is written as the game writes a character into a
    // save. A person who is not (stored, removed, never there) is skipped; the replica asks again while its frames still list the person.
    void ServeDescriptions()
    {
        if (describeQueue.IsEmpty && describeCarry.Count == 0) return;
        var clock = WorldContent.Clock(live.World);
        int budget = DescriptionsPerTick;
        var watch = Stopwatch.StartNew();
        var work = new Queue<(Subscriber Subscriber, ulong[] Numbers)>(describeCarry);
        describeCarry.Clear();
        while (describeQueue.TryDequeue(out var arrived)) work.Enqueue(arrived);
        while (work.TryDequeue(out var request))
        {
            if (budget == 0) { describeCarry.Add(request); continue; }
            var pending = new List<ulong>();
            foreach (ulong number in request.Numbers)
            {
                if (budget == 0) { pending.Add(number); continue; }
                if (!ledger.TryFind(number, out int slot)) { describeAbsent++; continue; }
                try
                {
                    byte[] bytes = ReplicaBodies.Describe(live.World, content.Data, clock, execution, slot, describeRaces).Encode();
                    request.Subscriber.Send(PlayWire.DescriptionMessage, bytes, droppable: true);
                    described++; describeBytes += bytes.Length; budget--;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    if (describeFailed++ < 20) Log(new { kind = "describe-failed", tick = live.World.Tick, person = number, error = e.GetBaseException().Message });
                }
            }
            // What the budget did not reach is served first next tick (a bounded backlog: a replica asks again for what is dropped).
            if (pending.Count > 0) describeCarry.Add((request.Subscriber, [.. pending]));
        }
        if (describeCarry.Count > 256) describeCarry.RemoveRange(0, describeCarry.Count - 256);
        describeMs += watch.Elapsed.TotalMilliseconds;
    }

    // C11 test control only: a folder of command files (`<instance>.lifecycle` beside the instance manifest), read between ticks under the host gate,
    // only when the host was started with CROSSROADS_TEST_LIFECYCLE=1 (never set outside the tests). It needs no seat and opens no network surface,
    // like the stop file. A command names an action and a person (`person`) or a place (`x`, `y`, `z`: the nearest living non-player person within
    // 3000 units of it that is neither carried nor in a bed or cage):
    //   kill   the engine's own dev-console kill command (DebugKill: MedicalState.Kill), enqueued for the next tick;
    //   decay  a corpse removed with the three calls the engine's own corpse rule makes once a corpse is 12 hours old (Uniques.Left, the saved
    //          population's Destroyed of the NL7 correction, then the table's Remove), at once instead of after 12 game hours;
    //   spawn  the engine's own debug spawn (DebugSpawn: PopulationSystem.SpawnSandbox, a one-person squad through SpawnSquad, which issues the person
    //          number) at the place, made from the record of the nearest living non-player person there (the engine gives it a faction hostile to
    //          the player's, as its F10 menu does).
    // None of them touches a durable record. Each result is logged as `test-lifecycle` with the command's id.
    // C11 A3 adds world set-up for the co-op checks, each the engine's own debug command: `give-item` (DebugGiveItem: `record` x `quantity` into
    // the person's inventory), `place-item` (DebugPlaceItem: a loose item at the place), `damage` (DebugDamage: one cut of `damage` to the person,
    // on `part` when named), `knockout` (DebugKnockOut for `seconds`), `heal` (DebugHeal), and `spawn` of a named `record` instead of the nearest
    // person's. Its continuation (persistent player seats) adds `wake` (DebugWake) and `autoheal` (DebugAutoHeal, the W walk's fixture); `kill`
    // with a seat's person is how the seat checks kill a player character (the engine's own DebugKill).
    // C11 A6 adds `capture-check` (diagnosis): a capture as a commit makes it, compared with the living persons with a key, logged as `capture-check`
    // (nothing is committed).
    sealed record TestCommand(string Id, string Action, ulong? Person, float? X, float? Y, float? Z, string? Record = null, int? Quantity = null, float? Damage = null,
        string? Part = null, float? Seconds = null);

    void PollTestControl()
    {
        if (testControlDir is null || ++testPoll % 15 != 0 || !Directory.Exists(testControlDir)) return;
        foreach (var file in Directory.GetFiles(testControlDir, "*.cmd").Order(StringComparer.Ordinal))
        {
            TestCommand? command;
            try { command = JsonSerializer.Deserialize<TestCommand>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
            catch (Exception e) when (e is IOException or JsonException) { continue; }   // still being written; read next time
            File.Delete(file);
            if (command is null) continue;
            var (status, detail, person) = TestLifecycle(command);
            Log(new { kind = "test-lifecycle", id = command.Id, action = command.Action, status, detail, person, tick = live.World.Tick });
        }
    }

    (string Status, string Detail, ulong Person) TestLifecycle(TestCommand c)
    {
        var w = live.World; var table = w.Characters;
        int slot = -1;
        Vector3? place = c is { X: { } x, Y: { } y, Z: { } z } ? new Vector3(x, y, z) : null;
        // C11 A6, test-only and read-only (W21C, the hostile-animal control): the engine's own faction rules between a creature (the nearest living
        // character the world shows under the name in `record`, or `person`) and every non-player squad with a living member within 6000 units of
        // the seat whose character is `quantity` (a person number): the relation both ways and whether each side attacks the other on sight
        // (AggroSystem.AttacksOnSight, the original's rule), logged as `test-relations`. Changes nothing.
        if (c.Action == "relations")
        {
            var relations = w.Systems.OfType<Meitou.Simulation.Aggro.AggroSystem>().FirstOrDefault()?.Relations;
            if (relations is null) return ("NotFound", "no aggro system", 0);
            if (c.Quantity is not { } seatNumber || !ledger.TryFind((ulong)seatNumber, out int seatSlot)) return ("InvalidRequest", "relations needs the seat's person in quantity", 0);
            var seatAt = table.Previous[seatSlot].Position;
            string FactionName(int f) => relations.Contains(f) ? relations.Factions[f].Name : $"#{f}";
            int[] near = [.. live.Alive().Where(s => table.Cold(s) is { IsPlayer: false } k && !ReplicaBodies.IsDead(k) && Vector3.Distance(table.Previous[s].Position, seatAt) < 6000)];
            int HostileSquads(int who) => near.Where(s => s != who && table.Cold(s)!.SquadId != table.Cold(who)!.SquadId)
                .Select(s => table.Cold(s)!).Where(k => Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, table.Cold(who)!.Faction, k.Faction)
                    || Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, k.Faction, table.Cold(who)!.Faction)).Select(k => k.SquadId).Distinct().Count();
            int source = -1;
            object[] kin = [];
            if (c.Person is { } sp) { if (!ledger.TryFind(sp, out source)) return ("NotFound", $"person {sp} is not in the live world", sp); }
            else if (c.Record is { Length: > 0 } shownAs)
            {
                // Every living character the world shows under the name (a nomad's dog and a wild pack's share a record but not a faction): the one whose
                // faction is hostile to the most squads near the seat, the lowest person number first on a tie.
                var candidates = live.Alive().Where(s => table.Cold(s) is { IsPlayer: false } k && string.Equals(k.Name, shownAs, StringComparison.OrdinalIgnoreCase) && !ReplicaBodies.IsDead(k))
                    .Select(s => (Slot: s, Person: table.Cold(s)!.QualificationPerson?.Number ?? 0, Faction: table.Cold(s)!.Faction, Hostile: HostileSquads(s))).ToArray();
                kin = [.. candidates.GroupBy(k => k.Faction).Select(g => (object)new { faction = FactionName(g.Key), persons = g.Select(k => k.Person).Order(), hostileSquads = g.First().Hostile })];
                source = candidates.OrderByDescending(k => k.Hostile).ThenBy(k => k.Person).Select(k => k.Slot).DefaultIfEmpty(-1).First();
            }
            if (source < 0) return ("NotFound", "no such living character", 0);
            var me = table.Cold(source)!;
            var squads = live.Alive().Where(s => s != source && table.Cold(s) is { IsPlayer: false } k && !ReplicaBodies.IsDead(k) && Vector3.Distance(table.Previous[s].Position, seatAt) < 6000)
                .GroupBy(s => table.Cold(s)!.SquadId)
                .Select(g =>
                {
                    int lead = g.First(); var k = table.Cold(lead)!;
                    return new { squad = g.Key, faction = FactionName(k.Faction), name = k.Name, person = k.QualificationPerson?.Number ?? 0, members = g.Count(),
                        at = new[] { MathF.Round(table.Previous[lead].Position.X), MathF.Round(table.Previous[lead].Position.Z) },
                        relationTo = relations.Contains(me.Faction) && relations.Contains(k.Faction) ? relations.Get(me.Faction, k.Faction) : float.NaN,
                        relationFrom = relations.Contains(me.Faction) && relations.Contains(k.Faction) ? relations.Get(k.Faction, me.Faction) : float.NaN,
                        creatureAttacks = Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, me.Faction, k.Faction),
                        theyAttack = Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, k.Faction, me.Faction) };
                })
                .Select(r => r with { relationTo = float.IsNaN(r.relationTo) ? -999 : r.relationTo, relationFrom = float.IsNaN(r.relationFrom) ? -999 : r.relationFrom })
                .OrderBy(r => r.squad).ToArray();
            // Creature records named in `part` (comma-separated, exact record names), each with the faction a debug spawn of it takes (the faction its
            // record lists, else the first faction hostile to the player's: PopulationSystem.SpawnDebug) and the squads near the seat that faction and
            // they attack on sight.
            var records = new List<object>();
            foreach (var wanted in (c.Part ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var rec = content.Db.Records.Values.Where(r => r.Type is Meitou.Data.Fcs.FcsRecordType.Character or Meitou.Data.Fcs.FcsRecordType.AnimalCharacter
                        && string.Equals(r.Name, wanted, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(r => r.StringId, StringComparer.Ordinal).FirstOrDefault();
                if (rec is null) { records.Add(new { name = wanted, found = false }); continue; }
                int listed = rec.GetReferences("faction").Select(f => relations.IndexOf(f.TargetStringId)).Where(i => i >= 0).DefaultIfEmpty(-1).First();
                int fac = listed >= 0 ? listed : Enumerable.Range(0, relations.Count).Where(f => relations.IsHostile(f, relations.PlayerFaction)).DefaultIfEmpty(-1).First();
                var hostileTo = near.Select(s => table.Cold(s)!).Where(k => fac >= 0 && (Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, fac, k.Faction)
                        || Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, k.Faction, fac)))
                    .GroupBy(k => k.SquadId).Select(g => g.First()).ToArray();
                records.Add(new { name = wanted, found = true, record = rec.StringId, faction = FactionName(fac), listed = listed >= 0,
                    hostile = hostileTo.Select(h => new { squad = h.SquadId, name = h.Name, faction = FactionName(h.Faction), person = h.QualificationPerson?.Number ?? 0,
                        theyAttack = Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, h.Faction, fac), creatureAttacks = Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, fac, h.Faction) }) });
            }
            // The faction of the debug menu's "Spawn NPC (hostile)" (PopulationSystem.SandboxFaction: the first faction at -30 or below to the player's)
            // and the squads near the seat it and they attack on sight.
            int hostileFac = Enumerable.Range(0, relations.Count).Where(f => f != relations.PlayerFaction && relations.Contains(relations.PlayerFaction)
                && relations.Get(f, relations.PlayerFaction) <= Meitou.Data.Gameplay.FactionRelations.HostileThreshold).DefaultIfEmpty(-1).First();
            var hostileSquads = near.Select(s => table.Cold(s)!).Where(k => hostileFac >= 0 && (Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, hostileFac, k.Faction)
                    || Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, k.Faction, hostileFac)))
                .GroupBy(k => k.SquadId).Select(g => g.First())
                .Select(h => new { squad = h.SquadId, name = h.Name, faction = FactionName(h.Faction),
                    theyAttack = Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, h.Faction, hostileFac),
                    creatureAttacks = Meitou.Simulation.Aggro.AggroSystem.AttacksOnSight(relations, hostileFac, h.Faction) }).ToArray();
            Log(new { kind = "test-relations", tick = w.Tick, creature = me.QualificationPerson?.Number ?? 0, creatureName = me.Name, creatureRecord = me.RecordId, creatureFaction = FactionName(me.Faction),
                kin, records, hostileFaction = FactionName(hostileFac), hostileSquads, squads });
            return ("Done", $"{me.Name} ({FactionName(me.Faction)}): {squads.Count(r => r.creatureAttacks || r.theyAttack)} of {squads.Length} squads hostile", me.QualificationPerson?.Number ?? 0);
        }
        // A record named by its string id, or by its exact name (the first record of an item or character type with that name, in id order).
        if (c.Record is { Length: > 0 } text && content.Db.Find(text) is null)
        {
            bool character = c.Action == "spawn";
            var found = content.Db.Records.Values.Where(r => string.Equals(r.Name, text, StringComparison.OrdinalIgnoreCase)
                    && (character ? r.Type is Meitou.Data.Fcs.FcsRecordType.Character or Meitou.Data.Fcs.FcsRecordType.AnimalCharacter   // C11 A6: animals are ANIMAL_CHARACTER records
                        : r.Type is not (Meitou.Data.Fcs.FcsRecordType.Character or Meitou.Data.Fcs.FcsRecordType.AnimalCharacter or Meitou.Data.Fcs.FcsRecordType.Research)))
                .OrderBy(r => r.StringId, StringComparer.Ordinal).FirstOrDefault();
            // C11 A6 (W21C): a creature is often named by its race, not its record ("Bonedog" names no character record; the world's bonedogs are
            // characters of another record whose name the game shows as "Bonedog"). A spawn by name then takes the record of the nearest living character
            // the world shows under that name, so the test spawns the world's own creature, never an invented one.
            string? shown = null;
            if (found is null && character)
            {
                var from = place ?? Vector3.Zero;
                int like = live.Alive().Where(s => table.Cold(s) is { IsPlayer: false } k && string.Equals(k.Name, text, StringComparison.OrdinalIgnoreCase) && !ReplicaBodies.IsDead(k))
                    .OrderBy(s => Vector3.DistanceSquared(table.Previous[s].Position, from)).DefaultIfEmpty(-1).First();
                if (like >= 0) { shown = table.Cold(like)!.RecordId; Log(new { kind = "test-record", tick = w.Tick, name = text, record = shown, from = table.Cold(like)!.QualificationPerson?.Number }); }
            }
            if (found is null && shown is null) return ("NotFound", $"no record '{text}' in the game data and no living character shown so", c.Person ?? 0);
            c = c with { Record = found?.StringId ?? shown };
        }
        if (c.Action == "place-item")
        {
            if (place is not { } spot || c.Record is not { Length: > 0 } laid) return ("InvalidRequest", "place-item needs a place and a record", 0);
            w.Commands.Enqueue(new DebugPlaceItem(laid, c.Quantity ?? 1, spot, 0) { Tick = w.Tick });
            return ("Done", laid, 0);
        }
        // C11 A3, the W walk's controlled fixture only (docs/c11-coop-combat.md 6.3): the engine's own debug "Auto heal" (DebugAutoHeal), on with
        // quantity 1 and off with 0. While on, the engine heals the living player characters five times a second, so an encounter on the road cannot
        // knock out or kill a walker; every NPC, squad, relation and attack is left as it is.
        // C11 A6, test-only fault: `omit-next-capture` makes the next commit's completeness check see the person as left out of the capture (as an
        // engine save that dropped them would), once; the check must refuse that commit (the safeguard's own test: a living person, a body).
        // C11 A6 diagnosis (test-only): the saved platoons (the loaded checkpoint's) holding a person, with their stand-in's state, logged as
        // `platoon-check`.
        if (c.Action == "platoon-check")
        {
            if (c.Person is not { } wanted) return ("InvalidRequest", "platoon-check needs a person", 0);
            var rows = new List<object>();
            foreach (var sp in w.Saved?.Platoons ?? [])
            {
                var hit = sp.Members.FirstOrDefault(m => QualificationPerson.Parse(m.Source.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person))?.Number == wanted);
                if (hit is null) continue;
                var pl = sp.PlatoonId >= 0 ? w.Platoons.Find(sp.PlatoonId) : null;
                rows.Add(new { sp.Name, sp.PlatoonId, sp.SquadId, sp.Despawned, sp.Touched, anchor = new[] { sp.Anchor.X, sp.Anchor.Y }, wild = sp.Wild is not null,
                    members = sp.Members.Select(m => new { slot = m.Slot, m.Dead, m.Gone, live = m.Live.IsNone ? "none" : $"{m.Live.Slot}.{m.Live.Generation}", kept = m.Cold is not null }),
                    platoon = pl is null ? null : new { state = pl.State.ToString(), pl.Dead, at = new[] { pl.Position.X, pl.Position.Y }, pl.DwellLeft, pl.Unmade, pl.Regenerate, pl.Pinned, pl.Wild, pl.Origin } });
            }
            Log(new { kind = "platoon-check", tick = w.Tick, person = wanted, savedPlatoons = w.Saved?.Platoons.Count ?? -1, rows });
            return ("Done", $"{rows.Count} saved platoon(s) hold person {wanted}", (ulong)rows.Count);
        }
        if (c.Action == "omit-next-capture")
        {
            if (c.Person is not { } omitted) return ("InvalidRequest", "omit-next-capture needs a person", 0);
            omitNextCapture.Add(omitted);
            return ("Done", $"person {omitted} will be missing from the next commit's capture check", omitted);
        }
        if (c.Action == "autoheal")
        {
            bool on = (c.Quantity ?? 1) != 0;
            w.Commands.Enqueue(new DebugAutoHeal(on) { Tick = w.Tick });
            return ("Done", on ? "auto heal on (player characters)" : "auto heal off", 0);
        }
        // C11 A6, test-only (RB, the report-window regression): `report-rule` (quantity 0/1/2, see reportRule) and `commit-align` (quantity: the
        // remainder by 300 of the step tick the next commit runs in, see commitAlign).
        if (c.Action == "report-rule")
        {
            if (c.Quantity is not (0 or 1 or 2)) return ("InvalidRequest", "report-rule needs quantity 0, 1 or 2", 0);
            reportRule = c.Quantity.Value;
            return ("Done", reportRule switch { 1 => "rule before C11 A6", 2 => "A6's first correction", _ => "the rule" }, (ulong)reportRule);
        }
        // C11 A6 closure, test-only (HJ, the host-jump regression): `jump-rule` 1 also logs what the record before the correction would have recorded
        // (`host-jump-legacy`, compared at streaming time); 0 (default) the corrected record alone. The corrected record runs either way.
        if (c.Action == "jump-rule")
        {
            if (c.Quantity is not (0 or 1)) return ("InvalidRequest", "jump-rule needs quantity 0 or 1", 0);
            jumpLegacy = c.Quantity.Value == 1;
            if (!jumpLegacy) streamedAt.Clear();
            return ("Done", jumpLegacy ? "the record before the correction is logged beside the corrected one" : "the corrected record alone", (ulong)c.Quantity.Value);
        }
        if (c.Action == "steps-coverage")
        {
            LogSteps();
            return ("Done", $"ticks {hostSteps.FirstTick}-{hostSteps.LastTick} of this execution, {hostSteps.Observed} observed, {hostSteps.Missing} missing", (ulong)hostSteps.Observed);
        }
        if (c.Action == "commit-align")
        {
            if (c.Quantity is not (>= 0 and < 300)) return ("InvalidRequest", "commit-align needs a remainder 0-299", 0);
            commitAlign = c.Quantity.Value;
            return ("Done", $"the next commit runs in a step whose tick leaves {commitAlign} by 300", (ulong)commitAlign.Value);
        }
        // C11 A7, test-only (GHB, HJ: a known one-tick step at a chosen tick, a commit's step or hold tick included): `boundary-place` arms the
        // engine's own DebugTeleport of `person` (else the living, standing non-player person with a key nearest the place given, not armed already)
        // 120 units along the first of four directions with walkable ground, applied in the tick `quantity` (an absolute host tick) whichever phase
        // runs it (TickWorld); logged `test-boundary-place`. The trace records it as any one-tick step of the host's world.
        if (c.Action == "boundary-place")
        {
            if (c.Quantity is not { } at || at <= w.Tick + 1) return ("InvalidRequest", $"boundary-place needs a host tick after {w.Tick + 1}", 0);
            int who = -1;
            if (c.Person is { } armedPerson) { if (!ledger.TryFind(armedPerson, out who)) return ("NotFound", $"person {armedPerson} is not in the live world", armedPerson); }
            else if (place is { } near)
            {
                float best = 3000;
                var armed = boundaryPlace.Values.SelectMany(v => v).ToHashSet();
                foreach (int s in live.Alive())
                    if (table.Cold(s) is { IsPlayer: false, QualificationPerson: { } key, CarriedBy.IsNone: true, InSomething: Meitou.Simulation.Locks.HeldState.None } k
                        && !ReplicaBodies.IsDead(k) && k.Medical is not { Incapacitated: true } && !armed.Contains(key.Number)
                        && Vector3.Distance(table.Previous[s].Position, near) is var d && d < best) { best = d; who = s; }
                if (who < 0) return ("NotFound", "no free living standing non-player person within 3000 units", 0);
            }
            else return ("InvalidRequest", "name a person or a place", 0);
            ulong chosen = table.Cold(who)!.QualificationPerson!.Value.Number;
            if (!boundaryPlace.TryGetValue(at, out var due)) boundaryPlace[at] = due = [];
            due.Add(chosen);
            return ("Done", $"person {chosen} ({table.Cold(who)!.Name}) is relocated in tick {at}", chosen);
        }
        // C11 A6, test-only (W21C, W2.1's negative control): every living non-player character in the seat's region (the report's region of the seat
        // whose character is `person`) knocked out by the engine's own DebugKnockOut for `seconds`: their simulation stops (no decisions, no walking)
        // with nothing else in the world changed, so an assertion of "NPCs in the region advance" must fail on those windows.
        if (c.Action == "knockout-region")
        {
            if (c.Person is not { } seatPerson || !ledger.TryFind(seatPerson, out int seatSlot)) return ("NotFound", $"person {c.Person} is not in the live world", c.Person ?? 0);
            var seatAt = table.Previous[seatSlot].Position;
            var seatId = new CharacterId(seatSlot, table.Previous[seatSlot].Generation);
            ZoneCoordinate? centre = live.Systems.Population!.ViewerCentres.TryGetValue(seatId, out var vc) ? vc : null;
            var ownZone = WorldLayout.ZoneOf(seatAt.X, seatAt.Z);
            bool InRegion(ZoneCoordinate z) => centre is { } k ? Math.Abs(z.X - k.X) <= 1 && Math.Abs(z.Y - k.Y) <= 1 : z == ownZone;
            var down = live.Alive().Where(s => table.Cold(s) is { IsPlayer: false } npc && !ReplicaBodies.IsDead(npc)
                    && InRegion(WorldLayout.ZoneOf(table.Previous[s].Position.X, table.Previous[s].Position.Z)))
                .Select(s => new CharacterId(s, table.Previous[s].Generation)).ToArray();
            w.Commands.Enqueue(new DebugKnockOut(down, c.Seconds ?? 40) { Tick = w.Tick });
            return ("Done", $"{down.Length} non-player characters of the region knocked out for {c.Seconds ?? 40} s", (ulong)down.Length);
        }
        // C11 A6 diagnosis: what a commit's capture would save now, without committing: every person in the world with a key must be in it. With
        // `quantity` 1, the capture the original's saver rule would make (a wiped squad's dead only near a player: SaveCapture.KeepsDead
        // with the seats counted, PlayerNear), to show which bodies that rule alone would drop; a commit never captures so.
        if (c.Action == "capture-check")
        {
            // The rule by `quantity` (a record name is checked against the game data): 1 the original's rule with the seats, 2 the leader-only rule.
            string rule = c.Quantity switch { 1 => "original-rule", 2 => "original-leader-rule", _ => "commit" };
            bool original = rule != "commit";
            // "original-leader-rule": the same with the seats not counted as players (the engine before the C11 A6 diff: only the player squad's
            // leader, seat A's character, counts); the viewers are set back at once (the capture only reads the world).
            var population = live.Systems.Population;
            var viewers = population?.Viewers;
            if (rule == "original-leader-rule" && population is not null) population.Viewers = null;
            SaveGame save;
            try { save = live.Capture(original); }
            finally { if (population is not null) population.Viewers = viewers; }
            var keys = save.Characters.Select(SavedPerson).Where(k => k is not null).Select(k => k!.Value).ToHashSet();
            var missing = MissingFromCapture(live, keys);
            Log(new { kind = "capture-check", tick = w.Tick, rule, saved = keys.Count, alive = live.Alive().Count(), missing = missing.Select(m => m.ToString()),
                missingNumbers = missing.Select(m => m.Person.Number), missingCount = missing.Length,
                deadInWorld = live.Alive().Where(x => w.Characters.Cold(x) is { QualificationPerson: not null } dc && ReplicaBodies.IsDead(dc)).Select(x => w.Characters.Cold(x)!.QualificationPerson!.Value.Number).Order() });
            return ("Done", $"{missing.Length} person key(s) in the world missing from the capture", (ulong)missing.Length);
        }
        if (c.Action == "spawn" && c.Record is { Length: > 0 } named)
        {
            if (place is not { } spot) return ("InvalidRequest", "spawn needs a place", 0);
            // C11 A6 (W21C): `part` "hostile" is the debug menu's "Spawn NPC (hostile)": the first faction hostile to the player's and the
            // "Attack enemies" goal (DebugSpawn.Aggro); a plain debug spawn stands idle in its record's faction with no goal to attack anyone.
            bool hostileSpawn = string.Equals(c.Part, DebugSpawn.HostileFaction, StringComparison.OrdinalIgnoreCase);
            w.Commands.Enqueue(hostileSpawn ? new DebugSpawn(named, new Vector2(spot.X, spot.Z), DebugSpawn.HostileFaction) { Tick = w.Tick, Aggro = true }
                : new DebugSpawn(named, new Vector2(spot.X, spot.Z)) { Tick = w.Tick });
            return ("Done", hostileSpawn ? named + " hostile" : named, 0);
        }
        if (c.Action is "give-item" or "damage" or "knockout" or "heal" or "wake")
        {
            if (c.Person is not { } who || !ledger.TryFind(who, out int s)) return ("NotFound", $"person {c.Person} is not in the live world", c.Person ?? 0);
            var them = new CharacterId(s, table.Previous[s].Generation);
            long now = w.Tick;
            SimCommand? command = c.Action switch
            {
                "give-item" when c.Record is { Length: > 0 } record => new DebugGiveItem(them, record, c.Quantity ?? 1) { Tick = now },
                "damage" when c.Damage is { } cut => new DebugDamage([them], cut, c.Part) { Tick = now },
                "knockout" => new DebugKnockOut([them], c.Seconds ?? 30) { Tick = now },
                "heal" => new DebugHeal([them]) { Tick = now },
                "wake" => new DebugWake([them]) { Tick = now },   // C11 A3: the engine's own wake-up of a knocked-out character
                _ => null,
            };
            if (command is null) return ("InvalidRequest", $"{c.Action} misses its record or damage", who);
            w.Commands.Enqueue(command);
            return ("Done", table.Cold(s)!.Name + (c.Record is { } given ? " " + given : ""), who);
        }
        // `body`: the person's exact body state (medical state and inventory), read only.
        if (c.Action == "body")
        {
            if (c.Person is not { } who || !ledger.TryFind(who, out int s)) return ("NotFound", $"person {c.Person} is not in the live world", c.Person ?? 0);
            return ("Done", BodyDigest.Exact(table.Cold(s)!), who);
        }
        if (c.Person is { } number) { if (!ledger.TryFind(number, out slot)) return ("NotFound", $"person {number} is not in the live world", number); }
        else if (place is { } at)
        {
            float best = 3000;
            // Not one carried or held in a bed or cage: the engine keeps such a corpse's clock at most 6 hours old (BodySystem.SlowWorld), so it
            // would never decay where it lies, and the corpse-removal checks need one that does.
            foreach (int s in live.Alive())
                if (table.Cold(s) is { IsPlayer: false, QualificationPerson: not null, CarriedBy.IsNone: true, InSomething: Meitou.Simulation.Locks.HeldState.None } near
                    && !ReplicaBodies.IsDead(near) && Vector3.Distance(table.Previous[s].Position, at) is var d && d < best) { best = d; slot = s; }
            if (slot < 0) return ("NotFound", "no free living non-player person within 3000 units", 0);
        }
        else return ("InvalidRequest", "name a person or a place", 0);
        var cold = table.Cold(slot)!; var person = cold.QualificationPerson!.Value.Number; var id = new CharacterId(slot, table.Previous[slot].Generation);
        switch (c.Action)
        {
            case "kill":
                if (ReplicaBodies.IsDead(cold)) return ("AlreadyDead", $"person {person} ({cold.Name}) is already dead", person);
                w.Commands.Enqueue(new DebugKill([id]) { Tick = w.Tick });
                return ("Done", cold.Name, person);
            // C11 A6 (test-only): the person's squad as the save writes it (`squad-info`, logged), and the engine's own DebugKill for every living member of
            // it (`kill-squad`): a squad of the world's own (a template's, a town's or a roaming platoon) wiped out, for the corpse checks (WS).
            case "squad-info" or "kill-squad":
            {
                var squad = w.Squads.All.FirstOrDefault(q => q.Id == cold.SquadId);
                if (squad is null) return ("NotFound", $"person {person} has no squad", person);
                var platoon = squad.PlatoonId >= 0 ? w.Platoons.Find(squad.PlatoonId) : null;
                var members = squad.Members.Where(m => table.IsAlive(m) && table.Cold(m.Slot) is { QualificationPerson: not null }).ToList();
                if (c.Action == "squad-info")
                {
                    Log(new { kind = "squad-info", tick = w.Tick, person, squad = squad.Id, template = squad.TemplateId, town = squad.Town, platoon = squad.PlatoonId,
                        pinned = platoon?.Pinned, saved = platoon?.Saved is not null, wild = platoon?.Wild,
                        members = members.Select(m => new { person = table.Cold(m.Slot)!.QualificationPerson!.Value.Number, name = table.Cold(m.Slot)!.Name, dead = ReplicaBodies.IsDead(table.Cold(m.Slot)!),
                            player = table.Cold(m.Slot)!.IsPlayer, at = new[] { table.Previous[m.Slot].Position.X, table.Previous[m.Slot].Position.Z } }) });
                    return ("Done", $"squad {squad.Id} of {members.Count}", (ulong)members.Count);
                }
                var living = members.Where(m => table.Cold(m.Slot) is { IsPlayer: false } mc && !ReplicaBodies.IsDead(mc)).ToList();
                if (members.Any(m => table.Cold(m.Slot)!.IsPlayer)) return ("InvalidRequest", "a player's squad is never wiped by a test", person);
                w.Commands.Enqueue(new DebugKill([.. living.Select(m => new CharacterId(m.Slot, table.Previous[m.Slot].Generation))]) { Tick = w.Tick });
                return ("Done", string.Join(" ", living.Select(m => table.Cold(m.Slot)!.QualificationPerson!.Value.Number)), (ulong)living.Count);
            }
            case "spawn":
                if (place is not { } spot) return ("InvalidRequest", "spawn needs a place", 0);
                w.Commands.Enqueue(new DebugSpawn(cold.RecordId, new Vector2(spot.X, spot.Z)) { Tick = w.Tick });
                return ("Done", cold.RecordId, 0);
            // C11 A6 (W21C): a copy of this individual, its record and its faction (the engine's DebugSpawn with the faction), so a creature of the
            // world's own wild pack is made as that pack's, not under its record's default faction.
            case "spawn-kin":
            {
                if (place is not { } kinSpot) return ("InvalidRequest", "spawn-kin needs a place", 0);
                var factions = w.Systems.OfType<Meitou.Simulation.Aggro.AggroSystem>().FirstOrDefault()?.Relations;
                string? faction = factions is not null && factions.Contains(cold.Faction) ? factions.Factions[cold.Faction].Id : null;
                w.Commands.Enqueue(new DebugSpawn(cold.RecordId, new Vector2(kinSpot.X, kinSpot.Z), faction) { Tick = w.Tick });
                return ("Done", $"{cold.RecordId} faction {faction}", person);
            }
            case "decay":
                // The three calls the engine's own corpse rule makes for a corpse past its 12 hours (BodySystem.SlowWorld, with the NL7 correction of
                // src/Crossroads.Replica/Engine/corpse-removal-v0.17.2.diff), at once: a test cannot wait 12 game hours (39272 ticks), and setting the
                // death time back cannot work early in a world (before that many ticks it would be negative, which the engine reads as no death time
                // and resets to the current tick). Not for one carried or held in a bed or cage, which the engine's rule never decays.
                if (cold.DiedTick < 0 && cold.Medical is not { Dead: true }) return ("NotDead", $"person {person} is not a corpse", person);
                if (!cold.CarriedBy.IsNone || cold.InSomething != Meitou.Simulation.Locks.HeldState.None)
                    return ("Held", $"person {person} is carried or held ({cold.InSomething}): the engine keeps such a corpse", person);
                w.Uniques.Left(id);
                w.Saved?.Destroyed(id);
                table.Remove(id);
                return ("Done", $"corpse of {cold.Name} removed as the engine's corpse rule removes it (died at tick {cold.DiedTick})", person);
            default: return ("InvalidRequest", "the action is kill, decay, spawn, give-item, place-item, damage, knockout or heal", 0);
        }
    }

    #endregion

    #region Simulation

    public async Task Run(IPAddress address, int port, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(failed.Token);
        // C11 A4: a requested shutdown (the host window's Q, Ctrl+C, the stop file) first tells every joined client that the host is closing, so
        // the player reads "the host closed the world" rather than "the connection was lost"; then everything stops as before. No extra commit:
        // what happened after the last commit is lost, as always.
        using var closing = cancellation.Register(() => _ = Task.Run(async () =>
        {
            int told = 0;
            lock (gate)
                foreach (var peer in peers.Where(p => p.Session is not null))
                {
                    peer.Send(new(Wire.Version, PlayWire.ClosingKind, Guid.Empty, "Closing", Detail: "The host is shutting down. The world is kept as last committed."));
                    told++;
                }
            lock (gate) Log(new { kind = "closing", told, revision = durable.Current.Checkpoint.Revision });
            if (told > 0) await Task.Delay(500);
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
        }));
        var control = new TcpListener(address, port); var state = new TcpListener(address, port + 1);
        control.Start(); state.Start();
        lock (gate) Log(new { kind = "listening", address = address.ToString(), port, statePort = port + 1,
            trust = IPAddress.IsLoopback(address) ? $"development-only loopback: {seats.Length} invitation-bound seat(s)" : $"private LAN: {seats.Length} invitation-bound seat(s)",
            build = BuildIdentity.Current, seat = seats[0].Person.ToString(),
            seats = seats.Select(s => new { seat = s.Player, person = s.Person.ToString() }), state = Snapshot() });
        var simulation = Task.Factory.StartNew(() => Simulate(stop.Token), TaskCreationOptions.LongRunning);
        var tasks = new List<Task>();
        async Task Accept(TcpListener listener, Func<TcpClient, CancellationToken, Task> serve)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var socket = await listener.AcceptTcpClientAsync(stop.Token);
                    socket.NoDelay = true;
                    // C11 A4: the operating system's own keepalive as well, behind the heartbeat (a half-open connection is found even mid-write).
                    try { Wire.EnableLanKeepAlive(socket.Client); } catch (SocketException) { }
                    lock (tasks) { tasks.RemoveAll(t => t.IsCompleted); tasks.Add(serve(socket, stop.Token)); }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        try { await Task.WhenAll(Accept(control, ServeControl), Accept(state, ServeState)); }
        finally
        {
            stop.Cancel(); control.Stop(); state.Stop();
            lock (gate) { foreach (var peer in peers) peer.Close(); foreach (var s in subscribers) s.Close(); }
            Task[] open; lock (tasks) open = [.. tasks];
            await Task.WhenAll(open);
            await simulation;
        }
        if (failure is not null) throw new IOException("Host fenced; restart requires verified recovery", failure);
        lock (gate) Log(new { kind = "stopped", revision = durable.Current.Checkpoint.Revision, durable.Current.Digest, tick = live.World.Tick });
    }

    void Simulate(CancellationToken stop)
    {
        var clock = Stopwatch.StartNew(); long due = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                lock (gate) Step();
                // Real time at the world's own rate. A stalled host has no backlog to replay.
                due += (long)(live.World.TickSeconds * Stopwatch.Frequency);
                long wait = due - clock.ElapsedTicks;
                if (wait < -Stopwatch.Frequency) due = clock.ElapsedTicks;
                else if (wait > 0) Thread.Sleep(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency));
            }
        }
        catch (Exception e) { lock (gate) { failure = e; failed.Cancel(); } }
    }

    /// <summary>
    /// Every engine tick of the host goes through here: the main-loop step's tick ("step") and a commit's hold tick ("hold", <see cref="Complete"/>).
    /// With the test trace on, the authoritative state after the tick is observed for one-tick steps (<see cref="ObserveSteps"/>).
    /// </summary>
    void TickWorld(string phase)
    {
        if (boundaryPlace.Count > 0 && boundaryPlace.Remove(live.World.Tick + 1, out var due)) PlaceAtBoundary(due, phase);   // test-only (GHB, HJ)
        live.Tick();
        if (trace) ObserveSteps(phase);
    }

    /// <summary>
    /// Test-only (command `boundary-place`): the engine's own DebugTeleport of each person, queued for the tick about to run (its input phase applies
    /// it), 120 units along the first of four directions whose ground is walkable at the person's height.
    /// </summary>
    void PlaceAtBoundary(List<ulong> persons, string phase)
    {
        var w = live.World; var table = w.Characters;
        foreach (ulong person in persons)
        {
            if (!ledger.TryFind(person, out int s)) { Log(new { kind = "test-boundary-place", tick = w.Tick + 1, phase, person, status = "NotFound" }); continue; }
            var from = table.Previous[s].Position;
            Vector2[] ways = [new(1, 0), new(0, 1), new(-1, 0), new(0, -1)];
            var way = ways.FirstOrDefault(d => w.Walkability.IsWalkable(from.X + 120 * d.X, from.Z + 120 * d.Y, from.Y), ways[0]);
            var target = new Vector3(from.X + 120 * way.X, from.Y, from.Z + 120 * way.Y);
            w.Commands.Enqueue(new DebugTeleport([new CharacterId(s, table.Previous[s].Generation)], target) { Tick = w.Tick });
            Log(new { kind = "test-boundary-place", tick = w.Tick + 1, phase, person, status = "Queued", from = new[] { from.X, from.Y, from.Z }, target = new[] { target.X, target.Y, target.Z } });
        }
    }

    /// <summary>
    /// C11 A6 closure (GFX5.1's detector): every keyed person's position after this tick against its observation at the tick before, in this
    /// execution (<see cref="HostSteps"/>). A one-tick step over the replica's placement distance is `host-jump` (verified: both ticks observed); a
    /// displacement over it across unobserved ticks is `host-step-gap` (uncertain, never a one-tick step). `host-steps` states the coverage (every
    /// tick of the execution observed or not) every 150 ticks. Trace only: reads positions, changes nothing.
    /// </summary>
    void ObserveSteps(string phase)
    {
        var w = live.World; var table = w.Characters;
        var people = new List<(ulong, Vector3)>();
        var slotOf = new Dictionary<ulong, int>();
        foreach (int s in live.Alive())
            if (table.Cold(s)?.QualificationPerson is { } p) { people.Add((p.Number, table.Previous[s].Position)); slotOf[p.Number] = s; }
        foreach (var step in hostSteps.Observe(execution, w.Tick, phase, people))
        {
            int s = slotOf.GetValueOrDefault(step.Person, -1);
            var cold = s >= 0 ? table.Cold(s) : null;
            Log(new { kind = step.Verified ? "host-jump" : "host-step-gap", execution, tick = step.Tick, fromTick = step.FromTick, phase = step.Phase, person = step.Person,
                from = new[] { step.From.X, step.From.Y, step.From.Z }, to = new[] { step.To.X, step.To.Y, step.To.Z }, distance = MathF.Round(step.Length, 3),
                name = cold?.Name, goal = cold?.Ai?.Goal?.Task.Type.ToString(), task = cold is not null ? ((CharacterTask)table.Previous[s].Task).ToString() : null,
                leavingBed = cold?.LeavingBed, bedExitDone = cold?.BedExitDone });
        }
        if (w.Tick % 150 == 0) LogSteps();
    }

    void LogSteps() => Log(new { kind = "host-steps", execution, firstTick = hostSteps.FirstTick, lastTick = hostSteps.LastTick, observed = hostSteps.Observed,
        missing = hostSteps.Missing, duplicates = hostSteps.Duplicates, steps = hostSteps.Steps, gaps = hostSteps.Gaps, maxWalk = MathF.Round(hostSteps.MaxWalk, 3) });

    // C11 A6 (report windows): the start of the main-loop step under way and whether it was already counted into its report window (by
    // ReportStepWindow, when a commit inside it reported the window ending on the step's tick before its hold tick).
    long stepStarted; bool stepCounted;

    void Step()
    {
        long t0 = Stopwatch.GetTimestamp();
        stepStarted = t0; stepCounted = false;
        var w = live.World;
        if (profile) w.Profile.Enabled = true;
        // FG5: no focus command follows the squad leader any more; the viewers (Reseat) centre the active world. The test-only control arm keeps
        // FG4's rule: the stock camera focus on the squad leader, every 30 ticks.
        if (content.Fg4Coverage && w.Tick % 30 == 0) w.Commands.Enqueue(new FocusCommand(live.LeaderPosition()) { Tick = w.Tick });
        TickWorld("step");
        lock (tickMs) { tickMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); if (tickMs.Count > 9000) tickMs.RemoveRange(0, 4500); }
        if (profile) ObservePaths();
        ObserveMessages();
        ObserveNpcs();
        ObserveCoverage();
        PollTestControl();     // before the ledger: a test command's change is classified, and streamed, with this tick's frame (as a tick's own are)
        ObserveLifecycle();
        ObserveSeats();        // C11 A3: a seat's character that died, whose body went, or that left the world unexplained (PlayHost.Seats.cs)
        if (flights.Count > 0) Progress();
        if (++sinceWitness >= WitnessCheckTicks) { sinceWitness = 0; durable.Check(); }
        Stream();
        StreamCoopTick();      // C11 A3 diagnostics: this tick's co-op streaming work (PlayHost.Stream.cs)
        ServeDescriptions();
        ServeCoop(InsideInterest);
        if (!stepCounted) { stepMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); windowTicks++; }
        if (live.World.Tick % 300 == 0) Report();
    }

    /// <summary>
    /// C11 A6: reports the window that ends on the tick the current main-loop step produced, with that step counted, before a commit's hold tick moves
    /// the world on (<see cref="Complete"/>). Without it the step's own check above saw the hold tick, one past the boundary, and the window went
    /// unreported: the kit host in run 20261126-181447 committed revision 3 with its hold tick at 1801 (the step's tick 1800) and reported 1500, then
    /// 2100.
    /// </summary>
    void ReportStepWindow()
    {
        stepMs.Add(Stopwatch.GetElapsedTime(stepStarted).TotalMilliseconds); windowTicks++; stepCounted = true;
        Report();
    }

    /// <summary>
    /// Test-only (CROSSROADS_TEST_LIFECYCLE, command `report-rule`): which report rule a commit's hold tick follows, for the deterministic regression
    /// (RB) and its control arms. 0, the rule (<see cref="ReportStepWindow"/>); 1, the rule before C11 A6 (nothing reported for the hold tick: a window
    /// ending on the step's tick is lost); 2, A6's first correction (a window ending on the hold tick reported inside the commit: it checked the tick
    /// after the hold, so the lost window stayed lost, and a window ending on the hold tick was reported twice). Never set outside tests.
    /// </summary>
    int reportRule;
    /// <summary>
    /// Test-only (command `commit-align`): the next commit group, once every walk in it has arrived, waits (sealed, its walkers stopped) for a
    /// main-loop step whose tick leaves this remainder by 300, so that its hold tick lands where the regression needs it; then the value is spent.
    /// The wait is the state a group is in while another of its walks is still on its way.
    /// </summary>
    int? commitAlign;
    /// <summary>Test-only (command `boundary-place`): the persons to relocate by the engine's DebugTeleport in each host tick (see TickWorld).</summary>
    readonly SortedDictionary<long, List<ulong>> boundaryPlace = [];

    // Evidence that the world advances with nobody acting: non-player characters that changed position since the baseline.
    void ObserveNpcs()
    {
        var w = live.World;
        if (npcBaseline is null || npcBaseline.Length != w.Characters.HighWater)
        { npcBaseline = [.. Enumerable.Range(0, w.Characters.HighWater).Select(s => w.Characters.Previous[s].Position)]; return; }
        if (w.Tick % 30 != 0) return;
        npcMoves = live.Alive().Count(s => w.Characters.Cold(s) is { IsPlayer: false } && Vector3.Distance(npcBaseline[s], w.Characters.Previous[s].Position) > 1);
    }

    void Report()
    {
        double[] ms; lock (tickMs) ms = [.. tickMs];
        Array.Sort(ms);
        var clock = WorldContent.Clock(live.World);
        // The window since the last report: steps slower than one tick period delay the next tick; a commit hold is counted apart.
        double[] steps = [.. stepMs]; Array.Sort(steps);
        double seconds = Stopwatch.GetElapsedTime(windowStarted).TotalSeconds, period = live.World.TickSeconds * 1000;
        var window = new { ticks = windowTicks, hz = Math.Round(windowTicks / Math.Max(seconds, 0.001), 2), stepAvgMs = Math.Round(steps.DefaultIfEmpty(0).Average(), 2),
            stepP99Ms = steps.Length == 0 ? 0 : Math.Round(steps[(int)(steps.Length * 0.99)], 2), stepMaxMs = steps.Length == 0 ? 0 : Math.Round(steps[^1], 2),
            lateSteps = steps.Count(x => x > period), commits = windowHolds, commitHoldMs = Math.Round(windowHoldMs) };
        stepMs.Clear(); windowStarted = Stopwatch.GetTimestamp(); windowTicks = 0; windowHolds = 0; windowHoldMs = 0;
        var (duplicates, shared) = Uniqueness();
        var population = live.Systems.Population!;
        var heldPeople = HeldPeople();
        var alivePeople = live.Alive().Select(s => live.World.Characters.Cold(s)!.QualificationPerson?.Number ?? 0).ToHashSet();
        int heldAlive = heldPeople.Count(alivePeople.Contains);   // a person both held for later and alive now would come back twice
        // C11 A6 (W4.2): every person with a body in the world, living and dead, by number: positive evidence of where each persistent identity is
        // (with heldPeople and the npc-lifecycle record), so a person not in a region is shown to be elsewhere in the world, never assumed so.
        var bodies = live.Alive().Select(s => live.World.Characters.Cold(s)!).Where(c => c.QualificationPerson is not null)
            .Select(c => (Number: c.QualificationPerson!.Value.Number, Dead: ReplicaBodies.IsDead(c))).ToArray();
        ulong[] livingPeople = [.. bodies.Where(b => !b.Dead).Select(b => b.Number).Order()], deadPeople = [.. bodies.Where(b => b.Dead).Select(b => b.Number).Order()];
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime; long submitted = live.World.Systems.OfType<MovementSystem>().FirstOrDefault()?.Paths.Submitted ?? 0;
        var coverage = new { unattended, viewers = viewerSeats, centres = Centres(), loaded = live.World.LoadedZones?.Count ?? 0, requested = population.ActiveZones.Count,
            loadedZones = live.World.LoadedZones?.Select(z => z.ToString()).Order(), navReady = content.Coverage?.ReadyZones.Select(z => z.ToString()).Order(),
            navZones = content.Coverage?.ReadyCount ?? 0, navPending = content.Coverage?.PendingCount ?? 0, navLoaded = content.Coverage?.Loaded ?? 0, navDropped = content.Coverage?.Dropped ?? 0,
            navFailed = content.Coverage?.FailedZones.Select(z => z.ToString()).Order(), navFailures = content.Coverage?.Failures ?? 0, navRefused = content.Coverage?.RefusedZones.Select(z => z.ToString()).Order(),
            awake = live.Alive().Count(s => !live.World.Characters.Previous[s].Dormant), dormant = live.Alive().Count(s => live.World.Characters.Previous[s].Dormant),
            townsLoaded = content.Data.Sites.Count(site => population.StatusOf(site.Index) == SiteStatus.Loaded), duplicates, shared, heldPeople, heldAlive, livingPeople, deadPeople,
            regions = Regions() };
        var load = new { cores = Math.Round((cpu - reportCpu).TotalSeconds / Math.Max(seconds, 0.001), 3), pathRequests = submitted - reportPaths,
            workingSetMb = Math.Round(process.WorkingSet64 / 1048576.0, 1), heapMb = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1) };
        reportCpu = cpu; reportPaths = submitted;
        Log(new { kind = "world-advancing", window, coverage, load, tick = live.World.Tick, gameHours = Math.Round(live.World.GameHours, 4), clock = $"{clock.Day}d {clock.Hour:00}:{clock.Minute:00}",
            characters = live.Alive().Count(), npcsMoved = npcMoves, clients = subscribers.Count, seated = seats.Count(s => s.Peer is not null), inFlight = flights.Count, revision = durable.Current.Checkpoint.Revision, streamed = lastStreamed,
            skippedFrames, delayedFrames, poisonedFrames,
            lifecycle = new { inWorld = ledger.InWorld, created = ledger.Created, returned = ledger.Returned, stored = ledger.Stored, died = ledger.Died, removed = ledger.Removed,
                anomalies = ledger.Anomalies, watermark = ledger.Watermark, next = live.World.QualificationNext, describeRequests, described, describeAbsent, describeFailed,
                describeKb = Math.Round(describeBytes / 1024.0, 1), describeMs = Math.Round(describeMs, 1) },
            coop = CoopReport(),
            tickAvgMs = Math.Round(ms.Average(), 2), tickP99Ms = Math.Round(ms[(int)(ms.Length * 0.99)], 2), tickMaxMs = Math.Round(ms[^1], 2),
            frameBytesPerSecond = frames == 0 ? 0 : frameBytes * 30 / frames });
        if (profile) Profile(seconds);
    }

    TimeSpan reportCpu; long reportPaths;

    // Diagnostics only (CROSSROADS_PLAY_PROFILE=1): per report window, the process's processor time, collections, allocation and memory, and the
    // engine's own tick profile (World.Profile: phases, systems, parts) in ms per tick. Nothing here changes what the host does.
    readonly bool profile = Environment.GetEnvironmentVariable("CROSSROADS_PLAY_PROFILE") == "1";
    TimeSpan profCpu, profPause; long profAllocated; readonly int[] profCollections = new int[3];

    // Which characters asked the path service, and how often, in the window: a character's PathRequest changes with each request it makes.
    readonly Dictionary<int, (long Last, int Asked)> pathAsks = [];
    long profPaths;

    void ObservePaths()
    {
        var w = live.World;
        foreach (int s in live.Alive())
        {
            long request = w.Characters.Cold(s)!.PathRequest;
            bool asked = pathAsks.TryGetValue(s, out var seen) && seen.Last != request;
            if (!pathAsks.ContainsKey(s)) pathAsks[s] = (request, 0);
            else if (asked) pathAsks[s] = (request, seen.Asked + 1);
            // A character that has asked on 60 ticks running: its movement state on the next 6 ticks, once per 1500 ticks.
            int streak = asked ? askStreak.GetValueOrDefault(s) + 1 : 0;
            askStreak[s] = streak;
            if (streak == 60 && w.Tick >= traceAgain.GetValueOrDefault(s)) { traceLeft[s] = 6; traceAgain[s] = w.Tick + 1500; }
            if (traceLeft.GetValueOrDefault(s) > 0) { traceLeft[s]--; TracePath(s); }
        }
    }

    readonly Dictionary<int, int> askStreak = [], traceLeft = [];
    readonly Dictionary<int, long> traceAgain = [];

    void TracePath(int s)
    {
        var w = live.World; var cold = w.Characters.Cold(s)!; var hot = w.Characters.Previous[s]; var walk = w.Walkability;
        var path = cold.Path ?? [];
        float[] P(Vector3 v) => [MathF.Round(v.X, 2), MathF.Round(v.Y, 2), MathF.Round(v.Z, 2)];
        Log(new
        {
            kind = "path-trace", tick = w.Tick, slot = s, cold.Name, squad = cold.SquadId, task = hot.Task, flags = hot.Flags, taskTime = MathF.Round(hot.TaskTime, 3),
            request = cold.PathRequest, cursor = hot.PathCursor, points = path.Length, exact = cold.PathExact == int.MaxValue ? -1 : cold.PathExact,
            blocked = cold.BlockedRepaths, provisionalBlocked = cold.ProvisionalBlocked, retryTick = cold.BlockedRetryTick, provisionalTick = cold.ProvisionalRepathTick,
            failed = cold.PathFailed, walkEnd = cold.WalkEnd.ToString(), cold.OrderMove, splice = cold.SplicePath is not null, cold.SpliceEnd, cold.SpliceRequest, cold.LastSplice,
            at = P(hot.Position), speed = MathF.Round(hot.Velocity.Length(), 3), goal = new[] { MathF.Round(hot.Goal.X, 2), MathF.Round(hot.Goal.Y, 2) },
            next = hot.PathCursor < path.Length ? P(path[hot.PathCursor]) : null, last = path.Length > 0 ? P(path[^1]) : null,
            walkableHere = walk.IsWalkable(hot.Position.X, hot.Position.Z, hot.Position.Y), standsHere = walk.TryStand(hot.Position.X, hot.Position.Z, hot.Position.Y, out _),
            goalWalkable = walk.IsWalkable(hot.Goal.X, hot.Goal.Y, hot.Position.Y),
            aiGoal = cold.Ai?.Goal?.Task.Type.ToString(), cold.InCombat, carrying = !cold.Carrying.IsNone, followPathTime = cold.FollowPathTime,
        });
    }

    object PathReport()
    {
        var w = live.World;
        long submitted = w.Systems.OfType<MovementSystem>().FirstOrDefault()?.Paths.Submitted ?? 0;
        var asked = pathAsks.Where(p => p.Value.Asked > 0).OrderByDescending(p => p.Value.Asked).ToArray();
        var report = new
        {
            requests = submitted - profPaths, askers = asked.Length,
            top = asked.Take(6).Where(p => w.Characters.Cold(p.Key) is not null).Select(p =>
            {
                var cold = w.Characters.Cold(p.Key)!; var hot = w.Characters.Previous[p.Key];
                return new { slot = p.Key, cold.Name, player = cold.IsPlayer, squad = cold.SquadId, asked = p.Value.Asked, task = hot.Task, failed = cold.PathFailed,
                    flags = hot.Flags, toGoal = Math.Round(Vector2.Distance(new(hot.Position.X, hot.Position.Z), hot.Goal)), points = cold.Path?.Length ?? 0, exact = cold.PathExact == int.MaxValue ? -1 : cold.PathExact,
                    at = new[] { MathF.Round(hot.Position.X), MathF.Round(hot.Position.Z) }, goal = new[] { MathF.Round(hot.Goal.X), MathF.Round(hot.Goal.Y) } };
            }),
        };
        profPaths = submitted;
        foreach (int s in pathAsks.Keys.ToArray()) pathAsks[s] = (pathAsks[s].Last, 0);
        return report;
    }

    void Profile(double seconds)
    {
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime; var pause = GC.GetTotalPauseDuration(); long allocated = GC.GetTotalAllocatedBytes();
        int[] collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        var p = live.World.Profile; double n = Math.Max(p.Ticks, 1);
        var systems = live.World.Systems;
        Log(new
        {
            kind = "host-profile", tick = live.World.Tick, profiledTicks = p.Ticks, seconds = Math.Round(seconds, 2),
            cpuSeconds = Math.Round((cpu - profCpu).TotalSeconds, 2), cores = Math.Round((cpu - profCpu).TotalSeconds / Math.Max(seconds, 0.001), 2),
            gen0 = collections[0] - profCollections[0], gen1 = collections[1] - profCollections[1], gen2 = collections[2] - profCollections[2],
            gcPauseMs = Math.Round((pause - profPause).TotalMilliseconds, 1), allocatedMb = Math.Round((allocated - profAllocated) / 1048576.0, 1),
            heapMb = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1), workingSetMb = Math.Round(process.WorkingSet64 / 1048576.0, 1),
            privateMb = Math.Round(process.PrivateMemorySize64 / 1048576.0, 1), threads = process.Threads.Count,
            tickMs = Math.Round(p.PhaseMs.Sum() / n, 3), paths = PathReport(),
            phases = TickProfile.PhaseNames.Select((name, i) => new { name, ms = Math.Round(p.PhaseMs[i] / n, 3) }).Where(x => x.ms >= 0.01),
            systems = p.SystemMs.Select((ms, i) => new { name = i < systems.Count ? systems[i].GetType().Name : i.ToString(), ms = Math.Round(ms / n, 3) })
                .Where(x => x.ms >= 0.01).OrderByDescending(x => x.ms).Take(8),
            parts = p.Parts.Select(x => new { name = x.Name, ms = Math.Round(x.Ms / n, 3) }).Where(x => x.ms >= 0.01).OrderByDescending(x => x.ms).Take(12),
        });
        p.Clear(); profCpu = cpu; profPause = pause; profAllocated = allocated; collections.CopyTo(profCollections, 0);
    }

    void Stream()
    {
        var w = live.World;
        // FG3: everything within the radius of any seat's character, the same frame for every replica.
        Vector3[] centres = Centres(live);
        lastCentres = centres;
        bool Inside(Vector3 at) { foreach (var c in centres) if (Vector3.Distance(at, c) <= InterestRadius) return true; return false; }
        var people = new List<FramePerson>();
        streamedPeople.Clear();
        foreach (int s in live.Alive())
        {
            if (w.Characters.Cold(s) is not { QualificationPerson: { } p } cold) continue;
            var hot = w.Characters.Previous[s];
            // The movement state the game's own animation system reads: where, facing, how fast, what for. C11: and whether the person is a corpse.
            // C11 A3: and the digest of its body state (medical state, inventory).
            if (Inside(hot.Position))
            {
                people.Add(new(p.Number, hot.Position, hot.Yaw, hot.Velocity, hot.Goal, hot.Task, hot.Mode, ReplicaBodies.IsDead(cold) ? Lifecycle.Dead : Lifecycle.Alive,
                    BodyOf(p.Number, cold, w.Tick)));
                streamedPeople.Add((p.Number, s));
                // C11 A6 closure: the test trace's one-tick steps are recorded after every engine tick (TickWorld, HostSteps). Test-only control arm
                // (`jump-rule` 1): the record before the correction, compared at streaming time with the frame streamed one tick before, which never
                // saw a step made at a commit's step tick or hold tick (neither has a streamed predecessor one tick before).
                if (jumpLegacy && streamedAt.TryGetValue(p.Number, out var was) && was.Tick == w.Tick - 1 && Vector3.Distance(was.At, hot.Position) > HostSteps.Distance)
                    Log(new { kind = "host-jump-legacy", execution, tick = w.Tick, person = p.Number, from = new[] { was.At.X, was.At.Y, was.At.Z }, to = new[] { hot.Position.X, hot.Position.Y, hot.Position.Z } });
                if (jumpLegacy) streamedAt[p.Number] = (w.Tick, hot.Position);
            }
        }
        lastStreamed = people.Count;
        if (subscribers.Count == 0) return;
        // C11: the lifecycle events of the last few seconds that happened within the interest, the newest kept when there are too many.
        var recent = ledger.Recent.Where(c => Inside(c.At)).Select(c => c.Event).ToArray();
        if (recent.Length > PlayFrame.MaxEvents) recent = recent[^PlayFrame.MaxEvents..];
        // Every frame is labelled with the durable revision it descends from and is explicitly volatile.
        long revision = durable.Current.Checkpoint.Revision;
        var (ground, groundItems) = Ground(Inside);
        var real = new PlayFrame(world, execution, revision, w.Tick, w.GameHours, [.. people], InterestRadius, centres, recent, Fighters(), ground, groundItems);
        byte[] frame = real.Encode();
        frames++; frameBytes += frame.Length + 5;
        if (trace && w.Tick % 30 == 0)
            Log(new { kind = "frame-sample", tick = w.Tick, execution, revision, people = live.Alive().Where(s => w.Characters.Cold(s)!.QualificationPerson is not null
                && Inside(w.Characters.Previous[s].Position)).Select(s => new object[] {
                    w.Characters.Cold(s)!.QualificationPerson!.Value.Number, w.Characters.Cold(s)!.Name, w.Characters.Previous[s].Position.X, w.Characters.Previous[s].Position.Z,
                    ReplicaBodies.IsDead(w.Characters.Cold(s)!) ? 1 : 0 }) });
        if (streamFaults.Contains("skip") && w.Tick % 4 == 1) { skippedFrames++; return; }
        if (streamFaults.Contains("burst") && w.Tick % 90 < 10) { held.Add(frame); delayedFrames++; return; }
        foreach (var late in held) foreach (var s in subscribers) s.Send(PlayWire.FrameMessage, late, droppable: true);
        held.Clear();
        foreach (var s in subscribers) s.Send(PlayWire.FrameMessage, frame, droppable: true);
        if (streamFaults.Contains("stale") && w.Tick % 15 == 0)
        {
            var moved = real with { People = [.. real.People.Select(p => p with { Position = p.Position + new Vector3(500, 0, 0) })] };
            var poison = new List<PlayFrame>
            {
                moved with { Tick = w.Tick - 20 },                                                   // an old tick
                moved,                                                                               // the tick just sent, again
                moved with { Execution = previousExecution == default ? Guid.NewGuid() : previousExecution, Tick = w.Tick + 1 },   // another execution
                moved with { World = Guid.NewGuid(), Tick = w.Tick + 1 },                            // another world
            };
            if (revision > 0) poison.Add(moved with { Revision = revision - 1, Tick = w.Tick + 1 }); // an older revision
            foreach (var bad in poison) { poisonedFrames++; byte[] bytes = bad.Encode(); foreach (var s in subscribers) s.Send(PlayWire.FrameMessage, bytes, droppable: true); }
        }
    }

    #endregion

    #region Operation

    static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    // Steps 5-13, for the whole commit group. Called each tick while any operation is in flight, under the host gate.
    void Progress()
    {
        foreach (var f in flights.ToArray())
            if (!f.Arrived) { if (f.Action is null) Advance(f); else AdvanceAction(f); }
        if (flights.Count == 0) { groupSealed = false; return; }
        // C7: the group commits when nobody in it is still walking.
        if (!flights.All(f => f.Arrived)) return;
        if (commitAlign is { } align && live.World.Tick % 300 != align) return;   // test-only (RB): see commitAlign
        if (commitAlign is { } spent) Log(new { kind = "test-commit-aligned", tick = live.World.Tick, remainder = spent, rule = reportRule });
        commitAlign = null;
        Complete();
    }

    void Advance(Flight f)
    {
        var w = live.World;
        if (!w.Characters.IsAlive(f.Id) || w.Characters.Cold(f.Id.Slot)?.QualificationPerson != f.Operation.Person)
        { Abandon(f, "NotCommitted", "The subject is no longer present; nothing was committed"); return; }
        var at = w.Characters.Previous[f.Id.Slot].Position;
        // C11 A3: a walker knocked out or killed on the way (combat, bleeding, an NPC's attack) does not arrive: the walk ends there as the engine's own
        // outcome, at once, with no receipt, so it neither counts as an arrival nor holds the other seat's commit until its deadline.
        if (w.Characters.Cold(f.Id.Slot) is { } walker && (ReplicaBodies.IsDead(walker) || walker.Medical is { Incapacitated: true }))
        {
            bool dead = ReplicaBodies.IsDead(walker);
            if (!dead) w.Commands.Enqueue(new StopCommand([f.Id]) { Tick = w.Tick });   // the order is over: it does not resume when the character comes round
            var hits = recentHits.Where(h => h.Victim == f.Operation.Person.Number && h.Tick >= f.StartTick).ToArray();
            Interrupt(f, dead ? "died" : "down", $"{walker.Name} {(dead ? "died" : "was knocked out")} on the way, {Flat(at, f.Target):0} units short of the target"
                + (hits.Length > 0 ? $" after {hits.Length} hit(s)" : "") + "; the walk ended where the engine left the body. Nothing was committed", hits);
            return;
        }
        if (at != f.Last) { f.MovedTicks++; f.Run++; f.BestRun = Math.Max(f.BestRun, f.Run); f.Still = 0; } else { f.Run = 0; f.Still++; }
        var body = w.Characters.Previous[f.Id.Slot];
        f.Last = at; f.Path.Add([w.Tick, at.X, at.Y, at.Z, body.Yaw, body.Velocity.Length(), body.Task]);
        if (f.MovedTicks == 20)
        {
            fault("mid-walk");
            if (flights.Count > 1) fault("mid-walk-overlap");
            if (durable.Current.Checkpoint.Revision > 0) fault("mid-walk-later");
        }
        // Arrival is the engine's own: inside the stock arrive radius and at rest for three ticks, so the committed position is where the walk ended.
        if (Flat(at, f.Target) > MovementSystem.ArriveRadius || f.Still < 3)
        {
            if (w.Tick > f.Deadline)
            {
                // D2: an abandoned walk is not undone and never receipted.
                w.Commands.Enqueue(new StopCommand([f.Id]) { Tick = w.Tick });
                Abandon(f, "NotCommitted", "Stock movement did not reach the target in time; no receipt was issued");
            }
            return;
        }
        // C5: arrived. A stock stop order; the group is sealed; the result stays provisional until the joint commit.
        f.Arrived = true; f.ArrivalTick = w.Tick; f.ArrivedStamp = Stopwatch.GetTimestamp();
        w.Commands.Enqueue(new StopCommand([f.Id]) { Tick = w.Tick });
        groupSealed = true;
        int walking = flights.Count(x => !x.Arrived);
        Log(new { kind = "arrived", operation = f.Operation.Id, person = f.Operation.Person.Number, sequence = f.Sequence, tick = f.ArrivalTick, movedTicks = f.MovedTicks, consecutiveMovedTicks = f.BestRun,
            walkSeconds = Math.Round(Stopwatch.GetElapsedTime(f.Started).TotalSeconds, 2), distance = Math.Round(Flat(f.From, at), 2), stillWalking = walking, path = f.Path });
        if (walking == 0) return;
        // No state with it: `arrived` states nothing durable, so it needs no witness check (which would stall the other walk).
        f.Peer.Send(new(Wire.Version, PlayWire.ArrivedKind, f.Request.RequestId, PlayWire.ArrivedStatus,
            Detail: $"Arrived; not durable yet. The commit waits for {walking} other movement(s) in flight"));
        fault("first-arrival");
    }

    /// <summary>C11 A3: an operation whose character was knocked out or died before it ended: a final answer without a receipt, logged with the hits.</summary>
    void Interrupt(Flight f, string cause, string detail, (ulong Victim, ulong Attacker, long Tick)[] hits)
    {
        Log(new { kind = "operation-interrupted", operation = f.Operation.Id, person = f.Operation.Person.Number, type = f.Operation.Type, cause, tick = live.World.Tick,
            hits = hits.Length, attackers = hits.Select(h => h.Attacker).Distinct().Order(), firstHit = hits.Length > 0 ? hits[0].Tick : -1 });
        Abandon(f, PlayWire.InterruptedStatus, detail);
    }

    void Abandon(Flight f, string status, string detail)
    {
        flights.Remove(f);
        Log(new { kind = "operation-abandoned", operation = f.Operation.Id, person = f.Operation.Person.Number, status, detail, movedTicks = f.MovedTicks, still = f.Still,
            from = new[] { f.From.X, f.From.Z }, last = new[] { f.Last.X, f.Last.Z }, target = new[] { f.Target.X, f.Target.Z }, toGo = Math.Round(Flat(f.Last, f.Target), 2) });
        f.Peer.Send(new(Wire.Version, "result", f.Request.RequestId, status, Snapshot(), Detail: detail));
    }

    // C7-C9: one revision for every arrived member, in host admission order. All of them are accepted, or none.
    void Complete()
    {
        Flight[] group = [.. flights.OrderBy(f => f.Sequence)];
        var w = live.World; var hold = Stopwatch.StartNew();
        // C11 A6: a window that ends on the tick of the step this commit runs in is reported now, before the hold tick moves the world past it (the
        // step's own check would see the hold tick). A window ending on the hold tick itself is reported by the step's check, as any other.
        if (reportRule == 0 && live.World.Tick % 300 == 0) ReportStepWindow();
        // HOLD: one more tick so the last stop order is applied, then no further ticks until the commit has been decided.
        TickWorld("hold");
        if (reportRule == 2 && live.World.Tick % 300 == 0) Report();   // test-only control arm: A6's first correction (see reportRule)
        QualificationCheckpoint? proposed = null; QualificationReceipt[] receipts = [];
        double captureMs = 0, verifyMs = 0; long bytes = 0; int savedCharacters = 0;
        List<SeatDeath> seatDeaths = [];
        DurableOutcome outcome;
        try
        {
            fault("before-capture");
            var held = group.Select(f => w.Characters.Previous[f.Id.Slot].Position).ToArray();
            for (int i = 0; i < group.Length; i++)
            {
                Require(w.Characters.IsAlive(group[i].Id) && w.Characters.Cold(group[i].Id.Slot)?.QualificationPerson == group[i].Operation.Person, "A subject left the world before the commit");
                if (group[i].Action is null) Require(Vector3.Distance(group[i].From, held[i]) > 1, "Movement had no engine effect");
                else RequireAction(group[i]);   // C11 A3: item conservation of the action's parties
            }
            Require(group.Select(f => f.Operation.Person).Distinct().Count() == group.Length && group.Select(f => f.Operation.Id).Distinct().Count() == group.Length,
                "Two operations of one group share a person or an identity");
            RequireKeys(live);
            var watch = Stopwatch.StartNew();
            var save = live.Capture();   // always with the loaded-save link (LiveWorld.Loaded)
            captureMs = watch.Elapsed.TotalMilliseconds; watch.Restart();
            fault("after-capture");
            var keys = save.Characters.Select(SavedPerson).Where(k => k is not null).Select(k => k!.Value).ToList();
            savedCharacters = save.Characters.Count();
            Require(keys.Count == keys.Distinct().Count(), "A person key is saved more than once");
            foreach (var f in group) Require(keys.Count(k => k == f.Operation.Person) == 1, "A subject is not saved exactly once");
            // Every person in the world with a key, living or a body, is in the capture: the checkpoint is the world play goes on from. C11 A6: the
            // capture keeps every body the world holds (SaveCaptureOptions.KeepsWorldDead, engine diff multi-seat-save), so a squad wiped out away
            // from the players is written with its dead; anyone missing refuses the commit, named for its record.
            if (omitNextCapture.Count > 0)
            {
                Log(new { kind = "test-omitted", tick = w.Tick, persons = omitNextCapture.ToArray() });
                keys.RemoveAll(k => omitNextCapture.Contains(k.Number));
                omitNextCapture.Clear();
            }
            var missing = MissingFromCapture(live, keys);
            Require(missing.Length == 0, $"{missing.Length} person key(s) in the world missing from the capture (loaded-save link lost?): {string.Join("; ", missing.Take(8))}");
            var current = durable.Current.Checkpoint;
            long revision = checked(current.Revision + 1);
            // C11 A3 (persistent player seats): the committed seat record of this candidate, part of what is encoded, digested, witnessed and read back.
            seatDeaths = SeatRecordFor(save, revision);
            WriteSeatRecord(save, seatDeaths);
            receipts = [.. group.Select(f =>
            {
                var person = save.Characters.Single(c => SavedPerson(c) == f.Operation.Person);
                return new QualificationReceipt(2, f.Operation, revision, f.Operation.PayloadHash,
                    new QualificationResult("Accepted", f.Operation.Person.ToString(), person.Platoon.Name, w.Squads.All.Count()));
            })];
            // Always container format 2 from here on: a format 1 world is upgraded by its first FG3 commit, through the ordinary publication.
            proposed = QualificationContainer.Prepare(save, world, revision, current.AuthorityGeneration, [.. current.Receipts, .. receipts]);
            // Require the ordinary loader to reconstruct every tested effect before anything durable is written.
            byte[] encoded = QualificationContainer.Encode(proposed); bytes = encoded.Length;
            var deadSubjects = new List<int>();
            using (var verify = LiveWorld.FromSave(content, QualificationContainer.Decode(encoded, world).Save, 1, activate: false))
            {
                var vt = verify.World.Characters;
                int[] BodiesOf(QualificationPerson person) => [.. Enumerable.Range(0, vt.HighWater).Where(s => vt.Next[s].Alive && vt.Cold(s)?.QualificationPerson == person)];
                for (int i = 0; i < group.Length; i++)
                {
                    var person = group[i].Operation.Person;
                    var bodies = BodiesOf(person);
                    // C11 A3: the engine's load never makes a player character that is dead in the save. A subject that died before the commit (a
                    // seat's character killed in its own fight) is checked against the candidate's own record below instead of a body.
                    if (w.Characters.Cold(group[i].Id.Slot) is { } subject && ReplicaBodies.IsDead(subject))
                    {
                        Require(bodies.All(s => ReplicaBodies.IsDead(vt.Cold(s)!)), "Candidate restoration: a dead subject would be made alive");
                        deadSubjects.Add(i);
                        continue;
                    }
                    Require(bodies.Length == 1, "Candidate restoration: a subject does not resolve to exactly one body");
                    if (group[i].Action is null) Require(vt.Next[bodies[0]].Position == held[i], "Candidate restoration: a subject is not at its captured position");
                    Require(vt.Cold(bodies[0])!.Save?.PlatoonName == receipts[i].Result.CreatedPlatoon, "Candidate restoration: platoon differs from the receipt");
                }
                // C11 A3: no seat whose character is dead gets a living body from the candidate (no resurrection, no replacement under its person).
                foreach (var s in seats.Where(s => s.Character != SeatLive))
                    Require(BodiesOf(s.Person).All(x => ReplicaBodies.IsDead(vt.Cold(x)!)), $"Candidate restoration: seat {s.Player}'s dead character would be made alive");
            }
            if (deadSubjects.Count > 0 || seatDeaths.Count > 0)
            {
                var candidate = QualificationContainer.Decode(encoded, world).Save;
                foreach (int i in deadSubjects)
                {
                    var saved = candidate.Characters.Where(c => SavedPerson(c) == group[i].Operation.Person).ToArray();
                    Require(saved.Length == 1 && SavedDead(saved[0]) == true && saved[0].Platoon.Name == receipts[i].Result.CreatedPlatoon,
                        "Candidate restoration: a dead subject is not saved exactly once, dead, in the receipt's platoon");
                }
                Require(SeatRecordText(ReadSeatRecord(candidate).Values) == SeatRecordText(seatDeaths), "Candidate restoration: the seat record differs after reading it back");
            }
            // C11 A3: every party of every action, read back from the candidate through the game's own load path, holds the live body state.
            if (group.Any(f => f.Action is not null))
            {
                var candidate = QualificationContainer.Decode(encoded, world).Save;
                var races = new Dictionary<string, Meitou.Data.Gameplay.Bodies.RaceData?>(StringComparer.Ordinal);
                var parts = new Dictionary<string, Meitou.Data.Gameplay.Bodies.BodyPartTemplate?>(StringComparer.Ordinal);
                foreach (var f in group) if (f.Action is not null) VerifyAction(f, candidate, races, parts);
            }
            verifyMs = watch.Elapsed.TotalMilliseconds;
            fault("after-verify");
            outcome = durable.Commit(proposed, receipts, fault);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The candidate failed before anything durable was attempted. It is discarded; the old revision is re-verified below.
            outcome = new("NotCommitted", Detail: e.Message);
        }
        flights.Clear(); groupSealed = false;
        double holdMs = hold.Elapsed.TotalMilliseconds;
        windowHolds++; windowHoldMs += holdMs;
        if (outcome.Status is "Accepted" or "RecoveredAccepted")
        {
            // At this point the witness head equals the published candidate, and the held live world is that candidate.
            bool seatsCommitted = SeatsCommitted(durable.Current.Checkpoint.Revision);
            var state = Snapshot();
            var timing = durable.LastTiming;
            var leader = live.Leader.IsNone ? default : w.Characters.Previous[live.Leader.Slot];
            Log(new { kind = "committed", operation = group[0].Operation.Id, operations = group.Select(f => f.Operation.Id), status = outcome.Status, revision = state.Revision, state.Digest, tick = w.Tick,
                receipts = group.Length, format = durable.Current.Checkpoint.Version,
                holdMs = Math.Round(holdMs, 1), captureMs = Math.Round(captureMs, 1), verifyMs = Math.Round(verifyMs, 1),
                prepareMs = Round(timing?.PrepareMs), publishMs = Round(timing?.PublishMs), advanceMs = Round(timing?.AdvanceMs), checkMs = Round(timing?.CheckMs),
                containerBytes = bytes, savedCharacters, detail = outcome.Detail,
                waitedMs = group.Select(f => Math.Round(Stopwatch.GetElapsedTime(f.ArrivedStamp).TotalMilliseconds - holdMs)),
                seat = new[] { leader.Position.X, leader.Position.Y, leader.Position.Z, leader.Yaw }, seats = seats.Select(s => SeatRecord(live, s)),
                actions = group.Select(ActionRecord).Where(a => a is not null), bodies = ReceiptBodies(live), down = DownBodies(live),
                seatRecord = seatDeaths.Select(d => new { d.Seat, d.Person, d.Name, d.Revision }) });
            var issued = outcome.Receipts!;
            if (issued.Length != group.Length) throw new QualificationRecoveryRequired("The committed revision does not hold exactly this group's receipts");
            // C8: every member is answered at the same revision, in host order; then every connection is told of every receipt.
            var answers = group.Select(f => new Response(Wire.Version, "result", f.Request.RequestId, outcome.Status, state,
                Project(issued.Single(r => r.Operation.Id == f.Operation.Id)), outcome.Detail)).ToArray();
            for (int i = 0; i < group.Length; i++) group[i].Peer.Send(answers[i]);
            foreach (var answer in answers)
            {
                var accepted = answer with { Kind = "accepted", RequestId = Guid.Empty };
                foreach (var observer in peers) observer.Send(accepted);
            }
            // C11 A3: every replica gets the exact body state of the commit's parties and both seats' characters as committed.
            ServeCoop(InsideInterest, group.SelectMany(f => new[] { f.Operation.Person.Number, f.Action?.Other.Number ?? 0 }).Concat(seats.Select(s => s.Person.Number)).Where(n => n > 0));
            // C11 A3: a seat whose character died in this execution has a committed death (marked before the answers' state); its players are told.
            if (seatsCommitted) BroadcastSeats();
            return;
        }
        if (outcome.Status != "NotCommitted")
            throw new QualificationRecoveryRequired(outcome.Detail ?? outcome.Status);
        // Step 12b / C9: every completed effect is rolled back. The live world is discarded and reloaded from the verified old revision.
        durable.Check();
        live.Dispose();
        previousExecution = execution;
        execution = Guid.NewGuid(); npcBaseline = null; held.Clear(); streamedAt.Clear();
        live = Load();
        Log(new { kind = "operation-not-committed", operation = group[0].Operation.Id, operations = group.Select(f => f.Operation.Id), detail = outcome.Detail,
            revision = durable.Current.Checkpoint.Revision, holdMs = Math.Round(holdMs, 1) });
        var rolledBack = Snapshot();
        foreach (var f in group) f.Peer.Send(new(Wire.Version, "result", f.Request.RequestId, "NotCommitted", rolledBack, Detail: outcome.Detail));
        // FG2: every replica is told which execution and revision replaced the one it was following, with the committed checkpoint
        // (witness-checked). Frames of the new execution follow this message on the same ordered stream.
        byte[] resync = new ResyncNotice(execution, durable.Current.Checkpoint.Revision, PlayWire.ReasonRollback, Checkpoint()).Encode();
        Log(new { kind = "resync-sent", execution, revision = durable.Current.Checkpoint.Revision, reason = "rollback", subscribers = subscribers.Count, bytes = resync.Length });
        foreach (var s in subscribers) s.Send(PlayWire.ResyncMessage, resync, droppable: false);
    }

    static double? Round(double? v) => v is { } x ? Math.Round(x, 1) : null;
    static void Require(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
    static QualificationPerson? SavedPerson(SaveCharacter c) =>
        QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person));

    // Steps 1-4. Returns the final refusal, or null when the operation was admitted.
    Response? Admit(Peer peer, Request request)
    {
        Response Refuse(string status, string? detail = null, Receipt? receipt = null) =>
            new(Wire.Version, "result", request.RequestId, status, Snapshot(), receipt, detail);
        var current = durable.Current.Checkpoint; var w = live.World;
        if (request.Binding is not { } b || QualificationPerson.Parse(b.Person) is not { } person || request.Target is not { } t)
            return new(Wire.Version, "result", request.RequestId, "InvalidRequest");
        // Ownership: the session's person, which is the seat's. Checked before anything else about the operation.
        if (b.Person != peer.Session!.Person) return Refuse("NotOwner");
        // C11 A3: a seat without a living character orders nothing; a retry of a receipted operation still gets its stored result.
        if (RefuseCharacterless(peer, request) is { } characterless && !current.Receipts.Any(r => r.Operation.Id == request.Operation)) return characterless;
        // Exact duplicate retries may carry the original revision. The durable ledger checks intent.
        if (request.Revision != current.Revision && !current.Receipts.Any(r => r.Operation.Id == request.Operation)) return Refuse("StaleRevision");
        if (person.World != world) return Refuse("WrongWorld");
        if (b.Execution != execution) return Refuse("OldExecution");
        if (b.Attempt != attempts.GetValueOrDefault(person)) return Refuse("Superseded");
        var resolved = live.Resolve(person);
        if (resolved.Status != "Resolved") return Refuse(resolved.Status);
        if (resolved.Id != new CharacterId(b.Slot, b.Generation)) return Refuse("StaleRuntime");
        if (request.Operation == Guid.Empty) return Refuse("InvalidOperation");
        var target = new Vector3(t.X, t.Y, t.Z);
        string payload;
        try { payload = QualificationOperation.VectorPayload(target); } catch (ArgumentException e) { return Refuse("InvalidPayload", e.Message); }
        var op = new QualificationOperation(world, request.Operation, Actor, person, "Move", payload, current.AuthorityGeneration);
        durable.Check();
        if (current.Receipts.SingleOrDefault(x => x.Operation.Id == request.Operation) is { } previous)
            return previous.Operation.SameIntent(op) ? Refuse("Duplicate", receipt: Project(previous)) : Refuse("OperationConflict");
        if (!w.Characters.Cold(resolved.Id.Slot)!.IsPlayer) return Refuse("RejectedMembership");
        // C4: an identity that is in flight. The person is part of the intent, so the other seat cannot reuse it.
        if (flights.FirstOrDefault(x => x.Operation.Id == op.Id) is { } same)
        {
            if (!same.Operation.SameIntent(op)) return Refuse("OperationConflict");
            // The owner asked again (a retry, or after a reconnection): the answer goes to this connection from now on. Nothing is executed twice.
            same.Peer = peer; same.Request = request;
            peer.Send(new(Wire.Version, same.Arrived ? PlayWire.ArrivedKind : PlayWire.AdmittedKind, request.RequestId, same.Arrived ? PlayWire.ArrivedStatus : PlayWire.AdmittedStatus, Snapshot(check: false)));
            return null;
        }
        // C11 A3: a character that is down cannot walk; the engine would hold the order until the deadline and the joint commit with it.
        if (w.Characters.Cold(resolved.Id.Slot) is { Medical.Incapacitated: true } down)
            return Refuse("Incapacitated", $"{down.Name} is {(ReplicaBodies.IsDead(down) ? "dead" : "down")} and cannot walk");
        var from = w.Characters.Previous[resolved.Id.Slot].Position;
        if (Flat(from, target) is < MinMove or > MaxMove)
            return Refuse("InvalidTarget", $"FG1 supports {MinMove}-{MaxMove} unit moves from the character's position");
        // C3: a sealed group takes nothing new until it has been decided.
        if (groupSealed) return Refuse(PlayWire.CommitPendingStatus, "A joint commit is closing; nothing new is admitted until it has been decided. Send the order again afterwards");
        // A newer Move from the same owner supersedes that owner's own flight. The partial walk stays (D2); it gets no receipt. Other flights are not touched.
        if (flights.FirstOrDefault(x => x.Operation.Person == person) is { } mine)
            Abandon(mine, "Superseded", "A newer order from the same owner replaced this one; nothing was committed");
        // Step 3: provisional admission, in host order. No receipt, no revision change.
        // The witness was checked a few lines up, under the same gate hold: one check per admission. A second one here would stop the world
        // for another container read while the other seat's character is walking.
        var state = Snapshot(check: false);
        float speed = MathF.Max(1, w.Characters.Previous[resolved.Id.Slot].WalkSpeed);
        long deadline = w.Tick + (long)((Flat(from, target) / speed * 4 + 20) / w.TickSeconds);
        var flight = new Flight(++admissions, op, resolved.Id, target, from, deadline) { Peer = peer, Request = request, StartTick = w.Tick };
        flights.Add(flight);
        Log(new { kind = "admitted", operation = op.Id, person = person.ToString(), seat = peer.Session.Player, sequence = flight.Sequence, inFlight = flights.Count, tick = w.Tick, state.Revision, receipts = state.Receipts.Length });
        peer.Send(new(Wire.Version, PlayWire.AdmittedKind, request.RequestId, PlayWire.AdmittedStatus, state));
        // Step 4: the stock order enters the live world.
        w.Commands.Enqueue(new MoveOrder([resolved.Id], target) { Tick = w.Tick });
        return null;
    }

    #endregion

    #region Connections

    async Task ServeControl(TcpClient socket, CancellationToken stop)
    {
        using var peer = new Peer(socket);
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var writer = peer.Write(disconnected.Token);
        // C11 A4: why the session ended, for the log and for what happens to its state subscription (PlayWire.PingKind).
        string ended = "closed";
        try
        {
            while (true)
            {
                // C11 A4: a joined client pings every PlayWire.PingSeconds. A connection silent for longer than the heartbeat silence is lost (a cable
                // pulled, a laptop asleep, a router gone): it is closed and its seat freed, without waiting for the operating system to notice.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(disconnected.Token);
                idle.CancelAfter(TimeSpan.FromSeconds(heartbeatSilence));
                string? line;
                try { line = await Wire.ReadLine(socket.GetStream(), idle.Token); }
                catch (Exception e) when (e is OperationCanceledException or IOException or SocketException && idle.IsCancellationRequested && !disconnected.IsCancellationRequested)
                { ended = "timeout"; break; }
                if (line is null) break;
                Request request;
                try { request = Wire.Decode<Request>(line); }
                catch (JsonException) { peer.Send(new(Wire.Version, "result", Guid.Empty, "InvalidRequest")); continue; }
                // C11 A4: the heartbeat is answered at once, without the world's gate (a long tick or a commit must not look like a lost connection).
                if (request.Kind == PlayWire.PingKind && peer.Session is { } pinging && request.Session == pinging.Id)
                { peer.Send(new(Wire.Version, PlayWire.PongKind, request.RequestId, "Current")); continue; }
                if (request.Kind == PlayWire.LeaveKind && peer.Session is { } leaving && request.Session == leaving.Id)
                { ended = "left"; peer.Send(new(Wire.Version, "result", request.RequestId, PlayWire.LeftStatus)); break; }
                lock (gate)
                {
                    if (failed.IsCancellationRequested) break;
                    if (request.Version != Wire.Version) { peer.Send(new(Wire.Version, "result", request.RequestId, "UnsupportedVersion")); continue; }
                    if (peer.Session is null)
                    {
                        if (request.Kind != "hello") { peer.Send(new(Wire.Version, "result", request.RequestId, "HelloRequired")); continue; }
                        // The invitation is bound to its seat: a seat's name with another seat's invitation is refused like any wrong code.
                        var wanted = seats.FirstOrDefault(s => s.Player == request.Player);
                        if (wanted is null || request.JoinCode is null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                            System.Text.Encoding.UTF8.GetBytes(wanted.Invite), System.Text.Encoding.UTF8.GetBytes(request.JoinCode)))
                        { peer.Send(new(Wire.Version, "result", request.RequestId, "JoinDenied")); continue; }
                        // C11 A6: the authority's own checks, which no invitation can leave out: the same Crossroads build, and the same authoritative
                        // game data (base files and load order, GameDataIdentity). Nothing is seated and the seat stays free.
                        if (request.Build != BuildIdentity.Current)
                        {
                            Log(new { kind = "hello-refused", reason = "build", player = wanted.Player, build = request.Build ?? "none", host = BuildIdentity.Current });
                            peer.Send(new(Wire.Version, "result", request.RequestId, GameDataIdentity.BuildMismatchStatus, Detail: BuildIdentity.Prefix + BuildIdentity.Current));
                            continue;
                        }
                        if (GameDataIdentity.Differences(content.DataIdentity, request.Data) is { Length: > 0 } dataDifferences)
                        {
                            Log(new { kind = "hello-refused", reason = "data", player = wanted.Player, differences = dataDifferences,
                                host = GameDataIdentity.Digest(content.DataIdentity), joining = request.Data is null ? "none" : GameDataIdentity.Digest(request.Data) });
                            peer.Send(new(Wire.Version, "result", request.RequestId, GameDataIdentity.MismatchStatus, Detail: string.Join("; ", dataDifferences)));
                            continue;
                        }
                        // An occupied seat is never taken over: the person stays with the connection that holds it until that connection ends.
                        if (wanted.Peer is not null) { peer.Send(new(Wire.Version, "result", request.RequestId, "PlayerAlreadyConnected")); continue; }
                        var current = Snapshot();
                        // C11 A3: a seat without a living character joins too (it watches); its session says so.
                        peer.Session = new(Guid.NewGuid(), wanted.Player, wanted.Person.ToString(), HasLivingCharacter(wanted) ? null : wanted.Character);
                        wanted.Peer = peer; peers.Add(peer);
                        Log(new { kind = "player-joined", session = peer.Session, character = wanted.Character, current.World, current.Execution, current.Revision, current.Digest });
                        Reseat("joined " + wanted.Player);
                        // C11 assignment 2: the host's build, so a client of another kit refuses to join in plain words (BuildIdentity).
                        peer.Send(new(Wire.Version, "state", request.RequestId, "Current", current, Detail: BuildIdentity.Prefix + BuildIdentity.Current, Session: peer.Session));
                        continue;
                    }
                    if (request.Kind == "hello") { peer.Send(new(Wire.Version, "result", request.RequestId, "AlreadyJoined")); continue; }
                    if (request.Session != peer.Session.Id) { peer.Send(new(Wire.Version, "result", request.RequestId, "StaleSession")); continue; }
                    switch (request.Kind)
                    {
                        case "state": peer.Send(new(Wire.Version, "state", request.RequestId, "Current", Snapshot(), Session: peer.Session)); break;
                        case "move": if (Admit(peer, request) is { } refusal) peer.Send(refusal); break;
                        // C11 A3: the co-op actions (PlayHost.Coop.cs).
                        case var kind when Actions.TryGetValue(kind, out var action):
                            if (AdmitAction(peer, request, action.Kind, action.Type) is { } refused) peer.Send(refused);
                            break;
                        default: peer.Send(new(Wire.Version, "result", request.RequestId, "UnsupportedCommand", Snapshot())); break;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Evidence failures stop authority. Ordinary client disconnects do not.
            if (e is QualificationRecoveryRequired) lock (gate) { failure = e; failed.Cancel(); }
        }
        catch (Exception e) { lock (gate) { failure = e; failed.Cancel(); } }
        finally
        {
            lock (gate)
            {
                peers.Remove(peer);
                if (stop.IsCancellationRequested && ended == "closed") ended = "host-stopped";
                foreach (var s in seats)
                    if (ReferenceEquals(s.Peer, peer))
                    {
                        // The seat is free for its own invitation again; its character, its person and the seat's ownership stay in the world.
                        s.Peer = null;
                        Log(new { kind = "player-left", session = peer.Session, reason = ended, character = s.Character, inFlight = flights.Count(f => f.Operation.Person == s.Person) });
                        if (!failed.IsCancellationRequested) Reseat("left " + s.Player);
                    }
                if (ended == "timeout" && peer.Session is null) Log(new { kind = "connection-timeout", joined = false });
                // C11 A4: a session that timed out or left on purpose has no live view any more; its state subscription ends with it, so a half-open
                // stream cannot outlive the session (a reconnecting client subscribes again under its new session).
                if (ended is "timeout" or "left" && peer.Session is { } gone)
                    foreach (var sub in subscribers.Where(x => x.Session == gone.Id).ToArray()) { sub.Close(); Log(new { kind = "state-closed", session = gone.Id, reason = ended }); }
            }
            if (ended == "left") await Task.Delay(100);   // the `Left` answer goes out before the socket closes
            disconnected.Cancel(); peer.Close(); await writer;
        }
    }

    async Task ServeState(TcpClient socket, CancellationToken stop)
    {
        var subscriber = new Subscriber(socket);
        try
        {
            var id = new byte[16];
            // C11 A4: a subscription names its session at once; a connection that says nothing is not kept open.
            using (var named = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                named.CancelAfter(TimeSpan.FromSeconds(heartbeatSilence));
                await socket.GetStream().ReadExactlyAsync(id, named.Token);
            }
            lock (gate)
            {
                var wanted = new Guid(id);
                if (failed.IsCancellationRequested || seats.FirstOrDefault(s => s.Peer?.Session?.Id == wanted)?.Peer?.Session is not { } session) { subscriber.Close(); return; }
                subscriber.Session = session.Id;
                // The committed checkpoint first (witness-checked), then live frames.
                subscriber.Send(PlayWire.CheckpointMessage, Checkpoint(), droppable: false);
                subscribers.Add(subscriber);
                Log(new { kind = "state-subscribed", session = session.Id, seat = session.Player, revision = durable.Current.Checkpoint.Revision, tick = live.World.Tick });
            }
            // C11: the replica's requests for bodies arrive on the same connection; anything else from it ends the subscription.
            _ = Task.Run(() =>
            {
                try
                {
                    while (PlayWire.Read(socket.GetStream()) is { } message)
                    {
                        if (message.Type == PlayWire.DescribeMessage)
                        {
                            var asked = DescribeRequest.Decode(message.Payload);
                            Interlocked.Increment(ref describeRequests);
                            if (describeQueue.Count < 256) describeQueue.Enqueue((subscriber, asked.Numbers));
                        }
                        // C11 A3: asks for body states and for the ground list (read-only, served between ticks).
                        else if (message.Type == PlayWire.BodyAskMessage)
                        {
                            var asked = DescribeRequest.Decode(message.Payload);
                            Interlocked.Increment(ref bodyAsked);
                            if (bodyAsks.Count < 256) bodyAsks.Enqueue((subscriber, asked.Numbers));
                        }
                        else if (message.Type == PlayWire.GroundAskMessage) { if (groundAsks.Count < 64) groundAsks.Enqueue(subscriber); }
                        else break;
                    }
                }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
                subscriber.Close();
            }, stop);
            await subscriber.Write(stop);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or EndOfStreamException)
        {
            if (e is QualificationRecoveryRequired) lock (gate) { failure = e; failed.Cancel(); }
        }
        finally { lock (gate) subscribers.Remove(subscriber); subscriber.Close(); }
    }

    sealed class Peer(TcpClient socket) : IDisposable
    {
        public PlayerSession? Session { get; set; }
        readonly Channel<string> outgoing = Channel.CreateBounded<string>(64);
        public void Send(Response response)
        {
            var line = Wire.Encode(response);
            if (System.Text.Encoding.UTF8.GetByteCount(line) > Wire.MaxLineBytes || !outgoing.Writer.TryWrite(line)) Close();
        }
        public async Task Write(CancellationToken stop)
        {
            try
            {
                await foreach (var line in outgoing.Reader.ReadAllAsync(stop))
                    await Wire.WriteLine(socket.GetStream(), line, stop);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            finally { socket.Dispose(); }
        }
        public void Close() { outgoing.Writer.TryComplete(); socket.Dispose(); }
        public void Dispose() => Close();
    }

    sealed class Subscriber(TcpClient socket)
    {
        /// <summary>C11 A4: the session this subscription was opened for (it ends when that session times out or leaves).</summary>
        public Guid Session { get; set; }
        readonly Channel<(byte Type, byte[] Payload)> outgoing = Channel.CreateBounded<(byte, byte[])>(120);
        public void Send(byte type, byte[] payload, bool droppable)
        {
            // A frame is volatile and may be dropped under back-pressure. A checkpoint may not.
            if (!outgoing.Writer.TryWrite((type, payload)) && !droppable) Close();
        }
        public async Task Write(CancellationToken stop)
        {
            var stream = socket.GetStream();
            await foreach (var (type, payload) in outgoing.Reader.ReadAllAsync(stop))
            {
                var header = new byte[5]; header[0] = type;
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), payload.Length);
                await stream.WriteAsync(header, stop); await stream.WriteAsync(payload, stop);
            }
        }
        public void Close() { outgoing.Writer.TryComplete(); socket.Dispose(); }
    }

    #endregion

    public void Dispose() { live.Dispose(); durable.Dispose(); failed.Dispose(); }
}

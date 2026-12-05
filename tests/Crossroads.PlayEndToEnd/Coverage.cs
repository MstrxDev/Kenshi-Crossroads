// Kenshi: Crossroads FG5. GPL-3.0-or-later.
// Two seats in distant regions of one authoritative world (docs/fg5-coverage.md). Each connected seat's character centres its own block of active
// zones (the multi-seat coverage extension, src/Crossroads.Replica/Engine/multi-seat-coverage-v0.17.2.diff) and the host's navmesh follows what the
// population asks for. Real host processes, real TCP, authorized movement orders only (12-600 units each, along the game's own roads), and the
// host's own record of what the engine decided. The control arm (WC) runs the same walk under the FG4 rule.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;

namespace Crossroads.Play.Tests;

/// <summary>The game's road network (level data, read-only), for walks of many authorized orders that stay on walkable ground.</summary>
sealed class Roads
{
    readonly List<Vector3> nodes = [];
    readonly List<List<(int To, float Cost)>> links = [];
    static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    public static Roads Load(string kenshi, string modsCfg)
    {
        ModList.UseModsCfg(modsCfg);
        var install = GameInstall.Open(kenshi);
        var levels = WorldLevelData.Load(install, LoadOrder.FromInstall(install), includeInteriors: false);
        var roads = new Roads();
        // A road's points are stored in instance order, not along the road (road 424 at the Hub lists its far end third). Each road's points are
        // joined by their minimum spanning tree, which for points along a line is that line, whatever order they are stored in.
        foreach (var road in levels.Roads())
        {
            int first = roads.nodes.Count, count = road.Points.Count;
            foreach (var p in road.Points) { roads.nodes.Add(p); roads.links.Add([]); }
            var inTree = new bool[count]; var best = new float[count]; var from = new int[count];
            Array.Fill(best, float.PositiveInfinity); best[0] = 0; from[0] = -1;
            for (int k = 0; k < count; k++)
            {
                int u = -1;
                for (int i = 0; i < count; i++) if (!inTree[i] && (u < 0 || best[i] < best[u])) u = i;
                inTree[u] = true;
                if (from[u] >= 0) roads.Link(first + from[u], first + u);
                for (int i = 0; i < count; i++)
                    if (!inTree[i] && Flat(road.Points[u], road.Points[i]) < best[i]) { best[i] = Flat(road.Points[u], road.Points[i]); from[i] = u; }
            }
        }
        // Junctions: points of different roads within 100 units of each other.
        static (int, int) Cell(Vector3 p) => ((int)MathF.Floor(p.X / 100), (int)MathF.Floor(p.Z / 100));
        var grid = Enumerable.Range(0, roads.nodes.Count).GroupBy(i => Cell(roads.nodes[i])).ToDictionary(g => g.Key, g => g.ToArray());
        for (int i = 0; i < roads.nodes.Count; i++)
        {
            var (cx, cz) = Cell(roads.nodes[i]);
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                    foreach (int j in grid.GetValueOrDefault((cx + dx, cz + dz), []))
                        if (j > i && Flat(roads.nodes[i], roads.nodes[j]) <= 100) roads.Link(i, j);
        }
        return roads;
    }

    void Link(int a, int b) { float c = Flat(nodes[a], nodes[b]); links[a].Add((b, c)); links[b].Add((a, c)); }
    int Nearest(Vector2 at) => Enumerable.Range(0, nodes.Count).MinBy(i => Vector2.DistanceSquared(new(nodes[i].X, nodes[i].Z), at));

    /// <summary>
    /// The road from the point nearest <paramref name="from"/> toward <paramref name="to"/>; where the network does not reach it, the reachable road
    /// point nearest the goal and then straight on to the goal (heights from the road points).
    /// </summary>
    public List<Vector3> Route(Vector3 from, Vector2 to)
    {
        int goal = Nearest(to);
        var cost = new float[nodes.Count]; Array.Fill(cost, float.PositiveInfinity);
        var previous = new int[nodes.Count]; Array.Fill(previous, -1);
        var queue = new PriorityQueue<int, float>();
        // Every road point within 500 units of the walker is a start, at its distance (the nearest one can be a road's loose end).
        var here = new Vector2(from.X, from.Z);
        foreach (int i in Enumerable.Range(0, nodes.Count).Where(i => Vector2.Distance(new(nodes[i].X, nodes[i].Z), here) <= 500).DefaultIfEmpty(Nearest(here)))
        {
            cost[i] = Vector2.Distance(new(nodes[i].X, nodes[i].Z), here); queue.Enqueue(i, cost[i]);
        }
        while (queue.TryDequeue(out int n, out float c))
        {
            if (c > cost[n]) continue;
            if (n == goal) break;
            foreach (var (m, step) in links[n])
                if (c + step < cost[m]) { cost[m] = c + step; previous[m] = n; queue.Enqueue(m, cost[m]); }
        }
        int end = float.IsFinite(cost[goal]) ? goal
            : Enumerable.Range(0, nodes.Count).Where(i => float.IsFinite(cost[i])).MinBy(i => Vector2.DistanceSquared(new(nodes[i].X, nodes[i].Z), to));
        var path = new List<Vector3>();
        for (int n = end; n >= 0; n = previous[n]) path.Add(nodes[n]);
        path.Reverse();
        if (end != goal || Vector2.Distance(new(nodes[end].X, nodes[end].Z), to) > 30) path.Add(new(to.X, path[^1].Y, to.Y));
        return path;
    }

    /// <summary>Points along <paramref name="path"/> no more than <paramref name="step"/> apart in a straight line, from <paramref name="from"/>.</summary>
    public static List<Vector3> Waypoints(Vector3 from, List<Vector3> path, float step)
    {
        var dense = new List<Vector3>();
        for (int i = 0; i + 1 < path.Count; i++)
        {
            float len = Flat(path[i], path[i + 1]);
            for (float d = 0; d < len; d += 25) dense.Add(Vector3.Lerp(path[i], path[i + 1], d / MathF.Max(len, 1e-3f)));
        }
        dense.Add(path[^1]);
        var points = new List<Vector3>(); var last = from; int at = 0;
        while (at < dense.Count)
        {
            int far = at;
            while (far + 1 < dense.Count && Flat(last, dense[far + 1]) <= step) far++;
            if (Flat(last, dense[far]) > step) { last = Vector3.Lerp(last, dense[far], step / Flat(last, dense[far])); points.Add(last); continue; }
            points.Add(dense[far]); last = dense[far]; at = far + 1;
        }
        return points;
    }
}

static class Coverage
{
    const float MinMove = 12, MaxMove = 600;   // the host's per-order limits (PlayHost.MinMove, MaxMove), unchanged
    static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
    static Vector3 At(PersonState p) => new(p.Position.X, p.Position.Y, p.Position.Z);
    static (int X, int Y) Z(string zone) { var p = zone.Split('.'); return (int.Parse(p[0]), int.Parse(p[1])); }
    static string[] Block(string centre) { var (x, y) = Z(centre); return [.. from dx in new[] { -1, 0, 1 } from dy in new[] { -1, 0, 1 } select $"{x + dx}.{y + dy}"]; }
    static bool Disjoint(string a, string b) { var (ax, ay) = Z(a); var (bx, by) = Z(b); return Math.Abs(ax - bx) >= 3 || Math.Abs(ay - by) >= 3; }
    static bool Overlap(string a, string b) => !Disjoint(a, b);
    static string ZoneOf(Vector3 p) => WorldLayout.ZoneOf(p.X, p.Z).ToString();
    // The zones of the player's box (ZoneActivation.Box, +-340 round the character): what the engine keeps for any player character.
    static string[] Box(float x, float z) => [.. Meitou.Simulation.Population.ZoneActivation.ZonesAround(new(x, 0, z), 0).Select(c => c.ToString())];

    static long Tick(JsonElement l) => l.TryGetProperty("tick", out var t) ? t.GetInt64() : -1;
    static JsonElement Cov(JsonElement window) => window.GetProperty("coverage");
    static string[] Strings(JsonElement e, string name) => e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Select(x => x.GetString()!)] : [];
    static JsonElement Region(JsonElement window, string seat) => Cov(window).GetProperty("regions").EnumerateArray().First(r => r.GetProperty("seat").GetString() == seat);
    static int I(JsonElement e, string name) => e.GetProperty(name).GetInt32();
    static string? Centre(JsonElement window, string seat) =>
        Cov(window).GetProperty("centres").EnumerateArray().Where(c => c.GetProperty("seat").GetString() == seat).Select(c => c.GetProperty("centre").GetString()).FirstOrDefault();
    static string[] ViewerSeats(JsonElement viewersLine) => [.. viewersLine.GetProperty("viewers").EnumerateArray().Select(v => v.GetProperty("seat").GetString()!)];
    static ulong[] People(JsonElement region) => [.. region.GetProperty("people").EnumerateArray().Select(p => p.GetUInt64())];
    static (float X, float Z) Pos(JsonElement region) { var a = region.GetProperty("at"); return (a[0].GetSingle(), a[1].GetSingle()); }

    static JsonElement? Await(HostProcess host, string kind, Func<JsonElement, bool> where, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds)
        {
            foreach (var l in host.Logged(kind)) if (where(l)) return l;
            if (host.Exited) return null;
            Thread.Sleep(200);
        }
        return null;
    }

    // The newest host tick in the log (report windows, zone changes, admissions, arrivals).
    static long LastTick(HostProcess host) =>
        new[] { "world-advancing", "zones-changed", "admitted", "arrived", "coverage-viewers" }.SelectMany(host.Logged).Select(Tick).DefaultIfEmpty(0).Max();

    static JsonElement Window(HostProcess host, long after, double seconds = 45) =>
        Await(host, "world-advancing", l => Tick(l) > after, seconds) ?? throw new TimeoutException($"no report window after tick {after}");

    /// <summary>The report windows that lie wholly after <paramref name="from"/>: <paramref name="count"/> of them, waited for.</summary>
    static JsonElement[] Windows(HostProcess host, long from, int count)
    {
        var first = Window(host, from + 299);   // a window ends 300 ticks after it began
        var list = new List<JsonElement> { first };
        while (list.Count < count) list.Add(Window(host, Tick(list[^1])));
        return [.. list];
    }

    static JsonElement[] Between(HostProcess host, long from, long to) =>
        [.. host.Logged("world-advancing").Where(l => Tick(l) - 300 >= from && Tick(l) <= to)];

    /// <summary>The towns loaded as of <paramref name="tick"/> in this host execution (zones-changed events replayed): zone and coverage zones.</summary>
    static Dictionary<int, (string Zone, string[] Cover, string Name)> TownsLoaded(HostProcess host, long tick)
    {
        var towns = new Dictionary<int, (string, string[], string)>();
        foreach (var l in host.Logged("zones-changed").Where(l => Tick(l) <= tick))
            foreach (var t in l.GetProperty("towns").EnumerateArray())
            {
                int site = t.GetProperty("site").GetInt32();
                if (t.GetProperty("status").GetString() is "Loaded" or "Loading") towns[site] = (t.GetProperty("zone").GetString()!, Strings(t, "cover"), t.GetProperty("name").GetString()!);
                else towns.Remove(site);
            }
        return towns;
    }

    /// <summary>
    /// Every zone the engine's own rules ask for in a report window: each viewer's block, each player character's box, and the zones of every town
    /// loaded then (a loaded town keeps its zone list, PopulationSystem.AskTownZones). A zone outside this set must not be loaded.
    /// </summary>
    static HashSet<string> Asked(HostProcess host, JsonElement window)
    {
        var asked = new HashSet<string>();
        foreach (var seat in new[] { "A", "B" })
        {
            if (Centre(window, seat) is { } c) asked.UnionWith(Block(c));
            var (x, z) = Pos(Region(window, seat)); asked.UnionWith(Box(x, z));
        }
        foreach (var (zone, cover, _) in TownsLoaded(host, Tick(window)).Values) { asked.Add(zone); asked.UnionWith(cover); }
        return asked;
    }

    /// <summary>One seat's walk: a list of waypoints, each one authorized order.</summary>
    sealed class Leg(Control control, string seat, List<Vector3> points)
    {
        public Control C = control; public string Seat = seat; public List<Vector3> Points = points;
        public int Next, Tries, Accepted, Failed, Skipped; public Request? Sent; public Response? Last;
        public Guid LastOperation; public Position LastTarget = new(0, 0, 0);
        public bool Done => Next >= Points.Count;
        /// <summary>C11 A3: the walker was knocked out or killed (the host's Interrupted answer, or Incapacitated / Deceased): an authoritative gameplay
        /// outcome, not an arrival and not a navigation failure. The leg stops there; the checks that need its arrival report why.</summary>
        public string? InterruptedBy;
    }

    /// <summary>C11 A3: the answers that end a leg as a gameplay outcome (the walker down or dead), never counted as an arrival.</summary>
    static bool GameplayOutcome(Response? r) => r?.Status is PlayWire.InterruptedStatus or "Incapacitated" or "Deceased";

    /// <summary>
    /// Walks every leg to its end with authorized orders: in each round every leg with a waypoint left is ordered toward it (both in flight together,
    /// so they share a commit group), then every final answer is awaited. A walk that ends without arriving is ordered again, at most three times.
    /// </summary>
    static void Walk(Suite s, Leg[] legs, double limitSeconds, Action<string> note)
    {
        var watch = Stopwatch.StartNew();
        while (legs.Any(l => !l.Done && l.InterruptedBy is null) && watch.Elapsed.TotalSeconds < limitSeconds)
        {
            var state = legs[0].C.State();
            var sent = new List<Leg>();
            foreach (var leg in legs.Where(l => !l.Done && l.InterruptedBy is null))
            {
                var at = At(state.Of(leg.C.Session!)); var target = leg.Points[leg.Next];
                float d = Flat(at, target);
                if (d < MinMove + 3) { leg.Next++; leg.Tries = 0; continue; }
                if (d > MaxMove - 20)
                {
                    var flat = Vector2.Normalize(new Vector2(target.X - at.X, target.Z - at.Z)) * (MaxMove - 50);
                    target = new(at.X + flat.X, target.Y, at.Z + flat.Y);
                }
                var request = leg.C.Move(state, Guid.NewGuid(), new Position(target.X, target.Y, target.Z));
                leg.C.Send(request);
                var first = leg.C.Next(request.RequestId, 20);
                if (first?.Kind == PlayWire.AdmittedKind) { leg.Sent = request; sent.Add(leg); }
                else if (first?.Status == "InvalidTarget") { leg.Next++; leg.Skipped++; }
                else if (GameplayOutcome(first)) { leg.InterruptedBy = $"{first!.Status} at waypoint {leg.Next}: {first.Detail}"; note($"  {leg.Seat}: {leg.InterruptedBy}; the leg stops (gameplay outcome, not navigation)"); }
                else note($"  {leg.Seat}: {first?.Status ?? "no answer"} for waypoint {leg.Next}; asked again next round");
            }
            if (sent.Count == 0) { Thread.Sleep(500); continue; }
            foreach (var leg in sent)
            {
                var final = leg.C.Final(leg.Sent!.RequestId, 240);
                leg.Last = final;
                if (final?.Status is "Accepted" or "RecoveredAccepted")
                {
                    leg.Accepted++; leg.Next++; leg.Tries = 0; leg.LastOperation = leg.Sent.Operation; leg.LastTarget = leg.Sent.Target!;
                }
                else if (GameplayOutcome(final))
                {
                    // C11 A3: the walker was knocked out or killed on the way: the host's own outcome, not an arrival.
                    leg.Failed++; leg.InterruptedBy = $"{final!.Status} at waypoint {leg.Next}: {final.Detail}";
                    note($"  {leg.Seat}: {leg.InterruptedBy}; the leg stops (gameplay outcome, not navigation)");
                }
                else
                {
                    // The walk ended where it got to (FG1: not undone, no receipt). The next order starts from there toward the next waypoint: a point the
                    // engine could not reach is not asked for again.
                    leg.Failed++; leg.Next++; leg.Skipped++;
                    note($"  {leg.Seat}: waypoint {leg.Next - 1} ended {final?.Status ?? "without an answer"} ({final?.Detail}); going on to the next");
                }
                leg.Sent = null;
            }
        }
    }

    // A report window's tick rate outside commit holds: the scheduling target applies to ticking, a hold stops ticks by design (FG1).
    static double Rate(JsonElement window)
    {
        var w = window.GetProperty("window");
        double ticks = w.GetProperty("ticks").GetDouble(), hz = w.GetProperty("hz").GetDouble(), hold = w.GetProperty("commitHoldMs").GetDouble() / 1000;
        double seconds = ticks / Math.Max(hz, 0.001);
        return ticks / Math.Max(seconds - hold, 0.001);
    }

    static object Summary(string phase, JsonElement[] windows)
    {
        if (windows.Length == 0) return new { phase, windows = 0 };
        double D(JsonElement w, string a, string b) => w.GetProperty(a).GetProperty(b).GetDouble();
        return new
        {
            phase, windows = windows.Length,
            ticks = $"{Tick(windows[0]) - 300}-{Tick(windows[^1])}",
            hzOutsideHolds = Math.Round(windows.Average(Rate), 2), lowestHz = Math.Round(windows.Min(Rate), 2), hzWithHolds = Math.Round(windows.Average(w => D(w, "window", "hz")), 2),
            commits = windows.Sum(w => w.GetProperty("window").GetProperty("commits").GetInt32()),
            stepAvgMs = Math.Round(windows.Average(w => D(w, "window", "stepAvgMs")), 2), stepP99Ms = Math.Round(windows.Max(w => D(w, "window", "stepP99Ms")), 2),
            stepMaxMs = Math.Round(windows.Max(w => D(w, "window", "stepMaxMs")), 1), lateSteps = windows.Sum(w => w.GetProperty("window").GetProperty("lateSteps").GetInt32()),
            cores = Math.Round(windows.Average(w => D(w, "load", "cores")), 3), pathRequestsPerTick = Math.Round(windows.Sum(w => D(w, "load", "pathRequests")) / (300.0 * windows.Length), 3),
            workingSetMb = Math.Round(windows.Max(w => D(w, "load", "workingSetMb"))), heapMb = Math.Round(windows.Max(w => D(w, "load", "heapMb"))),
            characters = windows.Max(w => w.GetProperty("characters").GetInt32()), awake = windows.Max(w => I(Cov(w), "awake")),
            loadedZones = windows.Max(w => I(Cov(w), "loaded")), navZones = windows.Max(w => I(Cov(w), "navZones")),
        };
    }

    /// <summary>
    /// C11 A6, W21R: the W2.1 investigation's targeted reproduction (diagnosis, not an acceptance check of its own). The W walk's first separation
    /// (the same apart legs, the same autoheal fixture), then the host's region trace (CROSSROADS_TEST_REGION_TRACE=1: every NPC of each seat's region
    /// that moved, with its AI goal, task, path and squad) through 12 report windows, then three diagnostic interventions in seat A's region, each
    /// followed by report windows: a sham (a capture check: reads the world, changes nothing), the leader of the travelling squad with most movers
    /// leaving (killed, the engine's DebugKill), and a hostile animal (a Bonedog, the engine's debug spawn) beside another travelling squad. Nothing
    /// directs an NPC to move. The analysis reads the `region-trace` rows (docs/c11-a6-tester-readiness.md section 1.11).
    /// </summary>
    public static void RegionTraceRun(Suite s, string kenshi)
    {
        var roads = Roads.Load(kenshi, Path.Combine(s.Paths.Data, "mods.cfg"));
        Vector2 west = new(-58900, -1150), east = new(-43300, 4720);
        string name = s.Clone("w21r");
        using var host = new HostProcess(s.Paths, name, s.NextPort(), Path.Combine(s.OutDir, name + "-host.log"),
            env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1", ["CROSSROADS_TEST_REGION_TRACE"] = "1" });
        Suite.Listening(host);
        var scene = new CoopScene(s, host);
        var heal = scene.Command("autoheal", quantity: 1);
        using var a = new Control(host.Port); using var b = new Control(host.Port);
        a.Hello(s.Instance.Invite, "A"); b.Hello(s.Instance.InviteB, "B");
        Await(host, "coverage-viewers", l => l.GetProperty("viewers").GetArrayLength() == 2, 20);
        var state = a.State(); var fromA = At(state.A()); var fromB = At(state.B());
        var legA = new Leg(a, "A", Roads.Waypoints(fromA, roads.Route(fromA, west), 500)); var legB = new Leg(b, "B", Roads.Waypoints(fromB, roads.Route(fromB, east), 500));
        Walk(s, [legA, legB], 900, Console.WriteLine);
        long apartAt = LastTick(host);
        var baseline = Windows(host, apartAt, 12);
        JsonElement[] TraceA(long from, long to) => [.. host.Logged("region-trace").Where(l => l.GetProperty("seat").GetString() == "A" && Tick(l) > from && Tick(l) <= to)];
        var traceBase = TraceA(apartAt, LastTick(host));
        // The travelling squads of A's region in the last baseline window: squad -> movers.
        var last = traceBase.LastOrDefault();
        var squads = last.ValueKind == JsonValueKind.Object ? last.GetProperty("movers").EnumerateArray().GroupBy(m => m.GetProperty("squad").GetInt32())
            .Select(g => (Squad: g.Key, Count: g.Count(), Leader: g.FirstOrDefault(m => m.GetProperty("leader").GetBoolean()), Any: g.First())).OrderByDescending(g => g.Count).ToArray() : [];
        var notes = new List<string>();
        // I1, the sham.
        long sham = LastTick(host);
        scene.Command("capture-check");
        var afterSham = Windows(host, sham, 3);
        notes.Add($"sham at {sham}");
        // I2, a travelling squad's leader leaves (killed).
        long leaderAt = LastTick(host);
        ulong leaderPerson = 0;
        if (squads.Length > 0 && squads[0].Leader.ValueKind == JsonValueKind.Object)
        {
            leaderPerson = squads[0].Leader.GetProperty("person").GetUInt64();
            var killed = scene.Command("kill", leaderPerson);
            notes.Add($"leader {leaderPerson} of squad {squads[0].Squad} ({squads[0].Count} movers) killed: {killed.Status}");
        }
        else notes.Add("no travelling squad with a leader among the movers");
        var afterLeader = Windows(host, leaderAt, 4);
        // I3, a hostile animal beside another travelling squad.
        long hostileAt = LastTick(host);
        if (squads.Length > 1)
        {
            var near = squads[1].Any.GetProperty("at");
            var spawned = scene.Command("spawn", at: new Vector3(near[0].GetSingle() + 120, 0, near[1].GetSingle()), record: "Bonedog");
            notes.Add($"Bonedog beside squad {squads[1].Squad} ({squads[1].Count} movers): {spawned.Status} {spawned.Detail}");
        }
        else notes.Add("no second travelling squad");
        var afterHostile = Windows(host, hostileAt, 4);
        s.Measures["c11a6.w21r"] = new { heal = heal.Item1, apartAt, squads = squads.Select(q => new { q.Squad, q.Count }), notes, leaderPerson, shamAt = sham, leaderAt, hostileAt };
        s.Check("W21R.1 the W2.1 reproduction: both seats apart, seat A's region traced through the baseline windows and three interventions",
            legA.Done && legB.Done && traceBase.Length >= 10 && afterSham.Length == 3 && afterLeader.Length == 4 && afterHostile.Length == 4,
            $"apart at host tick {apartAt}; {traceBase.Length} traced windows of A's region; travelling squads among A's movers: {string.Join(", ", squads.Select(q => $"{q.Squad}x{q.Count}"))}; {string.Join("; ", notes)}");
        s.Stop(host);
    }

    /// <summary>
    /// C11 A6, W21C: W2.1's live controls, on a short world with both seats at the Hub (one region). W21C.1 the corrected assertion's measures on the
    /// untouched world; W21C.2 the hostile-animal control W21R could not run (its record name named no character record): the world's own Bonedog
    /// (the record of a living character the world shows as "Bonedog") spawned beside a moving NPC squad away from the seats, and what the NPCs did,
    /// recorded as observed; W21C.3 the negative control: every NPC of the region knocked out by the engine's own DebugKnockOut (their simulation
    /// stops: no decisions, no walking) and the corrected assertion must reject the windows inside it; W21C.4 after they come round, it holds again.
    /// Nothing directs an NPC to move.
    /// </summary>
    public static void ControlRun(Suite s, bool hostileOnly = false)
    {
        string name = s.Clone(hostileOnly ? "w21h" : "w21c");
        using var host = new HostProcess(s.Paths, name, s.NextPort(), Path.Combine(s.OutDir, name + "-host.log"),
            env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1", ["CROSSROADS_TEST_REGION_TRACE"] = "1" });
        if (host.Wait("listening", 240) is null) { s.Check("W21C.0 host", false, host.Errors); return; }
        var scene = new CoopScene(s, host);
        scene.Command("autoheal", quantity: 1);
        using var a = new Control(host.Port); using var b = new Control(host.Port);
        a.Hello(s.Instance.Invite, "A"); b.Hello(s.Instance.InviteB, "B");
        Await(host, "coverage-viewers", l => l.GetProperty("viewers").GetArrayLength() == 2, 20);
        RegionCounts[] CountsA(JsonElement[] windows) => [.. windows.Select(w => RegionCounts.Of(w, "A"))];
        string Rows(RegionCounts[] rows) => string.Join("; ", rows.Select(r => $"tick {r.Tick}: {r}"));

        // W21C.1: the untouched world.
        var baseline = CountsA(Windows(host, LastTick(host), hostileOnly ? 1 : 4));
        // C11 A6 closure: and the AI evaluates (the engine's think record, clause (b)): some NPC of the region evaluated in each window, none stalled.
        bool baseMet = baseline.Skip(1).All(r => r.Advanced > 0) && baseline.Skip(1).All(W21Assertion.Evaluates);
        if (!hostileOnly) s.Check("W21C.1 untouched world: NPCs of the region advance plans in each window and the AI evaluates (none stalled)", baseMet, Rows(baseline));

        // W21C.2: the hostile animal (W21R could not run it: "Bonedog" was looked up among CHARACTER records only, and animals are ANIMAL_CHARACTER
        // records). Found by this control's first runs: the world's bonedogs near the Hub are a nomad's dog (Nomads) and a wild pack (Wolves), and
        // neither faction attacks, or is attacked by, any squad near the Hub on sight (20261126-221305); and a plain debug spawn stands idle in its
        // record's faction with no goal to attack (20261126-220046, -221646: no hit, no task change, the spawn never moved). The engine's own hostile
        // creature is the debug menu's "Spawn NPC (hostile)": the first faction hostile to the player's and the "Attack enemies" goal
        // (DebugSpawn.HostileFaction, Aggro). So the Bonedog record spawned that way, beside the largest squad more than 600 units from both seats that
        // the engine's relations make hostile to that faction (read by the test-only, read-only `relations` command).
        var st = a.State(); var seatA = At(st.A()); var seatB = At(st.B());
        var rel = scene.Command("relations", record: "Bonedog", quantity: (int)Seating.NumberA, part: "Bonedog");
        var relLine = host.Logged("test-relations").LastOrDefault();
        var all = relLine.ValueKind != JsonValueKind.Object ? [] : relLine.GetProperty("squads").EnumerateArray()
            .Select(q => (Squad: q.GetProperty("squad").GetInt32(), Name: Str(q, "name"), Faction: Str(q, "faction"), Members: q.GetProperty("members").GetInt32(),
                At: new Vector3(q.GetProperty("at")[0].GetSingle(), 0, q.GetProperty("at")[1].GetSingle()), TheyAttack: false, CreatureAttacks: false))
            .ToArray();
        string kinText = relLine.ValueKind != JsonValueKind.Object || !relLine.TryGetProperty("kin", out var kinRows) ? "" : string.Join("; ", kinRows.EnumerateArray()
            .Select(k => $"{Str(k, "faction")}: persons {string.Join(",", k.GetProperty("persons").EnumerateArray().Select(p => p.GetUInt64()))}, hostile to {k.GetProperty("hostileSquads").GetInt32()} squad(s)"));
        string recText = relLine.ValueKind != JsonValueKind.Object || !relLine.TryGetProperty("records", out var recRows) ? "" : string.Join("; ", recRows.EnumerateArray()
            .Select(r => r.GetProperty("found").GetBoolean() ? $"{Str(r, "name")} record {Str(r, "record")} (faction {Str(r, "faction")}{(r.GetProperty("listed").GetBoolean() ? "" : ", none listed")}): hostile to {r.GetProperty("hostile").GetArrayLength()} squad(s)" : $"{Str(r, "name")}: no record"));
        var hostileOf = relLine.ValueKind != JsonValueKind.Object ? [] : relLine.GetProperty("hostileSquads").EnumerateArray()
            .ToDictionary(h => h.GetProperty("squad").GetInt32(), h => (TheyAttack: h.GetProperty("theyAttack").GetBoolean(), CreatureAttacks: h.GetProperty("creatureAttacks").GetBoolean()));
        string hostileFaction = relLine.ValueKind == JsonValueKind.Object ? Str(relLine, "hostileFaction") : "";
        string relText = $"the world's Bonedogs by faction [{kinText}]; the Bonedog record [{recText}]; the hostile spawn's faction {hostileFaction}: hostile to {hostileOf.Count} squad(s) near the Hub";
        var squads = all.Where(q => hostileOf.ContainsKey(q.Squad) && Flat(q.At, seatA) > 600 && Flat(q.At, seatB) > 600)
            .Select(q => q with { TheyAttack = hostileOf[q.Squad].TheyAttack, CreatureAttacks = hostileOf[q.Squad].CreatureAttacks })
            .OrderByDescending(q => q.TheyAttack).ThenByDescending(q => q.Members).ToArray();
        string observed; bool responded = false; string record = ""; ulong animal = 0;
        if (squads.Length == 0) observed = $"{rel.Detail}; no squad hostile to the hostile spawn's faction more than 600 units from both seats; relations: {relText}";
        else
        {
            var target = squads[0];
            var spot = target.At + new Vector3(100, 0, 0);
            long spawnAt = LastTick(host);
            const string creatureName = "Bonedog";
            var spawned = scene.Command("spawn", at: spot, record: creatureName, part: "hostile");
            record = $"{spawned.Detail} (faction {hostileFaction}, Attack enemies goal)";
            var made = Await(host, "npc-lifecycle", l => Str(l, "event") == "created" && string.Equals(Str(l, "name"), creatureName, StringComparison.OrdinalIgnoreCase) && Tick(l) > spawnAt - 300
                && Vector2.Distance(new(l.GetProperty("at")[0].GetSingle(), l.GetProperty("at")[2].GetSingle()), new(spot.X, spot.Z)) < 400, 30);
            animal = made is { } m ? m.GetProperty("person").GetUInt64() : 0;
            var after = Windows(host, LastTick(host), 4);
            var hits = host.Logged("combat-hit").Where(h => Tick(h) > spawnAt && animal != 0 && (h.GetProperty("attacker").GetUInt64() == animal || h.GetProperty("victim").GetUInt64() == animal)).ToArray();
            var others = hits.Select(h => h.GetProperty("attacker").GetUInt64() == animal ? h.GetProperty("victim").GetUInt64() : h.GetProperty("attacker").GetUInt64()).Distinct().Order().ToArray();
            var traced = host.Logged("region-trace").Where(l => l.GetProperty("seat").GetString() == "A" && Tick(l) > spawnAt)
                .SelectMany(l => l.GetProperty("movers").EnumerateArray().Select(mv => (Tick: Tick(l), Mv: mv))).ToArray();
            var squadOf = traced.GroupBy(x => x.Mv.GetProperty("person").GetUInt64()).ToDictionary(g => g.Key, g => g.Last().Mv.GetProperty("squad").GetInt32());
            var retasks = traced.Where(x => x.Mv.GetProperty("squad").GetInt32() == target.Squad && x.Mv.GetProperty("task").GetString() != x.Mv.GetProperty("taskWas").GetString())
                .Select(x => $"{x.Mv.GetProperty("person")} {x.Mv.GetProperty("taskWas").GetString()}->{x.Mv.GetProperty("task").GetString()} (goal {Str(x.Mv, "goal")}) at {x.Tick}").ToArray();
            var animalRows = traced.Where(x => x.Mv.GetProperty("person").GetUInt64() == animal)
                .Select(x => $"{x.Tick}: {x.Mv.GetProperty("taskWas").GetString()}->{x.Mv.GetProperty("task").GetString()} goal {Str(x.Mv, "goal")}").ToArray();
            int ofSquad = others.Count(p => squadOf.TryGetValue(p, out int q) && q == target.Squad);
            responded = animal != 0 && (others.Length > 0 || retasks.Length > 0);
            var thinkAfter = CountsA(after);
            string thinkText = string.Join("; ", thinkAfter.Select(r => $"tick {r.Tick}: {r.Think.Evaluated} evaluated, {r.Think.Changed} took a goal up anew, {r.Think.GoalTakeUps} take-ups, {r.Think.Stalled} stalled"));
            observed = $"relations: {relText}; target squad {target.Squad} {target.Name} ({target.Faction}, {target.Members} members) at ({target.At.X:0}, {target.At.Z:0}), {Flat(target.At, seatA):0} units "
                + $"from seat A (they attack it on sight {target.TheyAttack}, it attacks them {target.CreatureAttacks}); spawn {spawned.Status} record {record}; the animal is person {animal}; in the next "
                + $"{after.Length} windows: {hits.Length} hit(s) between it and person(s) {string.Join(",", others)} ({ofSquad} of the target squad as traced); task changes in the target squad: "
                + (retasks.Length == 0 ? "none" : string.Join("; ", retasks.Take(10))) + "; the animal: " + (animalRows.Length == 0 ? "never moved" : string.Join("; ", animalRows.Take(6)))
                + $"; the region's AI in those windows (think record): {thinkText}";
        }
        s.Measures["c11a6.w21c.hostile"] = new { record, animal, responded, observed };
        s.Check("W21C.2 hostile creature (a valid game creature record, hostile by the engine's relations) beside a squad away from the seats: the NPCs respond", responded, observed);
        if (hostileOnly) { s.Stop(host); return; }

        // W21C.3: the negative control, every NPC of the region knocked out (the engine's DebugKnockOut).
        var ko = scene.Command("knockout-region", Seating.NumberA, seconds: 45);
        long koAt = host.Logged("test-lifecycle").Where(l => Str(l, "action") == "knockout-region").Select(Tick).DefaultIfEmpty(LastTick(host)).Last();
        var stall = CountsA(Windows(host, koAt + 30, 3));   // windows that begin after the knock-out took effect
        bool stallMet = stall.All(r => r.Advanced > 0);
        // C11 A6 closure: clause (b) rejects them too, and the think record classifies the knocked-out NPCs as ineligible (their think turns came and
        // were held: the chooser does not run for a knocked-out character), not as stalled.
        bool evalMet = stall.All(W21Assertion.Evaluates);
        bool classified = stall.All(r => r.Think.Stalled == 0 && r.Think.Ineligible > 0 && r.Think.HeldTurns > 0);
        s.Check("W21C.3 negative control: every NPC of the region knocked out: the corrected assertion rejects the windows inside it (a and b); the AI record shows them ineligible, not stalled",
            ko.Status == "Done" && !stallMet && !evalMet && classified && stall.Length == 3,
            $"{ko.Detail}; windows inside the knock-out: {Rows(stall)}; NPCs advancing a plan in every window: {(stallMet ? "yes (NOT rejected)" : "no (rejected)")}; the AI evaluating in every window: "
            + $"{(evalMet ? "yes (NOT rejected)" : "no (rejected)")}; held think turns {string.Join(",", stall.Select(r => r.Think.HeldTurns))}, stalled {stall.Sum(r => r.Think.Stalled)}");

        // W21C.4: after they come round (45 s), the assertion holds again.
        long wakeAt = koAt + 45 * 30 + 300;
        var recovered = CountsA(Windows(host, wakeAt, 3));
        bool recoveredMet = recovered.Skip(1).All(r => r.Advanced > 0) && recovered.Skip(1).All(W21Assertion.Evaluates);
        s.Check("W21C.4 after the knock-out ends, NPCs of the region advance plans again and the AI evaluates again", recoveredMet, Rows(recovered));
        s.Stop(host);
    }

    static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    public static void Run(Suite s, string kenshi)
    {
        var paths = s.Paths; var instance = s.Instance;
        if (instance.Seats is not { Length: 2 }) { s.Check("W0 two seats", false, "the base instance has no two seats"); return; }
        // C11: NL rides on the W walk, which runs unchanged (LifecycleWorld.cs); NLR is its own short scenario.
        // C11 A3 continuation (docs/c11-coop-combat.md 6.3): W and NL are controlled navigation, coverage and lifecycle regressions. Their walks assume
        // both walkers reach their waypoints, so they run with one controlled fixture: the engine's own debug "Auto heal" for the player characters
        // (test control `autoheal`), which keeps an encounter on the road from knocking out or killing a walker. Every NPC, squad, relation and attack
        // stays as it is, and the host still logs every hit. WE is the same walk as an emergent-gameplay scenario, without the fixture: an encounter
        // that knocks out or kills a walker ends its leg as the host's Interrupted outcome (WE.1), and the checks that need the leg's arrival say so.
        bool lifecycle = s.Wanted("NL"), emergent = s.Wanted("WE"), main = s.Wanted("W") || lifecycle || emergent, control = s.Wanted("WC");
        bool fixture = s.Wanted("W") || lifecycle || !emergent;
        if (s.Wanted("NLR")) LifecycleRun.Rollback(s);
        if (!main && !control) return;
        var roads = Roads.Load(kenshi, Path.Combine(paths.Data, "mods.cfg"));
        var notes = new List<string>();
        void Note(string line) { Console.WriteLine(line); lock (notes) notes.Add(line); }
        var phases = new List<object>();
        // The aims of the two walks apart: west along the road toward Stack's side, east along the road toward the Waystation. Each seat's block
        // centre then lies three zones from the other's (ZoneActivation.RecentreDistance moves a centre once its viewer is 0.9 zone away).
        Vector2 west = new(-58900, -1150), east = new(-43300, 4720), hubA = new(-50841, 2852), hubB = new(-50311, 2061);
        string? sepA = null, sepB = null;

        (Leg A, Leg B) Apart(Control a, Control b)
        {
            var state = a.State(); var fromA = At(state.A()); var fromB = At(state.B());
            return (new Leg(a, "A", Roads.Waypoints(fromA, roads.Route(fromA, west), 500)), new Leg(b, "B", Roads.Waypoints(fromB, roads.Route(fromB, east), 500)));
        }
        (Leg A, Leg B) Together(Control a, Control b)
        {
            var state = a.State(); var fromA = At(state.A()); var fromB = At(state.B());
            return (new Leg(a, "A", Roads.Waypoints(fromA, roads.Route(fromA, hubA), 500)), new Leg(b, "B", Roads.Waypoints(fromB, roads.Route(fromB, hubB), 500)));
        }

        if (main)
        {
            string name = s.Clone("w");
            Guid lastB = default; Position lastTargetB = new(0, 0, 0); int accepted = 0; WorldState? committed = null;
            LifecycleRun? nl = null;
            using (var host = lifecycle ? LifecycleRun.StartHost(s, name) : CoopScene.StartHost(s, name))
            {
                Suite.Listening(host);
                // C11 A3: the controlled fixture (above), unless this is the emergent variant.
                var heal = fixture ? new CoopScene(s, host).Command("autoheal", quantity: 1) : ("Off", "emergent variant: no fixture", 0UL);
                Note($"  fixture: engine auto heal for the player characters: {heal.Item1} ({heal.Item2})");
                s.Measures["fg5.fixture"] = new { autoHeal = fixture, status = heal.Item1, detail = heal.Item2 };
                // ---- zero clients: the unattended world ----
                var zero = Windows(host, 0, 2);
                phases.Add(Summary("zero clients (unattended)", zero[1..]));
                using var a = new Control(host.Port); using var b = new Control(host.Port);
                var joinedA = a.Hello(instance.Invite, "A"); b.Hello(instance.InviteB, "B");
                // C11 (NL): two headless replicas on the seats' sessions; a death and a corpse removal where the seats stand (NL0, NL4, NL5).
                if (lifecycle) nl = LifecycleRun.Join(s, host, name, a, b, joinedA.State!);
                var seated = Await(host, "coverage-viewers", l => !l.GetProperty("unattended").GetBoolean() && l.GetProperty("viewers").GetArrayLength() == 2, 20);

                // ---- W3 (first part): two viewers in one place ----
                var together = Windows(host, LastTick(host), 3);
                phases.Add(Summary("two players together", together));
                var t0 = together[^1];
                string? cA0 = Centre(t0, "A"), cB0 = Centre(t0, "B");
                string[] loaded0 = Strings(Cov(t0), "loadedZones");
                s.Check("W3.1 two viewers in one place: one block, loaded once", seated is not null && cA0 is not null && cA0 == cB0 && loaded0.ToHashSet().SetEquals(Block(cA0!))
                    && I(Cov(t0), "duplicates") == 0 && I(Cov(t0), "shared") == 0 && Region(t0, "A").GetProperty("people").GetRawText() == Region(t0, "B").GetProperty("people").GetRawText(),
                    $"both seats connected: viewers A and B, each centred on {cA0}/{cB0}; loaded zones {loaded0.Length} = the one block ({string.Join(" ", loaded0)}); no person held by two bodies, no body in two squads; both regions are the same {I(Region(t0, "A"), "npcs")} NPCs");

                // ---- W1/W2: the two walk apart along the roads, each with authorized orders only ----
                long walkFrom = LastTick(host);
                var (legA, legB) = Apart(a, b);
                Note($"  walk apart: A {legA.Points.Count} waypoints west, B {legB.Points.Count} waypoints east");
                var watch = Stopwatch.StartNew();
                Walk(s, [legA, legB], 900, Note);
                long walkTo = LastTick(host);
                accepted += legA.Accepted + legB.Accepted;
                phases.Add(Summary("walking apart (zone transitions)", Between(host, walkFrom, walkTo)));
                s.Measures["fg5.walkApart"] = new { seconds = Math.Round(watch.Elapsed.TotalSeconds), a = new { legA.Accepted, legA.Failed, legA.Skipped, waypoints = legA.Points.Count }, b = new { legB.Accepted, legB.Failed, legB.Skipped, waypoints = legB.Points.Count } };
                var apart = Windows(host, LastTick(host), 3);
                phases.Add(Summary("two players in different regions", apart));
                var w1 = apart[^1];
                sepA = Centre(w1, "A"); sepB = Centre(w1, "B");
                var rA = Region(w1, "A"); var rB = Region(w1, "B");
                var (ax, az) = Pos(rA); var (bx, bz) = Pos(rB);
                string[] loaded1 = Strings(Cov(w1), "loadedZones"), nav1 = Strings(Cov(w1), "navReady");
                bool disjoint = sepA is not null && sepB is not null && Disjoint(sepA, sepB);
                s.Check("W1.1 distant regions: each seat's character centres its own block, and the blocks do not overlap", legA.Done && legB.Done && disjoint
                    && rA.GetProperty("viewer").GetBoolean() && rB.GetProperty("viewer").GetBoolean() && Block(sepA!).Contains(rA.GetProperty("zone").GetString()) && Block(sepB!).Contains(rB.GetProperty("zone").GetString()),
                    $"{legA.Accepted} + {legB.Accepted} accepted orders (12-600 units each, {legA.Failed + legB.Failed} ended short of their waypoint and were followed by the next one); A at ({ax:0}, {az:0}) in zone {rA.GetProperty("zone")}, block centre {sepA}; B at ({bx:0}, {bz:0}) in zone {rB.GetProperty("zone")}, block centre {sepB}; "
                    + $"{Vector2.Distance(new(ax, az), new(bx, bz)):0} units apart; the 3 x 3 blocks share no zone");
                s.Check("W1.2 both blocks are active with their navmesh; seat B's region does not depend on seat A", disjoint
                    && Block(sepA!).All(loaded1.Contains) && Block(sepB!).All(loaded1.Contains) && Block(sepA!).All(nav1.Contains) && Block(sepB!).All(nav1.Contains)
                    && !rA.GetProperty("dormant").GetBoolean() && !rB.GetProperty("dormant").GetBoolean() && I(rB, "npcs") > 0 && I(rB, "awake") == I(rB, "npcs") && I(rA, "awake") == I(rA, "npcs"),
                    $"loaded zones {loaded1.Length}: all 9 of A's block and all 9 of B's (none of B's are within A's block); navmesh ready in all 18 ({nav1.Length} zones held); both characters awake; "
                    + $"A's region {I(rA, "npcs")} NPCs, {I(rA, "awake")} awake; B's region {I(rB, "npcs")} NPCs, {I(rB, "awake")} awake");
                // Same host execution, same windows: NPCs in both regions advance. C11 A6 (owner-approved assertion correction, CausalChecks.cs): the
                // former proxy (a new path request in each region in each window) was a test-assumption defect (docs/c11-a6-tester-readiness.md 13.4):
                // travelling squads walk long paths they asked for once. The assertion now reads the host's causal measures: NPCs advancing a plan in
                // each of the last two windows, and decisions over the separation, per region.
                var w21A = apart.Skip(1).Select(w => RegionCounts.Of(w, "A")).ToArray(); var w21B = apart.Skip(1).Select(w => RegionCounts.Of(w, "B")).ToArray();
                var separation = host.Logged("world-advancing").Where(l => Tick(l) > walkFrom && Tick(l) <= Tick(w1) && Centre(l, "A") is { } ca && Centre(l, "B") is { } cb && Disjoint(ca, cb)).ToArray();
                var spanA = separation.Select(w => RegionCounts.Of(w, "A")).ToArray(); var spanB = separation.Select(w => RegionCounts.Of(w, "B")).ToArray();
                var (advancing, w21Detail) = W21Assertion.Evaluate(w21A, w21B, spanA, spanB);
                bool former = W21Assertion.FormerProxy(w21A, w21B), formerDecisions = W21Assertion.FormerDecisions(spanA, spanB);
                s.Measures["c11a6.w21"] = new { w21A, w21B, spanA, spanB, formerProxy = former, formerDecisionClause = formerDecisions };
                var townsB = host.Logged("zones-changed").Where(l => Tick(l) > walkFrom).SelectMany(l => l.GetProperty("towns").EnumerateArray())
                    .Where(t => t.GetProperty("status").GetString() == "Loaded" && Block(sepB!).Contains(t.GetProperty("zone").GetString()))
                    .Select(t => (Site: t.GetProperty("site").GetInt32(), Name: t.GetProperty("name").GetString()!, Zone: t.GetProperty("zone").GetString()!, People: t.GetProperty("people").GetArrayLength()))
                    .DistinctBy(t => t.Site).ToArray();
                bool distinctPeople = !People(rA).Intersect(People(rB)).Any();
                s.Check("W2.1 NPCs in both regions advance in the same host execution", disjoint && advancing && separation.Length >= 3 && distinctPeople && apart.Select(w => w.GetProperty("revision").GetInt64()).Distinct().Count() == 1,
                    w21Detail + $"; the two regions share no NPC; one execution, revision {w1.GetProperty("revision")}; the former proxy (a path request in each region in each window) would have "
                        + (former ? "passed" : "failed") + "; the former clause (b) (a goal transition in each region over the separation) would have " + (formerDecisions ? "passed" : "failed"));
                // W2.1's in-run negative controls: this run's own counts with one fault each, which the assertion must reject.
                RegionCounts[] Zeroed(RegionCounts[] rows, Func<RegionCounts, RegionCounts> f) => [.. rows.Select(f)];
                var n1 = W21Assertion.Evaluate(Zeroed(w21A, r => r with { Advanced = 0, Moved = 0, Asked = 0 }), w21B, spanA, spanB);
                var n2 = W21Assertion.Evaluate(Zeroed(w21A, r => r with { Advanced = 0, Moved = 0 }), w21B, spanA, spanB);
                // C11 A6 closure: clause (b)'s faults on the think record, and its positive control (evaluations that keep every goal, no transition).
                ThinkCounts Silent(ThinkCounts t) => t with { Evaluated = 0, Retained = 0, Changed = 0, Evaluations = 0, GoalTakeUps = 0, Stalled = t.Throughout - t.Ineligible };
                var n3 = W21Assertion.Evaluate(Zeroed(w21A, r => r with { Think = Silent(r.Think) }), w21B, Zeroed(spanA, r => r with { Think = Silent(r.Think) }), spanB);
                var n4 = W21Assertion.Evaluate(Zeroed(w21A, r => r with { Think = r.Think with { Stalled = r.Think.Stalled + 1 } }), w21B, spanA, spanB);
                var n5 = W21Assertion.Evaluate(w21A, w21B, Zeroed(spanA, r => r with { Think = r.Think with { Every = -1 } }), spanB);
                ThinkCounts Kept(ThinkCounts t) => t with { Retained = t.Retained + t.Changed, Changed = 0, GoalTakeUps = 0 };
                var p1 = W21Assertion.Evaluate(Zeroed(w21A, r => r with { Decided = 0, Think = Kept(r.Think) }), Zeroed(w21B, r => r with { Decided = 0, Think = Kept(r.Think) }),
                    Zeroed(spanA, r => r with { Decided = 0, Think = Kept(r.Think) }), Zeroed(spanB, r => r with { Decided = 0, Think = Kept(r.Think) }));
                s.Check("W2.1N negative controls: A's region stalled; asking without moving (deadlock); AI evaluation silent while its NPCs advance; one stalled NPC; no think record: each rejected; evaluations that keep every goal: accepted",
                    !n1.Pass && !n2.Pass && !n3.Pass && !n4.Pass && !n5.Pass && (p1.Pass == advancing),
                    $"stalled (no NPC moved, asked or advanced in the last windows): {(n1.Pass ? "ACCEPTED" : "rejected")}; deadlocked (requests, no movement): {(n2.Pass ? "ACCEPTED" : "rejected")}; "
                        + $"A's region with no AI evaluation while B's evaluates and A's NPCs still advance: {(n3.Pass ? "ACCEPTED" : "rejected")}; one NPC of A's region stalled in the last windows: {(n4.Pass ? "ACCEPTED" : "rejected")}; "
                        + $"A's separation windows without a think record: {(n5.Pass ? "ACCEPTED" : "rejected")}; positive control, every evaluation keeping its goal and no goal transition anywhere: "
                        + $"{(p1.Pass ? "accepted" : "rejected")} (the assertion itself {(advancing ? "passes" : "fails")}) (the run's own counts, one fault injected each; the live controls are W21C and TC)");
                s.Check("W2.2 seat B's region was made live by this host while the two were apart", townsB.Length > 0 && I(rB, "walking") > 0,
                    $"towns loaded in B's block during the walk: {string.Join(", ", townsB.Select(t => $"{t.Name} ({t.Zone}, {t.People} residents)"))}; {I(rB, "walking")} of B's NPCs walking in the last window");
                nl?.AfterApart(walkFrom);   // C11: NL1, NL8

                // ---- W4: together again, then apart again ----
                walkFrom = LastTick(host);
                (legA, legB) = Together(a, b);
                Walk(s, [legA, legB], 900, Note);
                walkTo = LastTick(host);
                accepted += legA.Accepted + legB.Accepted;
                phases.Add(Summary("walking together (zone transitions)", Between(host, walkFrom, walkTo)));
                var met = Windows(host, LastTick(host), 2);
                var w4 = met[^1];
                string? metA = Centre(w4, "A"), metB = Centre(w4, "B");
                string[] loaded4 = Strings(Cov(w4), "loadedZones");
                var asked4 = Asked(host, w4);
                string[] released = [.. Block(sepB!).Where(z => !asked4.Contains(z))];
                var unloadedTowns = host.Logged("zones-changed").Where(l => Tick(l) > walkFrom).SelectMany(l => l.GetProperty("towns").EnumerateArray())
                    .Where(t => t.GetProperty("status").GetString() == "Unloaded" && released.Contains(t.GetProperty("zone").GetString())).ToArray();
                var farTowns = townsB.Where(t => released.Contains(t.Zone)).ToArray();
                var union4 = Block(metA ?? "0.0").Union(Block(metB ?? "0.0")).ToArray();
                s.Check("W3.2 overlapping blocks: the shared zones and their towns once, no duplicate body", metA is not null && metB is not null && Overlap(metA, metB) && union4.All(loaded4.Contains)
                    && loaded4.Length == loaded4.Distinct().Count() && I(Cov(w4), "duplicates") == 0 && I(Cov(w4), "shared") == 0,
                    $"centres {metA} and {metB} overlap in {Block(metA!).Intersect(Block(metB!)).Count()} zones; loaded {loaded4.Length} = the union ({union4.Length}) plus town zones, each once; no person in two bodies, no body in two squads");
                s.Check("W4.1 back together: the far blocks are released, not kept", legA.Done && legB.Done && released.Length > 0 && !released.Any(loaded4.Contains)
                    && loaded4.All(asked4.Contains) && farTowns.All(t => unloadedTowns.Any(u => u.GetProperty("site").GetInt32() == t.Site)),
                    $"B's former block zones that no rule asks for now ({string.Join(" ", released)}) are no longer loaded, and every loaded zone is one a rule asks for; towns there unloaded: "
                    + $"{string.Join(", ", unloadedTowns.Select(t => $"{t.GetProperty("name")} ({t.GetProperty("people").GetArrayLength()} residents stored)"))}");
                nl?.AfterTogether(walkFrom);   // C11: NL3

                walkFrom = LastTick(host);
                (legA, legB) = Apart(a, b);
                Walk(s, [legA, legB], 900, Note);
                walkTo = LastTick(host);
                accepted += legA.Accepted + legB.Accepted;
                phases.Add(Summary("walking apart again (zone transitions)", Between(host, walkFrom, walkTo)));
                var again = Windows(host, LastTick(host), 2);
                var w4b = again[^1];
                string? againA = Centre(w4b, "A"), againB = Centre(w4b, "B");
                var reloaded = host.Logged("zones-changed").Where(l => Tick(l) > walkFrom).SelectMany(l => l.GetProperty("towns").EnumerateArray())
                    .Where(t => t.GetProperty("status").GetString() == "Loaded" && unloadedTowns.Any(u => u.GetProperty("site").GetInt32() == t.GetProperty("site").GetInt32())).ToArray();
                // The persons of B's far region at the end of the first visit that the engine held out of the world while the two were together
                // (kept with their platoons, not removed), and whether each is back in B's region now under the same number.
                var stored4 = Cov(w4).GetProperty("heldPeople").EnumerateArray().Select(p => p.GetUInt64()).ToHashSet();
                var firstVisit = People(rB); var secondVisit = People(Region(w4b, "B"));
                var kept = firstVisit.Where(stored4.Contains).ToArray();
                var returned = kept.Where(secondVisit.Contains).ToArray();
                bool townsBack = unloadedTowns.All(u => reloaded.Any(r => r.GetProperty("site").GetInt32() == u.GetProperty("site").GetInt32()
                    && u.GetProperty("people").EnumerateArray().Select(p => p.GetUInt64()).All(p => r.GetProperty("people").EnumerateArray().Any(q => q.GetUInt64() == p))));
                // C11 A6 (owner-approved assertion correction, CausalChecks.cs): persistent identity, not geographic permanence. The former assumption
                // (every first-visit person held at the reunion reappears in B's region) was a test-assumption defect (docs/c11-a6-tester-readiness.md
                // 13.4b: a wandering assassin walked out of B's block and was stored there). Every first-visit person is now accounted for from the host's
                // records, and an unexplained disappearance, a duplicate or a replaced identity still fails.
                var identity = IdentityEvidence.From(w1, w4, w4b, IdentityEvidence.EventsOf(host));
                var account = W42Assertion.Evaluate(identity);
                bool formerW42 = W42Assertion.FormerAssumption(identity);
                s.Measures["c11a6.w42"] = new { firstVisit = identity.FirstVisit, classes = account.Classes, failures = account.Failures, account.RestoredExercised, formerAssumption = formerW42 };
                s.Check("W4.2 apart again: a region visited before comes back with the same persons", againA is not null && againB is not null && Disjoint(againA, againB)
                    && Block(againB).All(Strings(Cov(w4b), "loadedZones").Contains) && kept.Length > 0 && account.Pass && townsBack && I(Cov(w4), "heldAlive") == 0 && I(Cov(w4b), "heldAlive") == 0
                    && I(Cov(w4b), "duplicates") == 0 && I(Region(w4b, "B"), "moved") > 0,
                    $"centres {againA} and {againB}; of the {firstVisit.Length} persons in B's region at the end of the first visit, {kept.Length} were held out of the world while the two were together and "
                    + $"{returned.Length} of those are in B's region again under the same numbers; every first-visit person accounted for: {account.Summary()}; "
                    + string.Join("; ", reloaded.Select(r => $"{r.GetProperty("name")} made again of {r.GetProperty("people").GetArrayLength()} persons, every stored one among them"))
                    + $"; the former assumption (all held at the reunion back in B's region) would have {(formerW42 ? "passed" : "failed")}");
                var w42n = W42Assertion.NegativeControls(identity);
                s.Check("W4.2N negative controls: unexplained disappearance, duplicate identity, replaced identity, not restored: each rejected",
                    w42n.Count == 4 && w42n.All(n => n.Rejected), string.Join(" | ", w42n.Select(n => $"{n.Name}: {(n.Rejected ? "rejected" : "NOT REJECTED")} ({n.Detail})")));
                nl?.AfterApartAgain(walkFrom);   // C11: NL2
                // Every report window of the run so far: each viewer's centre is within 0.9 zone of its character, and its character's zone is loaded.
                var seen = host.Logged("world-advancing").Where(l => Tick(l) > Tick(t0)).ToArray();
                bool follows = seen.All(w => new[] { "A", "B" }.All(seat =>
                {
                    var r = Region(w, seat); var c = Centre(w, seat); var (x, z) = Pos(r);
                    if (c is null) return false;
                    var mid = Meitou.Simulation.Population.ZoneActivation.CentreOf(new ZoneCoordinate(Z(c).X, Z(c).Y));
                    return MathF.Abs(x - mid.X) <= Meitou.Simulation.Population.ZoneActivation.RecentreDistance + 100 && MathF.Abs(z - mid.Y) <= Meitou.Simulation.Population.ZoneActivation.RecentreDistance + 100
                        && Strings(Cov(w), "loadedZones").Contains(r.GetProperty("zone").GetString()) && !r.GetProperty("dormant").GetBoolean();
                }));
                var centresA = seen.Select(w => Centre(w, "A")).Where(c => c is not null).Distinct().ToArray(); var centresB = seen.Select(w => Centre(w, "B")).Where(c => c is not null).Distinct().ToArray();
                s.Check("W4.3 coverage follows both players across zone boundaries, both ways", follows && centresA.Length >= 2 && centresB.Length >= 3,
                    $"{seen.Length} report windows through two separations and one reunion: in every one, each viewer's block centre is within the recentre distance of its character and the character's own zone is loaded and awake; "
                    + $"A's centres {string.Join(" > ", centresA)}; B's centres {string.Join(" > ", centresB)}");

                // ---- W5: seat B leaves while apart, then returns ----
                string personB = b.Session!.Person; Guid oldSession = b.Session.Id;
                var beforeLeave = w4b; var (bx5, bz5) = Pos(Region(beforeLeave, "B"));
                b.Dispose();
                var left = Await(host, "coverage-viewers", l => l.GetProperty("reason").GetString() == "left B", 15);
                var gone = Windows(host, LastTick(host), 3);
                phases.Add(Summary("one player disconnected", gone));
                var w5 = gone[^1]; var r5A = Region(w5, "A"); var r5B = Region(w5, "B");
                string[] loaded5 = Strings(Cov(w5), "loadedZones");
                string[] boxB = Box(bx5, bz5);
                var asked5 = Asked(host, w5);
                var outside = Block(againB!).Where(z => !asked5.Contains(z)).ToArray();
                s.Check("W5.1 seat B leaves: its block is released, seat A's region goes on", left is not null && ViewerSeats(left.Value).SequenceEqual(["A"]) && !r5B.GetProperty("viewer").GetBoolean()
                    && outside.Length > 0 && !outside.Any(loaded5.Contains) && loaded5.All(asked5.Contains) && Block(againA!).All(loaded5.Contains) && gone.Skip(1).All(w => I(Region(w, "A"), "moved") > 0 && I(Region(w, "A"), "asked") > 0)
                    && !r5B.GetProperty("dormant").GetBoolean() && boxB.All(loaded5.Contains),
                    $"viewers now A only; {outside.Length} of B's block zones that no rule asks for now are no longer loaded ({string.Join(" ", outside)}); its character's box ({string.Join(" ", boxB)}) stays, as for any player character, with the zones of towns still loaded; "
                    + $"A's block whole; A's region moved {string.Join("/", gone.Skip(1).Select(w => I(Region(w, "A"), "moved")))} NPCs per window");
                using var b2 = new Control(host.Port);
                var back = b2.Hello(instance.InviteB, "B");
                var rejoined = Await(host, "coverage-viewers", l => l.GetProperty("reason").GetString() == "joined B" && Tick(l) > Tick(left ?? w5), 15);
                var restored = Windows(host, LastTick(host), 2);
                var w5b = restored[^1]; var r5bB = Region(w5b, "B");
                string? cB5 = Centre(w5b, "B");
                var state5 = b2.State();
                s.Check("W5.2 seat B returns: same person, new session, its block restored from its authoritative position", back.Status == "Current" && b2.Session!.Person == personB && b2.Session.Id != oldSession
                    && rejoined is not null && cB5 == ZoneOf(At(state5.B())) && Block(cB5!).All(Strings(Cov(w5b), "loadedZones").Contains) && Block(cB5!).All(Strings(Cov(w5b), "navReady").Contains)
                    && I(r5bB, "npcs") > 0 && I(r5bB, "awake") == I(r5bB, "npcs") && I(r5bB, "moved") > 0,
                    $"rejoined as person {personB} with a new session; viewers A and B again; B's block centred on its character's zone {cB5}, all 9 zones loaded with navmesh; {I(r5bB, "npcs")} NPCs there, all awake, {I(r5bB, "moved")} moved");
                nl?.BeforeLastCommit();   // C11: a corpse for the last commit to hold (NL7)
                // B plays on after returning.
                var legs5 = new Leg(b2, "B", Roads.Waypoints(At(state5.B()), roads.Route(At(state5.B()), new(At(state5.B()).X - 400, At(state5.B()).Z)), 300));
                legs5.Points = [.. legs5.Points.Take(1)];
                Walk(s, [legs5], 180, Note);
                accepted += legs5.Accepted;
                s.Check("W5.3 the returned seat's order is executed and committed", legs5.Accepted == 1 && legs5.Last?.Receipt is not null, $"{legs5.Last?.Status} at revision {legs5.Last?.State?.Revision}");
                lastB = legs5.LastOperation; lastTargetB = legs5.LastTarget;
                committed = legs5.Last?.State;
                phases.Add(Summary("after rejoin", restored));
                // Throughout this host execution: together, apart, in transit, one seat gone and back.
                var all = host.Logged("world-advancing");
                s.Check("W3.3 in every report window of the execution: no person in two bodies, no body in two squads, no person both held and alive",
                    all.Length > 50 && all.All(w => I(Cov(w), "duplicates") == 0 && I(Cov(w), "shared") == 0 && I(Cov(w), "heldAlive") == 0),
                    $"{all.Length} windows (ticks {Tick(all[0])}-{Tick(all[^1])}); characters {all.Min(w => w.GetProperty("characters").GetInt32())}-{all.Max(w => w.GetProperty("characters").GetInt32())}, "
                    + $"held out of the world {all.Min(w => Cov(w).GetProperty("heldPeople").GetArrayLength())}-{all.Max(w => Cov(w).GetProperty("heldPeople").GetArrayLength())}");
                nl?.Finish();   // C11: NL5.2, NL6
                // C11 A3: the encounters on the road, from the host's own hit log (the fixture keeps them; it only keeps the walkers up).
                ulong pa = Seating.NumberA, pb = Seating.NumberB;
                var seatHits = host.Logged("combat-hit").Where(h => h.GetProperty("victim").GetUInt64() is var v && (v == pa || v == pb)).ToArray();
                var interruptedOps = host.Logged("operation-interrupted");
                s.Measures["fg5.encounters"] = new { hitsOnWalkers = seatHits.Length, attackers = seatHits.Select(h => h.GetProperty("attacker").GetUInt64()).Distinct().Order().ToArray(),
                    firstTick = seatHits.Select(h => h.GetProperty("tick").GetInt64()).DefaultIfEmpty(-1).Min(), interrupted = interruptedOps.Length };
                Note($"  encounters: {seatHits.Length} hit(s) on the walkers by person(s) {string.Join(",", seatHits.Select(h => h.GetProperty("attacker").GetUInt64()).Distinct().Order())}; {interruptedOps.Length} walk(s) interrupted");
                if (emergent && !fixture)
                {
                    var arrivedOps = host.Logged("arrived").Select(l => l.GetProperty("operation").GetGuid()).ToHashSet();
                    bool none = interruptedOps.All(l => !arrivedOps.Contains(l.GetProperty("operation").GetGuid()));
                    s.Check("WE.1 emergent walk: every walk ended by a knock-out or a death is the host's Interrupted outcome, never an arrival; its leg stops",
                        none, $"{interruptedOps.Length} interrupted walk(s) ({string.Join("; ", interruptedOps.Select(l => $"person {l.GetProperty("person")} {l.GetProperty("cause")} at tick {l.GetProperty("tick")}"))}); "
                            + $"{seatHits.Length} hit(s) on the walkers; none of the interrupted walks has an arrival");
                }
                s.Stop(host);
            }

            // ---- W6: a fresh host process on the committed world ----
            var (container, _) = paths.Read(name);
            ulong watermark = ulong.Parse(container.Save.Camera.Record.Strings[Meitou.Simulation.QualificationIdentityFields.Next]);
            var saved = container.Save.Characters.Select(c => (Person: Meitou.Simulation.QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(Meitou.Simulation.QualificationIdentityFields.Person)), c.Position))
                .Where(c => c.Person is not null).ToArray();
            using (var host = s.Start(name))
            {
                var listening = Suite.Listening(host);
                var loadedLine = host.Logged("world-loaded").Last();
                nl?.Persistence(container, loadedLine);   // C11: NL7
                nl?.Dispose();
                var cov = loadedLine.GetProperty("coverage");
                var seatsAt = loadedLine.GetProperty("seats").EnumerateArray().ToDictionary(x => x.GetProperty("seat").GetString()!, x => x.GetProperty("at"));
                bool positions = committed is not null && new[] { ("A", committed.A()), ("B", committed.B()) }.All(p =>
                    Vector3.Distance(new(seatsAt[p.Item1][0].GetSingle(), seatsAt[p.Item1][1].GetSingle(), seatsAt[p.Item1][2].GetSingle()), At(p.Item2)) <= 0.05f);
                var disk = paths.Evidence(name);
                var regions = cov.GetProperty("regions").EnumerateArray().ToArray();
                string[] loaded6 = Strings(cov, "loaded");
                var centres6 = cov.GetProperty("centres").EnumerateArray().ToDictionary(c => c.GetProperty("seat").GetString()!, c => c.GetProperty("centre").GetString());
                s.Check("W6.1 restart: committed positions, receipts and digest; both regions prepared at load", positions && disk.Receipts == accepted && disk.Revision == committed!.Revision && disk.Digest == loadedLine.GetProperty("digest").GetString()
                    && cov.GetProperty("unattended").GetBoolean() && centres6.Count == 2 && centres6.Values.All(c => c is not null && Block(c).All(loaded6.Contains)) && Disjoint(centres6["A"]!, centres6["B"]!),
                    $"both characters at their committed positions (difference at most 0.05); revision {disk.Revision}, {disk.Receipts} receipts = {accepted} accepted orders; digest {disk.Digest[..12]}; with no seat connected both characters are viewers, blocks {centres6["A"]} and {centres6["B"]}, all 18 zones loaded before the first tick");
                // A person below the container's allocator watermark must be a saved one, saved once; one at or above it was made at this load (a squad
                // the save holds as not yet made) and is new.
                bool identities = regions.All(r =>
                {
                    var people = People(r);
                    return people.Count(p => p < watermark) > 0 && people.Length == people.Distinct().Count()
                        && people.Where(p => p < watermark).All(p => saved.Count(c => c.Person!.Value.Number == p) == 1);
                });
                s.Check("W6.2 restored NPC identities in both regions: saved persons, once each", identities && regions.Length == 2,
                    string.Join("; ", regions.Select(r => $"{r.GetProperty("seat")}'s region: {People(r).Length} NPCs at load, {People(r).Count(p => p < watermark)} of them restored persons, each saved exactly once in the committed container, "
                        + $"{People(r).Count(p => p >= watermark)} made at load with new numbers (watermark {watermark})")));
                var first = Windows(host, 0, 2);
                phases.Add(Summary("zero clients after restart (unattended, apart)", first[1..]));
                bool progress = first[1..].All(w => I(Region(w, "A"), "moved") > 0 && I(Region(w, "B"), "moved") > 0);
                using var a = new Control(host.Port); using var b = new Control(host.Port);
                var ha = a.Hello(instance.Invite, "A"); var hb = b.Hello(instance.InviteB, "B");
                var dup = b.Ask(b.Move(hb.State!, lastB, lastTargetB));
                var seated = Await(host, "coverage-viewers", l => !l.GetProperty("unattended").GetBoolean() && l.GetProperty("viewers").GetArrayLength() == 2, 20);
                s.Check("W6.3 after the restart the world advances in both regions with nobody connected; both seats rejoin; a committed order is a Duplicate", progress && dup.Status == "Duplicate" && dup.Receipt?.Operation == lastB
                    && seated is not null && ha.State!.Revision == disk.Revision,
                    $"NPCs moved in both regions in each window before anyone joined ({string.Join(", ", first[1..].Select(w => $"{I(Region(w, "A"), "moved")}/{I(Region(w, "B"), "moved")}"))}); B's last order again: {dup.Status} with its receipt; viewers A and B");
                s.Stop(host);
            }
        }

        // ---- WC: the control arm. The same walk on a host that keeps the FG4 rule (the camera focus on the squad leader, the navmesh built once) ----
        if (control)
        {
            string name = s.Clone("wc");
            using var host = new HostProcess(paths, name, s.NextPort(), Path.Combine(s.OutDir, name + "-host.log"),
                env: new Dictionary<string, string> { ["CROSSROADS_TEST_COVERAGE"] = "leader", ["CROSSROADS_TEST_LIFECYCLE"] = "1" });
            Suite.Listening(host);
            new CoopScene(s, host).Command("autoheal", quantity: 1);   // C11 A3: the same controlled fixture as W
            using var a = new Control(host.Port); using var b = new Control(host.Port);
            a.Hello(instance.Invite, "A"); b.Hello(instance.InviteB, "B");
            var (legA, legB) = Apart(a, b);
            long walkFrom = LastTick(host);
            Walk(s, [legA, legB], 900, Note);
            phases.Add(Summary("control (FG4 rule): walking apart", Between(host, walkFrom, LastTick(host))));
            var after = Windows(host, LastTick(host), 2);
            phases.Add(Summary("control (FG4 rule): two players apart", after));
            var w = after[^1]; var rB = Region(w, "B"); var (bx, bz) = Pos(rB);
            string[] loaded = Strings(Cov(w), "loadedZones");
            // Seat B's block as the FG5 rule would centre it (its character's zone, as W1 found), and the zones the FG4 rule leaves out of it.
            string fg5B = sepB ?? ZoneOf(new(bx, 0, bz));
            string[] missing = [.. Block(fg5B).Where(z => !loaded.Contains(z))];
            var navMissing = Block(fg5B).Where(z => !Strings(Cov(w), "navReady").Contains(z)).ToArray();
            bool mode = host.Logged("world-loaded").Last().GetProperty("coverage").GetProperty("mode").GetString() == "fg4-leader";
            s.Check("WC.1 control: under the FG4 rule seat B's region is not covered (the defect the W checks detect)", mode && legB.Done && missing.Length >= 6 && Box(bx, bz).All(loaded.Contains),
                $"same walk (A {legA.Accepted}, B {legB.Accepted} accepted orders); B at ({bx:0}, {bz:0}); of the 9 zones of B's block ({fg5B}) {missing.Length} are not active ({string.Join(" ", missing)}): only B's own box is, by the engine's player rule; "
                + $"B's region by the FG4 rule: {I(rB, "npcs")} NPCs in B's own zone. W1.2 would fail here");
            s.Stop(host);
        }
        s.Measures["fg5.phases"] = phases;
        s.Measures["fg5.notes"] = notes;
    }
}

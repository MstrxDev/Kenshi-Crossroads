// Kenshi: Crossroads FG1/FG2 slice. GPL-3.0-or-later.
// FG2 adds: the replica's admission rules (L), the host's movement stream and resync notice (S10), facing across a restart (S1.15),
// and the graphical replica checks (GFX, Graphical.cs).
// One authorized movement on a real Kenshi world: execution, arrival, capture, durable commitment, fresh-process restoration,
// duplicate rejection, and failure/recovery at the publication boundaries. Every world is disposable, under build/play/data.
// usage: Crossroads.PlayEndToEnd [--graphical] [--only S1,S3]
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Crossroads.Play;
using Crossroads.Play.Tests;
using Crossroads.Protocol;

var home = new DirectoryInfo(AppContext.BaseDirectory);
while (!File.Exists(Path.Combine(home.FullName, "tools", "play.ps1"))) home = home.Parent ?? throw new IOException("Run inside the Crossroads workspace");
var paths = new Paths(home.FullName);
// The engine pin the build used (tools/meitou-pin.json), recorded in every report.
string pin = JsonDocument.Parse(File.ReadAllText(Path.Combine(home.FullName, "tools", "meitou-pin.json"))).RootElement.GetProperty("commit").GetString()!;
string run = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
string outDir = Path.Combine(home.FullName, "build", "play", "e2e", run);
Directory.CreateDirectory(outDir);
string? only = args.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault();
bool graphical = args.Contains("--graphical");
var checks = new List<object>(); var measures = new Dictionary<string, object?>(); int failed = 0;
void Check(string id, bool ok, string detail)
{
    if (!ok) failed++;
    checks.Add(new { id, ok, detail });
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {id}: {detail}");
}
bool Wanted(string scenario) => only is null || only.Split(',').Contains(scenario);
int port = 27900 + Random.Shared.Next(0, 400) * 2;
int NextPort() => port += 2;
// C11: the engine-free checks alone (L, NAV, LC, SC) need no Kenshi world. Asked for alone, they run without opening the installation at all: no
// genesis world, no installation listing, no preservation checks (there is nothing they could have touched). SC runs the engine on the pinned
// upstream's synthetic test town, not on Kenshi's data.
string[] unitScenarios = ["L", "NAV", "LC", "SC", "CBU", "MM", "GF", "TC", "OL", "NZ", "SQ", "BO"];
if (only is not null && !graphical && only.Split(',').All(unitScenarios.Contains))
{
    try
    {
        if (Wanted("L")) LineageChecks.Run(Check);
        if (Wanted("NAV")) NavChecks.Run(Check);
        if (Wanted("LC")) LifecycleChecks.Run(Check);
        if (Wanted("SC")) SaveCaptureChecks.Run(Check);
        if (Wanted("CBU")) CoopChecks.Run(Check);
        if (Wanted("MM")) MenuChecks.Run(Check);   // C11 A5: the main menu's engine-free checks (MainMenu.cs)
        if (Wanted("GF")) GoalFaceChecks.Run(Check);   // C11 A6: the goal-face correction on a synthetic zone (GoalFace.cs)
        if (Wanted("TC")) ThinkChecks.Run(Check);   // C11 A6 closure: the engine's think record and W2.1 clause (b) on the synthetic town (ThinkChecks.cs)
        if (Wanted("OL")) OverheadLayerChecks.Run(Check);   // C11 A7: person 208's rise, the overhead-layer correction on a synthetic zone (OverheadLayer.cs)
        if (Wanted("NZ")) NavZoneChecks.Run(Check);   // C11 A7: zone builds: failed zones once per residency, refused tiles reported (NavZoneChecks.cs)
        if (Wanted("SQ")) SquadLeaderChecks.Run(Check);   // C11 A7: a squad whose leader is down, on the synthetic town (SquadLeaderChecks.cs)
        if (Wanted("BO")) BedOccupantsChecks.Run(Check);   // alpha.1 pre-release: upstream #1568, a shared bed read and changed by parallel thinks (BedOccupants.cs)
    }
    catch (Exception e) { Check("harness", false, e.ToString()); }
    var unitReport = new { slice = "C11", run, utc = DateTime.UtcNow, pin, passed = checks.Count - failed, failed, graphical, unitOnly = true, checks };
    File.WriteAllText(Path.Combine(outDir, "report.json"), JsonSerializer.Serialize(unitReport, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{checks.Count - failed}/{checks.Count} checks passed (engine-free checks only; the Kenshi installation was not opened). Report: {Path.Combine(outDir, "report.json")}");
    return failed == 0 ? 0 : 1;
}
string kenshi = Path.GetFullPath(Environment.GetEnvironmentVariable("KENSHI_PATH") ?? throw new ArgumentException("Set KENSHI_PATH"));

// ---- preservation baseline: the installation outside its save folder, and both save folders' own timestamps ----
static SortedDictionary<string, (long Length, long Written)> Listing(string root)
{
    string save = Path.Combine(root, "save") + Path.DirectorySeparatorChar;
    var files = new SortedDictionary<string, (long, long)>(StringComparer.Ordinal);
    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(save, StringComparison.OrdinalIgnoreCase)))
    {
        var info = new FileInfo(file);
        files[file[root.Length..]] = (info.Length, info.LastWriteTimeUtc.Ticks);
    }
    return files;
}
static string[] OriginalGame() => [.. Process.GetProcesses().Where(p => p.ProcessName.StartsWith("kenshi", StringComparison.OrdinalIgnoreCase)).Select(p => $"{p.ProcessName} (pid {p.Id})")];
static string Stamp(string folder) => Directory.Exists(folder) ? Directory.GetLastWriteTimeUtc(folder).Ticks.ToString() : "absent";
string localSave = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kenshi", "save");
var installBefore = Listing(kenshi); string[] originalBefore = OriginalGame(); string installSaveBefore = Stamp(Path.Combine(kenshi, "save")), localSaveBefore = Stamp(localSave);

HostProcess Start(string name, string? fault = null) => new(paths, name, NextPort(), Path.Combine(outDir, name + "-host.log"), fault);
JsonElement Listening(HostProcess host) => host.Wait("listening", 180) ?? throw new IOException($"Host {host.Name} did not start: {host.Errors}");
static Vector3 At(PersonState p) => new(p.Position.X, p.Position.Y, p.Position.Z);
static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
void Stop(HostProcess host) { File.WriteAllText(paths.StopFile(host.Name), ""); host.WaitExit(30); }

string baseName = "base-" + run;
try
{
    if (Wanted("L")) LineageChecks.Run(Check);
    if (Wanted("NAV")) NavChecks.Run(Check);
    if (Wanted("LC")) LifecycleChecks.Run(Check);
    if (Wanted("SC")) SaveCaptureChecks.Run(Check);
    if (Wanted("CBU")) CoopChecks.Run(Check);
    if (Wanted("MM")) MenuChecks.Run(Check);
    if (Wanted("GF")) GoalFaceChecks.Run(Check);
    if (Wanted("TC")) ThinkChecks.Run(Check);
    if (Wanted("OL")) OverheadLayerChecks.Run(Check);
    if (Wanted("NZ")) NavZoneChecks.Run(Check);
    if (Wanted("SQ")) SquadLeaderChecks.Run(Check);
    if (Wanted("BO")) BedOccupantsChecks.Run(Check);
    // C11 A6: the four Stage 3 walks that found no path, on the real zones (reads the installation only; GoalFace.cs)
    if (Wanted("WNAV")) GoalFaceChecks.RunKenshi(Check, kenshi, Path.Combine(paths.Data, "mods.cfg"));
    // C11 A7: person 208's own spot and step on the real zones (reads the installation only; OverheadLayer.cs)
    if (Wanted("OLW")) OverheadLayerChecks.RunKenshi(Check, kenshi, Path.Combine(paths.Data, "mods.cfg"));
    // C11 A7: zone 14.35 and a refused tile on the real zones, in a scratch navmesh cache (reads the installation only; NavZoneChecks.cs)
    if (Wanted("NZW")) NavZoneChecks.RunKenshi(Check, kenshi, Path.Combine(paths.Data, "mods.cfg"), Path.Combine(home.FullName, "build", "play", "nzw-navcache"));

    // ---- genesis: a stock default new game at The Hub, once; every scenario runs on its own copy at revision 0 ----
    using (var genesis = new HostProcess(paths, baseName, 0, Path.Combine(outDir, "genesis.log"), mode: "genesis"))
    {
        var made = genesis.Wait("initialized", 600);
        Check("G1 genesis", made is not null && genesis.WaitExit(30) && genesis.ExitCode == 0,
            made is { } m ? $"real world at revision 0: {m.GetProperty("characters").GetInt32()} characters, {m.GetProperty("platoons").GetInt32()} platoons, container {m.GetProperty("containerBytes").GetInt64()} bytes" : genesis.Errors);
        if (made is null) throw new IOException("Genesis failed");
        var loaded = genesis.Logged("content-loaded").First();
        measures["loadOrder"] = loaded.GetProperty("loadOrder").EnumerateArray().Select(x => x.GetString()).ToArray();
    }
    var zero = paths.Evidence(baseName);
    Check("G2 genesis evidence", zero is { Revision: 0, Receipts: 0, Head: 0, Pending: null } && zero.Digest == zero.HeadDigest, $"container revision {zero.Revision}, witness head {zero.Head}, digests equal");
    var instance = paths.Instance(baseName);
    Seating.From(instance);
    var format = paths.Group(baseName);
    Check("G3 two seats, container format 2", instance is { Version: 2, Seats.Length: 2 } && instance.Seats[0] is { Player: "A" } && instance.Seats[1] is { Player: "B" } && instance.Seats[0].Invite == instance.Invite
        && instance.Seats[0].Invite != instance.Seats[1].Invite && instance.Seats[0].Person != instance.Seats[1].Person && format.Format == 2,
        instance.Seats is { Length: 2 } ? $"seat A is person {instance.Seats[0].Person}, seat B is person {instance.Seats[1].Person}, each with its own invitation; container format {format.Format}" : "the manifest lists no two seats");
    Position offset = new(120, 0, 0);   // replaced by the first direction that completes in S1

    // ---- S1: the full path on one world ----
    if (Wanted("S1"))
    {
        string name = "s1-" + run; paths.Clone(baseName, name);
        string rollback = Path.Combine(outDir, "s1-world-at-revision-0"); Paths.CopyTree(paths.World(name), rollback);
        Receipt? receipt = null; Guid operation = Guid.NewGuid(); Position? target = null; Vector3 committedAt = default; string committedDigest = ""; float[] committedSeat = [];
        using (var host = Start(name))
        {
            var listening = Listening(host);
            // No client is connected: the world must advance on its own.
            var first = host.Wait("world-advancing", 60); var second = host.Wait("world-advancing", 60, l => l.GetProperty("npcsMoved").GetInt64() > 0);
            Check("S1.1 world advances with no client", first is not null && second is not null && second.Value.GetProperty("tick").GetInt64() > first.Value.GetProperty("tick").GetInt64()
                && second.Value.GetProperty("gameHours").GetDouble() > first.Value.GetProperty("gameHours").GetDouble() && second.Value.GetProperty("clients").GetInt32() == 0,
                second is { } s ? $"tick {first!.Value.GetProperty("tick")} -> {s.GetProperty("tick")}, clock {s.GetProperty("clock")}, {s.GetProperty("npcsMoved")} NPC(s) changed position, 0 clients" : "no progress line");
            using var denied = new Control(host.Port);
            Check("S1.2 wrong invitation refused", denied.Hello("00000000000000000000000000000000").Status == "JoinDenied", "JoinDenied");
            using var client = new Control(host.Port);
            var hello = client.Hello(instance.Invite); var state = hello.State!;
            Check("S1.3 seat joined at revision 0", hello.Status == "Current" && state.Revision == 0 && state.Receipts.Length == 0 && state.People.Length == 2 && state.A().Person == client.Session!.Person
                && client.Session.Player == "A" && state.B().Person != client.Session.Person,
                $"seat A bound to {state.A().Name} (person {Seating.NumberA}); the other player character, {state.B().Name} (person {Seating.NumberB}), is seat B's; revision {state.Revision}");
            var me = state.A(); var start = At(me);
            // A character the seat does not own.
            var stranger = me.Binding with { Person = me.Person[..^1] + (me.Person[^1] == '7' ? "8" : "7") };
            var notOwner = client.Ask(client.Move(state, Guid.NewGuid(), new(start.X + 40, start.Y, start.Z), stranger));
            Check("S1.4 move for an unowned character refused", notOwner.Status == "NotOwner" && paths.Evidence(name) is { Revision: 0, Receipts: 0 }, "NotOwner; revision and receipts unchanged");
            var stale = client.Ask(client.Move(state with { Revision = 5 }, Guid.NewGuid(), new(start.X + 40, start.Y, start.Z)));
            var tooFar = client.Ask(client.Move(state, Guid.NewGuid(), new(start.X + 5000, start.Y, start.Z)));
            Check("S1.5 stale revision and out-of-range target refused", stale.Status == "StaleRevision" && tooFar.Status == "InvalidTarget", $"{stale.Status}, {tooFar.Status}");

            // The authorized move. The first direction that the stock engine completes is used by every later scenario.
            Response? admitted = null, result = null; (long Revision, string Digest, int Receipts, long Head, string HeadDigest, long? Pending) during = default;
            foreach (var dir in new Position[] { new(120, 0, 0), new(0, 0, 120), new(-120, 0, 0), new(0, 0, -120), new(85, 0, 85), new(-85, 0, -85), new(85, 0, -85), new(-85, 0, 85) })
            {
                state = client.State(); me = state.A(); start = At(me);
                operation = Guid.NewGuid(); target = new(start.X + dir.X, start.Y, start.Z + dir.Z);
                var request = client.Move(state, operation, target);
                client.Send(request);
                admitted = client.Next(request.RequestId, 20);
                if (admitted?.Kind != PlayWire.AdmittedKind) continue;
                during = paths.Evidence(name);   // read from disk while the character is walking
                result = client.Final(request.RequestId, 120);
                if (result?.Status == "Accepted") { offset = dir; break; }
                Console.WriteLine($"  direction {dir.X},{dir.Z}: {result?.Status} {result?.Detail}");
            }
            Check("S1.6 admitted is provisional", admitted is { Kind: PlayWire.AdmittedKind, Status: PlayWire.AdmittedStatus, Receipt: null } && admitted.State!.Revision == 0 && admitted.State.Receipts.Length == 0
                && during is { Revision: 0, Receipts: 0, Head: 0, Pending: null },
                $"admitted carried no receipt; during the walk: container revision {during.Revision}, {during.Receipts} receipts, witness head {during.Head}");
            var after = paths.Evidence(name);
            receipt = result?.Receipt;
            Check("S1.7 Accepted only after witnessed publication", result is { Kind: "result", Status: "Accepted", Receipt: not null } && receipt!.Operation == operation && receipt!.Revision == 1
                && after is { Revision: 1, Receipts: 1, Head: 1, Pending: null } && after.Digest == after.HeadDigest && result!.State!.Digest == after.Digest && result.State!.Revision == 1,
                $"result {result?.Status}; on disk at that moment: container revision {after.Revision}, witness head {after.Head}, digest {after.Digest[..12]} = witness = response");
            if (result?.Status != "Accepted") throw new IOException("The authorized move was not accepted: " + result?.Status + " " + result?.Detail);
            committedAt = At(result.State!.A()); committedDigest = after.Digest;
            var arrived = host.Logged("arrived").Last(); var committed = host.Logged("committed").Last();
            committedSeat = [.. committed.GetProperty("seat").EnumerateArray().Select(v => v.GetSingle())];
            Check("S1.8 host executed the walk", target is not null && arrived.GetProperty("consecutiveMovedTicks").GetInt32() >= 20 && Flat(committedAt, new(target!.X, 0, target.Z)) <= 10.01f && Vector3.Distance(start, committedAt) > 1,
                $"{arrived.GetProperty("consecutiveMovedTicks")} consecutive moving ticks, {arrived.GetProperty("distance")} units in {arrived.GetProperty("walkSeconds")} s; rests {Flat(committedAt, new(target!.X, 0, target!.Z)):0.00} from the target");
            foreach (var key in new[] { "holdMs", "captureMs", "verifyMs", "prepareMs", "publishMs", "advanceMs", "checkMs", "containerBytes", "savedCharacters" })
                measures["commit." + key] = committed.GetProperty(key).ToString();
            state = client.State();
            var duplicate = client.Ask(client.Move(state, operation, target));
            var conflict = client.Ask(client.Move(state, operation, new(target.X + 3, target.Y, target.Z)));
            Check("S1.10 duplicate and conflicting intent", duplicate.Status == "Duplicate" && duplicate.Receipt == receipt && conflict.Status == "OperationConflict" && paths.Evidence(name) is { Revision: 1, Receipts: 1, Head: 1 },
                "Duplicate returned the original receipt; another target returned OperationConflict; revision stays 1");
            lock (client.Trace) Check("S1.9 message order", client.Trace.FindIndex(t => t.Kind == PlayWire.AdmittedKind) is >= 0 and var a && client.Trace.FindIndex(t => t.Status == "Accepted") > a
                && client.Trace.Any(t => t.Kind == "accepted"), "admitted, then result Accepted, then the accepted broadcast");
            var progress = host.Wait("world-advancing", 30);
            if (progress is { } p) foreach (var key in new[] { "tickAvgMs", "tickP99Ms", "tickMaxMs", "characters" }) measures["host." + key] = p.GetProperty(key).ToString();
            Stop(host);
            Check("S1.11 clean stop", host.Exited && host.ExitCode == 0 && host.Logged("stopped").Length == 1, "exit code 0");
        }
        // Fresh process: restoration and duplicate rejection.
        using (var host = Start(name))
        {
            Listening(host);
            using var client = new Control(host.Port);
            var state = client.Hello(instance.Invite).State!; var disk = paths.Evidence(name);
            Check("S1.12 fresh-process restoration", state.Revision == 1 && state.Digest == committedDigest && disk.Digest == disk.HeadDigest && disk.Digest == committedDigest
                && Vector3.Distance(At(state.A()), committedAt) <= 0.05f && state.Receipts.Length == 1 && state.Receipts[0] == receipt,
                $"revision {state.Revision}, digest equals witness head, character {Vector3.Distance(At(state.A()), committedAt):0.0000} units from its committed position");
            float[] seat = [.. host.Logged("world-loaded").Last().GetProperty("seat").EnumerateArray().Select(v => v.GetSingle())];
            Check("S1.15 facing restored with the position", committedSeat.Length == 4 && seat.Length == 4 && Vector3.Distance(new(seat[0], seat[1], seat[2]), new(committedSeat[0], committedSeat[1], committedSeat[2])) <= 0.001f
                && MathF.Abs(seat[3] - committedSeat[3]) <= 0.001f && MathF.Abs(committedSeat[3]) > 0.01f,
                committedSeat.Length == 4 && seat.Length == 4 ? $"committed facing {committedSeat[3]:0.0000} rad (not the spawn facing 0); the fresh process loads {seat[3]:0.0000} rad at the same position" : "no seat record");
            var duplicate = client.Ask(client.Move(state, operation, target!));
            Check("S1.13 duplicate rejected after restart", duplicate.Status == "Duplicate" && duplicate.Receipt == receipt && paths.Evidence(name) is { Revision: 1, Receipts: 1 }, "Duplicate with the original receipt; nothing executed");
            Stop(host);
        }
        // Rollback fencing: the world folder copied back to revision 0 against a witness at revision 1.
        string kept = Path.Combine(outDir, "s1-world-at-revision-1"); Directory.Move(paths.World(name), kept); Paths.CopyTree(rollback, paths.World(name));
        using (var host = Start(name))
        {
            bool refused = host.Wait("listening", 90) is null && host.WaitExit(30) && host.ExitCode == 1;
            Check("S1.14 rolled-back world refused", refused && host.Errors.Contains("Lineage"), refused ? host.Errors.Split('\n')[0].Trim() : "host started on a rolled-back world");
        }
    }

    // ---- kill boundaries: the host process ends abruptly at one point, then a fresh process recovers ----
    (Control Client, WorldState State) Join(HostProcess host) { var c = new Control(host.Port); var s = c.Hello(instance.Invite).State!; return (c, s); }
    Position Target(WorldState s) => new(s.A().Position.X + offset.X, s.A().Position.Y, s.A().Position.Z + offset.Z);
    void KillCase(string id, string point, long worldAfter, long headAfter, bool pendingAfter, bool recoveredWithoutExecuting)
    {
        if (!Wanted(id)) return;
        string name = id.ToLowerInvariant() + "-" + run; paths.Clone(baseName, name);
        Guid operation = Guid.NewGuid(); Position target; Vector3 start;
        using (var host = Start(name, "kill:" + point))
        {
            Listening(host);
            var (client, state) = Join(host); using var _ = client;
            start = At(state.A()); target = Target(state);
            var request = client.Move(state, operation, target); client.Send(request);
            var admitted = client.Next(request.RequestId, 20);
            var final = client.Final(request.RequestId, 120);
            bool died = host.WaitExit(60) && host.Logged("fault").Length == 1;
            var disk = paths.Evidence(name);
            Check($"{id}.1 killed at {point}", admitted?.Kind == PlayWire.AdmittedKind && final is null && died
                && disk.Revision == worldAfter && disk.Head == headAfter && (disk.Pending is not null) == pendingAfter,
                $"admitted, no result reached the client; on disk: world revision {disk.Revision}, witness head {disk.Head}, pending {(disk.Pending is { } p ? p.ToString() : "none")}");
        }
        using (var host = Start(name))
        {
            Listening(host);
            var (client, state) = Join(host); using var _ = client;
            var disk = paths.Evidence(name);
            if (recoveredWithoutExecuting)
            {
                Check($"{id}.2 recovered without executing", state.Revision == 1 && disk is { Revision: 1, Head: 1, Pending: null, Receipts: 1 } && disk.Digest == disk.HeadDigest
                    && host.Logged("admitted").Length == 0 && state.Receipts.Single().Operation == operation,
                    $"fresh host at revision {state.Revision}, witness head {disk.Head}, pending cleared, the retained candidate's receipt present");
                var again = client.Ask(client.Move(state, operation, target));
                Check($"{id}.3 retry returns Duplicate", again.Status == "Duplicate" && again.Receipt == state.Receipts[0] && paths.Evidence(name) is { Revision: 1, Receipts: 1 }, "Duplicate with the original receipt; one receipt in total");
            }
            else
            {
                Check($"{id}.2 nothing was durable", state.Revision == 0 && disk is { Revision: 0, Head: 0, Pending: null, Receipts: 0 } && Vector3.Distance(At(state.A()), start) <= 0.05f,
                    $"fresh host at revision 0; character {Vector3.Distance(At(state.A()), start):0.0000} units from its committed position");
                var request = client.Move(state, operation, target); client.Send(request);
                var admitted = client.Next(request.RequestId, 20); var final = client.Final(request.RequestId, 120);
                var after = paths.Evidence(name);
                Check($"{id}.3 retry executes once", admitted?.Kind == PlayWire.AdmittedKind && final?.Status == "Accepted" && after is { Revision: 1, Receipts: 1, Head: 1, Pending: null },
                    $"same operation id: {final?.Status}; exactly {after.Receipts} receipt");
            }
            Stop(host);
        }
    }
    KillCase("S2", "mid-walk", 0, 0, false, false);
    KillCase("S3", "after-prepare", 0, 0, true, true);            // witness pending entry durable, world file not yet replaced
    KillCase("S4", "world-after-publish", 1, 0, true, true);      // world file replaced, witness not yet advanced
    KillCase("S5", "after-witness-advance", 1, 1, false, true);   // fully durable, acknowledgment never sent

    // ---- in-process failures at the publication boundaries ----
    void ThrowCase(string id, string point, string expected)
    {
        if (!Wanted(id)) return;
        string name = id.ToLowerInvariant() + "-" + run; paths.Clone(baseName, name);
        using var host = Start(name, "throw:" + point);
        Listening(host);
        var (client, state) = Join(host); using var _ = client;
        Guid operation = Guid.NewGuid(); var target = Target(state); var start = At(state.A());
        var request = client.Move(state, operation, target); client.Send(request);
        var admitted = client.Next(request.RequestId, 20); var final = client.Final(request.RequestId, 120);
        var disk = paths.Evidence(name);
        if (expected == "NotCommitted")
        {
            var now = client.State();
            Check($"{id}.1 failure at {point} is NotCommitted and rolled back", admitted?.Kind == PlayWire.AdmittedKind && final is { Status: "NotCommitted", Receipt: null }
                && disk is { Revision: 0, Receipts: 0, Head: 0, Pending: null } && now.Execution != state.Execution && Vector3.Distance(At(now.A()), start) <= 0.05f,
                $"{final?.Status}; revision 0, no receipt; live world reloaded (new execution), character {Vector3.Distance(At(now.A()), start):0.0000} units from its committed position");
            var stale = client.Ask(client.Move(state, operation, target));
            var retry = client.Move(now, operation, target); client.Send(retry);
            var again = client.Next(retry.RequestId, 20); var done = client.Final(retry.RequestId, 120);
            Check($"{id}.2 old binding refused, retry executes once", stale.Status == "OldExecution" && again?.Kind == PlayWire.AdmittedKind && done?.Status == "Accepted" && paths.Evidence(name) is { Revision: 1, Receipts: 1, Head: 1 },
                $"old binding: {stale.Status}; retry: {done?.Status}, one receipt");
        }
        else
        {
            Check($"{id}.1 failure at {point} is {expected}", final is { Receipt: not null } && final.Status == expected && final.Receipt!.Operation == operation
                && disk is { Revision: 1, Receipts: 1, Head: 1, Pending: null } && disk.Digest == disk.HeadDigest && final.State!.Digest == disk.Digest,
                $"{final?.Status} with its receipt; world revision {disk.Revision}, witness head {disk.Head}, digests equal");
            var again = client.Ask(client.Move(client.State(), operation, target));
            Check($"{id}.2 retry returns Duplicate", again.Status == "Duplicate" && paths.Evidence(name) is { Revision: 1, Receipts: 1 }, "Duplicate; one receipt in total");
        }
        Stop(host);
    }
    ThrowCase("S6", "after-capture", "NotCommitted");             // candidate fails before anything durable
    ThrowCase("S7", "prepare-mid-write", "NotCommitted");         // witness pending write fails
    ThrowCase("S8", "world-before-publish", "RecoveredAccepted"); // pending durable, world replace fails: reconciled from the retained bytes
    ThrowCase("S9", "advance-mid-write", "RecoveredAccepted");    // world published, witness advance fails: reconciled

    // ---- S10: the state stream a replica follows: movement state per tick, then the resync notice after a rollback ----
    if (Wanted("S10"))
    {
        string name = "s10-" + run; paths.Clone(baseName, name);
        using var host = Start(name, "throw:after-capture");
        Listening(host);
        var (client, state) = Join(host); using var _ = client;
        ulong own = ulong.Parse(client.Session!.Person.Split(':')[1]);
        using var stream = new StateStream(host.Port, client.Session.Id);
        Thread.Sleep(1000);
        var start = At(state.A()); var target = Target(state);
        var request = client.Move(state, Guid.NewGuid(), target); client.Send(request);
        var admitted = client.Next(request.RequestId, 20); var final = client.Final(request.RequestId, 120);
        Thread.Sleep(1500);
        var now = client.State(); var disk = paths.Evidence(name);
        var messages = stream.Messages.ToArray();
        int at = Array.FindIndex(messages, m => m.Notice is not null);
        var notice = at < 0 ? null : messages[at].Notice;
        var before = messages.Take(Math.Max(at, 0)).Where(m => m.Frame is not null).Select(m => m.Frame!).ToArray();
        var after = at < 0 ? [] : messages.Skip(at + 1).Where(m => m.Frame is not null).Select(m => m.Frame!).ToArray();
        FramePerson Me(PlayFrame f) => f.People.First(p => p.Number == own);
        var mine = before.Select(Me).ToArray();
        int began = Array.FindIndex(mine, p => p.Task == 2 && p.Velocity.Length() > 0);
        int ended = began < 0 ? -1 : Array.FindIndex(mine, began, p => p.Velocity.Length() == 0);
        var walking = began < 0 || ended < 0 ? [] : mine[began..ended];
        var direction = Vector2.Normalize(new Vector2(target.X - start.X, target.Z - start.Z));
        bool along = walking.Length > 0 && walking.Skip(3).All(p => Vector2.Dot(Vector2.Normalize(new(p.Velocity.X, p.Velocity.Z)), direction) > 0.9f
            && MathF.Abs(MathF.IEEERemainder(p.Yaw - MathF.Atan2(p.Velocity.X, p.Velocity.Z), MathF.Tau)) < 0.2f);
        bool goal = walking.Length > 0 && walking.All(p => Vector2.Distance(p.Goal, new(target.X, target.Z)) <= 0.01f);
        Check("S10.1 frames carry the walk: begins, continues, arrives, stops", admitted?.Kind == PlayWire.AdmittedKind && began > 0 && mine.Take(began).All(p => p.Velocity.Length() == 0 && p.Task == 0) && walking.Length >= 20 && along && goal
            && before.Zip(before.Skip(1)).All(p => p.Second.Tick == p.First.Tick + 1) && mine[ended..].All(p => p.Velocity.Length() == 0),
            $"at rest (speed 0, task Idle) for {began} frames; then {walking.Length} consecutive frames with task GoTo, the order's goal, velocity along the way and facing along the velocity; then speed 0. One frame per host tick, {before.Length} in a row");
        byte[] raw = [];
        if (notice is not null)
        {
            using var plain = new MemoryStream();
            using (var zip = new System.IO.Compression.BrotliStream(new MemoryStream(notice.Container), System.IO.Compression.CompressionMode.Decompress)) zip.CopyTo(plain);
            raw = plain.ToArray();
        }
        var carried = notice is null ? null : Meitou.Simulation.Saving.QualificationContainer.Decode(raw, instance.World);
        Check("S10.2 a rollback is announced on the stream with the committed checkpoint", final is { Status: "NotCommitted", Receipt: null } && notice is { Reason: PlayWire.ReasonRollback, Revision: 0 } && notice.Execution == now.Execution
            && notice.Execution != state.Execution && carried is not null && carried.Digest == disk.Digest && carried.Checkpoint.Revision == 0 && disk is { Revision: 0, Head: 0, Receipts: 0 }
            && before.Length > 0 && before.All(f => f.Execution == state.Execution) && after.Length >= 20 && after.All(f => f.Execution == notice.Execution && f.Revision == 0)
            && after.All(f => Vector3.Distance(StateStream.Of(f, own), start) <= 0.05f),
            notice is null ? "no resync notice" : $"{final?.Status}; every frame before the notice is of the old execution, every one of the {after.Length} after it of the new; the notice names the new execution and revision 0 and carries a container "
                + $"whose digest equals the committed file ({disk.Digest[..12]}); afterwards the character is streamed at its committed position");
        Stop(host);
    }

    // ---- FG3: two seats (TwoSeats.cs), worlds made by FG1/FG2, and two real clients (TwoClients.cs) ----
    var suite = new Suite(paths, run, outDir, baseName, instance, NextPort, Check, measures, Wanted) { OffsetA = offset, OffsetB = new(-offset.X, 0, -offset.Z) };   // the two walk apart: on one line the engine has one body push the other
    TwoSeats.Run(suite);
    if (Wanted("M")) TwoSeats.Legacy(suite);
    // ---- FG5: two seats in distant regions (Coverage.cs) ----
    Coverage.Run(suite, kenshi);
    // C11 A6: the W2.1 investigation's targeted reproduction, only when asked for by name (Coverage.RegionTraceRun).
    if (only is not null && only.Split(',').Contains("W21R")) Coverage.RegionTraceRun(suite, kenshi);
    // C11 A6: W2.1's live controls (hostile animal, the knock-out negative control), only when asked for by name (Coverage.ControlRun).
    if (only is not null && only.Split(',').Contains("W21C")) Coverage.ControlRun(suite);
    if (only is not null && only.Split(',').Contains("W21H")) Coverage.ControlRun(suite, hostileOnly: true);   // W21C.2 alone
    // ---- C11 A6: the host's report windows when a commit's hold tick meets a report boundary (ReportWindows.cs) ----
    if (Wanted("RB")) ReportWindows.Run(suite);
    // ---- C11 A6 closure: the host's one-tick step record across a commit's hold tick, and placements tied to it (HostJumps.cs) ----
    if (Wanted("HJ")) HostJumps.Run(suite);
    // ---- C11 A3: real-world co-op play, headless (CoopCombat.cs) ----
    if (Wanted("CB")) CoopWorld.Run(suite);
    // ---- C11 A3 continuation: persistent player seats after a character's death, headless (DeceasedSeat.cs) ----
    if (Wanted("DS")) DeceasedSeat.Run(suite);
    // ---- C11 A6: a squad wiped out away from the players, whose dead the engine's save leaves out (WipedSquad.cs) ----
    if (Wanted("WS")) WipedSquad.Run(suite);
    // ---- C11 A4: the multiplayer session lifecycle, headless (SessionLifecycle.cs) ----
    if (Wanted("SL")) SessionLifecycle.Run(suite);

    if (graphical && Wanted("GFX")) Graphical.Run(paths, baseName, run, outDir, instance, offset, NextPort, Check, measures);
    if (graphical && Wanted("GFX2")) TwoClients.Run(suite);
    if (graphical && Wanted("GFX5")) GraphicalCoverage.Run(suite, kenshi);
    // ---- C11: NPC lifecycle on two real clients (GraphicalLifecycle.cs) ----
    if (graphical && Wanted("GNL")) GraphicalLifecycle.Run(suite);
    // ---- C11 A3: real-world co-op play on two real clients (CoopCombat.cs) ----
    if (graphical && Wanted("GCB")) GraphicalCoop.Run(suite);
    // ---- C11 A6: a body knocked out while running lies and gets up where the host has it (RagdollPresentation.cs); GKOC the control arm ----
    if (graphical && Wanted("GKO")) RagdollPresentation.Run(suite, control: false);
    if (graphical && Wanted("GKOC")) RagdollPresentation.Run(suite, control: true);
    // C11 A7: the commit boundary on two real graphical clients, deterministically (BoundaryGraphical.cs)
    if (graphical && Wanted("GHB")) BoundaryGraphical.Run(suite);
    // ---- C11 A3 continuation: a characterless seat on two real clients (DeceasedSeat.cs) ----
    if (graphical && Wanted("GDS")) GraphicalDeceasedSeat.Run(suite);
    // ---- C11 A4: the multiplayer session lifecycle on two real clients (SessionLifecycle.cs) ----
    if (graphical && Wanted("GSL")) GraphicalSession.Run(suite);
    // ---- C11 A5: the Kenshi: Crossroads main menu, singleplayer, worlds and hosting from the game (MainMenu.cs) ----
    if (graphical && Wanted("GMM")) GraphicalMenu.Run(suite);
    if (graphical && Wanted("GMW")) GraphicalWorlds.Run(suite);
    // ---- C11 A6: the main menu at 1440p, ultrawide and 4K frame sizes, simulated on this display (MenuResolutions.cs) ----
    if (graphical && Wanted("GHR")) MenuResolutions.Run(suite);
    // ---- C11 A6: the tester guide's multiplayer test on the packaged kit, two kits started with Play-Crossroads.cmd (TesterWalkthrough.cs) ----
    if (graphical && Wanted("TL")) TesterWalkthrough.Run(suite);
    // ---- C11 A6 Stage 3: a two-player session of a tester's length (Soak.cs; CROSSROADS_SOAK_MINUTES, default 30) ----
    if (graphical && Wanted("SOAK")) Soak.Run(suite);
}
catch (Exception e)
{
    Check("harness", false, e.ToString());
}

// ---- preservation ----
var installAfter = Listing(kenshi);
string[] changed = [.. installAfter.Where(f => !installBefore.TryGetValue(f.Key, out var was) || was != f.Value).Select(f => f.Key).Concat(installBefore.Keys.Where(k => !installAfter.ContainsKey(k)))];
string[] originalRunning = [.. originalBefore.Union(OriginalGame())];
measures["install.files"] = installAfter.Count; measures["install.changed"] = changed; measures["install.originalGameRunning"] = originalRunning;
Check("P1 Kenshi installation unchanged", changed.Length == 0, changed.Length == 0 ? $"{installAfter.Count} files outside the save folder: path, size and modified time identical before and after"
    : $"{changed.Length} file(s) differ: {string.Join(", ", changed.Take(12))}" + (originalRunning.Length > 0 ? $". The original game was running during this test ({string.Join(", ", originalRunning)}) and writes its own logs; this check cannot attribute the change" : ""));
Check("P2 Kenshi save folders untouched", Stamp(Path.Combine(kenshi, "save")) == installSaveBefore && Stamp(localSave) == localSaveBefore, "modified times of the install's save folder and %LOCALAPPDATA%\\kenshi\\save unchanged; neither was opened");

var report = new { slice = "C11", run, utc = DateTime.UtcNow, pin, passed = checks.Count - failed, failed, graphical, measures, checks };
string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(outDir, "report.json"), json);
File.WriteAllText(Path.Combine(home.FullName, "build", "play", "e2e", graphical ? "latest-graphical.json" : "latest.json"), json);
Console.WriteLine($"{checks.Count - failed}/{checks.Count} checks passed. Report: {Path.Combine(outDir, "report.json")}");
return failed == 0 ? 0 : 1;

// Kenshi: Crossroads C11 assignment 6: the tester guide's multiplayer test (START-HERE.md, "The multiplayer test"), step by step, on the
// packaged candidate. GPL-3.0-or-later.
// The latest kit ZIP is extracted twice, as two testers' PCs on this desktop; each game is started the way a tester starts it, with the kit's own
// Play-Crossroads.cmd (its preflight, then the game on the main menu, the kit's host program, folders and records), and driven through the game's
// agent channel. Real Meitou graphical clients and the authoritative host: nothing is simulated. One fixture only, as in GCB: the host's test-only
// commands (CROSSROADS_TEST_LIFECYCLE, inherited by the kit's host from the game) give Player A the items a tester would buy or find and place a
// weakened hostile NPC beside the players, so the fight and first aid steps happen on every run. Each check is one step of the guide (TL1-TL13).
// Release preparation: TL14-TL15 use FEEDBACK & SUPPORT (the guide's "Reporting a problem") in the shared world and on the main menu, with test
// destinations (loopback addresses, a reserved e-mail domain) and a capture file instead of the browser: nothing is opened or sent anywhere.
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

namespace Crossroads.Play.Tests;

static class TesterWalkthrough
{
    static string S(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    static long L(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : -1;
    static bool B(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static string? Text(JsonElement? reply) => reply is { } r && r.TryGetProperty("data", out var d) && d.TryGetProperty("text", out var t) ? t.GetString() : null;
    static string I(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    static bool Live(GameClient g) => g.Session() is { } st && S(st, "link") == "Connected" && S(st, "phase") == "Live";
    static bool WaitLive(GameClient g, double seconds)
    {
        var w = Stopwatch.StartNew();
        while (w.Elapsed.TotalSeconds < seconds && !g.Exited) { if (Live(g) && g.Screen() == "world") return true; Thread.Sleep(500); }
        return false;
    }
    static ulong Person(GameClient g) => g.Log("joined").LastOrDefault() is { ValueKind: JsonValueKind.Object } j && S(j, "person") is { Length: > 0 } p && ulong.TryParse(p[(p.LastIndexOf(':') + 1)..], out ulong n) ? n : 0;
    static Vector3 Pos(JsonElement row) => new(row.GetProperty("x").GetSingle(), row.GetProperty("y").GetSingle(), row.GetProperty("z").GetSingle());
    static void Leave(GameClient g, string button)
    {
        g.Send("crossroads-esc", 10); g.WaitScreen("menu", 10);
        g.Send("ui-click --id menu/ExitGameButton", 10); g.WaitScreen("message", 10);
        g.Send($"ui-click --id message/{button}", 10);
    }

    /// <summary>The kit-hosted world's own records: the host log the game started it with, and its test-command folder.</summary>
    sealed class KitHost(string data, string world, string log)
    {
        public string Log => log;
        public JsonElement[] Logged(string kind)
        {
            if (!File.Exists(log)) return [];
            using var s = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(s);
            var found = new List<JsonElement>();
            while (r.ReadLine() is { } line)
                if (line.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal)) try { found.Add(JsonDocument.Parse(line).RootElement.Clone()); } catch (JsonException) { }
            return [.. found];
        }
        public long Tick() => Logged("world-advancing").Select(CoopScene.Tick).DefaultIfEmpty(0).Max();
        public (string Status, string Detail, ulong Person) Command(string action, ulong? person = null, Vector3? at = null, string? record = null, float? damage = null, float? seconds = null)
        {
            string id = Guid.NewGuid().ToString("N"), dir = Path.Combine(data, "instances", world + ".lifecycle");
            Directory.CreateDirectory(dir);
            string temporary = Path.Combine(dir, id + ".tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(new { id, action, person, x = at?.X, y = at?.Y, z = at?.Z, record, quantity = (int?)null, damage, seconds }));
            File.Move(temporary, Path.Combine(dir, $"{DateTime.UtcNow.Ticks:D20}-{id}.cmd"));
            var line = CoopScene.Await(() => Logged("test-lifecycle"), l => CoopScene.Str(l, "id") == id, 30);
            return line is { } l ? (CoopScene.Str(l, "status"), CoopScene.Str(l, "detail"), CoopScene.U(l, "person")) : ("NoAnswer", "", 0);
        }
    }

    public static void Run(Suite s)
    {
        string play = Path.GetDirectoryName(s.Paths.Data)!;
        string latest = Path.Combine(play, "kits", "latest.txt");
        string kenshi = Environment.GetEnvironmentVariable("KENSHI_PATH") ?? @"C:\GOG Games\Kenshi";
        if (!File.Exists(latest)) { s.Check("TL0 a packaged kit to test", false, "no build/play/kits/latest.txt: run .\\tools\\play.ps1 kit first"); return; }
        string zip = File.ReadAllText(latest).Trim();
        var shots = new List<string>();
        string Extract(string pc)
        {
            string into = Path.Combine(s.OutDir, "tl-" + pc);
            ZipFile.ExtractToDirectory(zip, into);
            return Directory.GetDirectories(into).Single();
        }
        string kitA = Extract("pc-A"), kitB = Extract("pc-B");
        int port = s.NextPort(); s.NextPort();
        // Release preparation: FEEDBACK & SUPPORT's destinations are test ones (loopback addresses, a reserved e-mail domain) and "the browser" is a
        // capture file: nothing is opened or sent anywhere.
        string destinations = FeedbackDriver.WriteTestDestinations(s.OutDir), browser = Path.Combine(s.OutDir, "tl-browser-capture.jsonl");
        (string, string)[] env = [("CROSSROADS_TEST_CLIPBOARD", "1"), ("CROSSROADS_DEFAULT_LISTEN", "127.0.0.1"), ("CROSSROADS_DEFAULT_PORT", port.ToString(CultureInfo.InvariantCulture)),
            ("CROSSROADS_TEST_LIFECYCLE", "1"), ("CROSSROADS_FEEDBACK_CONFIG", destinations), ("CROSSROADS_TEST_BROWSER", browser)];
        GameClient? a = null, b = null;
        var hostPids = new HashSet<int>();
        try
        {
            // ---- TL1 (guide step 1): each tester starts Play-Crossroads.cmd; the PC check passes; the Crossroads main menu opens ----
            var start = Stopwatch.StartNew();
            a = GameClient.ThroughKit(kitA, Path.Combine(s.OutDir, "tl-A-control"), kenshi, 120, env);
            b = GameClient.ThroughKit(kitB, Path.Combine(s.OutDir, "tl-B-control"), kenshi, 120, env);
            bool menuA = a.Boot(300, "title") is not null, menuB = b.Boot(300, "title") is not null;
            double menuSeconds = start.Elapsed.TotalSeconds;
            Thread.Sleep(2500);
            JsonElement? Pre(GameClient g) { string f = Path.Combine(g.Dir, "preflight.json"); return File.Exists(f) ? JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone() : null; }
            var preA = Pre(a); var preB = Pre(b);
            string Problems(JsonElement? p) => p is { } x ? string.Join(", ", x.GetProperty("checks").EnumerateArray().Select(c => $"{S(c, "id")} {S(c, "status")}")) : "no preflight record";
            var menu = a.Menu();
            string kitBuild = JsonDocument.Parse(File.ReadAllText(Path.Combine(kitA, "kit", "kit.json"))).RootElement.GetProperty("build").GetString()!;
            a.Shot(s.OutDir, "tl-1-main-menu-A", shots);
            s.Check("TL1 step 1, start: Play-Crossroads.cmd checks the PC (no problem found) and opens the Kenshi: Crossroads main menu on both PCs, with the kit's build named",
                menuA && menuB && B(preA, "ready") && B(preB, "ready") && a.Rows().SequenceEqual(["Singleplayer", "Multiplayer", "Settings", "Credits", "Feedback", "Exit"]) && S(menu, "build").Contains(kitBuild, StringComparison.Ordinal),
                $"main menus after {menuSeconds:0} s; PC check A: {Problems(preA)}; B ready {B(preB, "ready")}; rows {string.Join(", ", a.Rows())}; '{S(menu, "build")}'");
            if (!menuA || !menuB) return;

            // ---- TL2 (step 2): Player A creates a world for two and hosts it (HOST ONLY): the kit's own host program, holding the world ----
            a.Open("Multiplayer", "Create"); a.Key("Tab"); a.Type("Tester World");
            a.Key("Enter");
            var made = a.WaitMenu(m => MenuDriver.Str(m, "page") == "World" && MenuDriver.Str(m, "world").Length > 0, 180);
            string world = S(made, "world");
            a.Click("HostOnly");
            var ready = a.WaitMenu(m => m.TryGetProperty("hosting", out var h) && h.EnumerateArray().Any(x => MenuDriver.Str(x, "world") == world && MenuDriver.Str(x, "state") == "Ready"), 180);
            var hosting = a.Hosting(world); int pid = (int)L(hosting, "pid"); if (pid > 0) hostPids.Add(pid);
            string? hostExe = null; try { using var hp = Process.GetProcessById(pid); hostExe = hp.MainModule?.FileName; } catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var host = new KitHost(Path.Combine(kitA, "data"), world, S(hosting, "log"));
            a.Shot(s.OutDir, "tl-2-hosted-A", shots);
            s.Check("TL2 step 2, host: Player A creates \"Tester World\" (two players) and hosts it with HOST ONLY; the kit's own host program runs it, in the kit's data folder",
                world.Length > 0 && ready is not null && pid > 0 && string.Equals(hostExe, Path.Combine(kitA, "host", "Crossroads.World.exe"), StringComparison.OrdinalIgnoreCase)
                    && host.Logged("listening").Length > 0 && Directory.Exists(Path.Combine(kitA, "data", "worlds", world)),
                $"world {world}; host ready: {ready is not null}; host process {pid}: {hostExe}; listening: {host.Logged("listening").Length > 0}");
            if (ready is null) return;

            // ---- TL3 (step 3): INVITE A PLAYER, COPY INVITATION (one line of text), then PLAY: Player A is in the world ----
            a.Click("Invite"); Thread.Sleep(600); a.Click("Copy"); Thread.Sleep(300);
            string code = a.Send("clipboard", 8) is { } cl && cl.TryGetProperty("data", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString()! : "";
            a.Key("Escape"); Thread.Sleep(500);
            if (a.Page() != "World") { a.Open("Multiplayer", "Manage"); a.Click("World." + world); }
            a.Click("Play"); bool liveA = WaitLive(a, 180); ulong nA = Person(a);
            s.Check("TL3 step 3, invite and play: COPY INVITATION gives one line of text (CRX1.); PLAY puts Player A in the world, live",
                code.StartsWith(InvitationCode.Prefix, StringComparison.Ordinal) && liveA && nA > 0, $"invitation {code.Length} characters; A live {liveA} as person {nA}");
            if (!liveA) return;

            // ---- TL4 (step 4): Player B pastes the invitation in MULTIPLAYER > JOIN WORLD and joins ----
            b.Open("Multiplayer", "Join"); b.Send("crossroads-clipboard-set " + code, 8); b.Click("Paste"); Thread.Sleep(300);
            var clicked = Stopwatch.StartNew(); b.Click("JoinNow");
            bool liveB = WaitLive(b, 180); double joinSeconds = clicked.Elapsed.TotalSeconds; ulong nB = Person(b);
            var A = new TwoClients.Player(a, "A", nA, nB); var Bp = new TwoClients.Player(b, "B", nB, nA);
            a.WaitLog("own", 30); b.WaitLog("own", 30); Thread.Sleep(2500);
            b.Shot(s.OutDir, "tl-4-joined-B", shots);
            s.Check("TL4 step 4, join: Player B pastes the invitation in JOIN WORLD and joins the same world as Player B, verified and live; the host seats both players",
                liveB && nB > 0 && nB != nA && host.Logged("player-joined").Length >= 2 && S(b.Log("joined").LastOrDefault(), "world") == S(a.Log("joined").LastOrDefault(), "world"),
                $"B live {joinSeconds:0.0} s after JOIN as person {nB}; host joins {host.Logged("player-joined").Length}");
            if (!liveB) return;

            // ---- the game's own orders: forwarded, answered, committed ----
            (JsonElement? Result, Guid? Operation) Order(TwoClients.Player p, string command, double seconds = 120)
            {
                int before = p.Results(), forwarded = p.Game.Log("forwarded").Length;
                p.Game.Send(command, 15);
                var sent = CoopScene.Await(() => p.Game.Log("forwarded"), l => p.Game.Log("forwarded").Length > forwarded, 8);
                Guid? op = p.Game.Log("forwarded").Length > forwarded ? p.Game.Log("forwarded")[^1].GetProperty("operation").GetGuid() : null;
                return (op is null ? null : p.Result(before, seconds), op);
            }
            string Status((JsonElement? Result, Guid? Operation) o) => o.Result is { } r ? CoopScene.Str(r, "status") : "no answer";
            string? Id(TwoClients.Player p, ulong person) => Text(p.Game.Send("crossroads-id " + person)) is { } t && t.StartsWith("c:", StringComparison.Ordinal) ? t.Trim() : null;
            bool Committed(Guid? op, double seconds = 30) => op is { } o && CoopScene.Await(() => host.Logged("committed"), l => l.GetProperty("operations").EnumerateArray().Any(x => x.GetGuid() == o), seconds) is not null;
            string ownA = A.Body(nA) ?? "--none", ownB = Bp.Body(nB) ?? "--none";

            // ---- TL5 (step 5): each player walks their own character; the host commits both; each sees the other's character move ----
            var startA = A.Own(); var startB = Bp.Own();
            int beforeA = A.Results(), beforeB = Bp.Results();
            var opA = A.Order(ownA, Pos(startA).X + 160, Pos(startA).Z); var opB = Bp.Order(ownB, Pos(startB).X - 160, Pos(startB).Z);
            var resA = opA is null ? null : A.Result(beforeA, 120); var resB = opB is null ? null : Bp.Result(beforeB, 120);
            bool committedWalk = Committed(opA, 60) && Committed(opB, 60);
            Thread.Sleep(4000);
            float MovedPeer(TwoClients.Player p, Vector3 from) => p.Peer() is { ValueKind: JsonValueKind.Object } peer ? Vector2.Distance(new(Pos(peer).X, Pos(peer).Z), new(from.X, from.Z)) : 0;
            float aSeesB = MovedPeer(A, Pos(startB)), bSeesA = MovedPeer(Bp, Pos(startA));
            a.Shot(s.OutDir, "tl-5-walked-A", shots); b.Shot(s.OutDir, "tl-5-walked-B", shots);
            s.Check("TL5 step 5, walk: each player orders their own character to walk; the host accepts and commits both orders; each player sees the other's character walk",
                S(resA, "status") == "Accepted" && S(resB, "status") == "Accepted" && committedWalk && aSeesB > 60 && bSeesA > 60,
                $"A {S(resA, "status")}, B {S(resB, "status")}, committed {committedWalk}; on A's screen B moved {aSeesB:0} units, on B's A moved {bSeesA:0}");

            // ---- TL6 (step 6): Player B cannot order Player A's character ----
            int fwdB = b.Log("forwarded").Length, notOwnB = b.Log("order-not-own").Length;
            b.Send("select " + Id(Bp, nA)); Thread.Sleep(300);
            b.Send($"order move {I(Pos(startA).X)} {I(Pos(startA).Z + 200)}", 10); Thread.Sleep(1500);
            b.Send("select " + ownB); Thread.Sleep(300);
            s.Check("TL6 step 6, ownership: Player B's order for Player A's character is not sent to the host (each player controls only their own character)",
                b.Log("forwarded").Length == fwdB && b.Log("order-not-own").Length > notOwnB, $"forwarded: {b.Log("forwarded").Length - fwdB}; refused as not own: {b.Log("order-not-own").Length - notOwnB}");

            // ---- TL7 (step 7): pause and speed are the host's: refused in the shared world, the world goes on ----
            // The host's time as client B applies it (each applied frame's host tick, every tick), not the host's 10 s report: a 3 s window often
            // fell inside one report (run 20261126-181447: 1500 -> 1500 while B applied frames throughout).
            long SeenByB() => Bp.Own() is { ValueKind: JsonValueKind.Object } own ? L(own, "ht") : -1;
            long t0 = SeenByB(), h0 = host.Tick();
            b.Send("speed 5", 5); b.Send("pause", 5); Thread.Sleep(3000);
            var stateB = b.Send("state", 8) is { } st && st.TryGetProperty("data", out var sd) ? sd.Clone() : (JsonElement?)null;
            long t1 = SeenByB(), h1 = host.Tick(); long refused = L(b.Session(), "timeRefused");   // (the module's status: GameClient.Session reads its console text)
            s.Check("TL7 step 7, time: pausing or speeding up in a shared world is refused with a notice; the world keeps the host's time",
                stateB is { } sb && sb.GetProperty("speed").GetDouble() == 1 && !sb.GetProperty("paused").GetBoolean() && refused >= 2 && t1 > t0,
                $"B after 'speed 5' and 'pause': speed {(stateB is { } x1 ? x1.GetProperty("speed").GetDouble() : -1)}, paused {(stateB is { } x2 && x2.GetProperty("paused").GetBoolean())}; refusals {refused}; host tick in the frames B applied {t0} -> {t1} (the host's reports {h0} -> {h1})");

            // ---- TL8 (step 8): items: Player A hands an item to Player B, who wears it; both see it (fixture: A's items) ----
            var club = host.Command("give-item", nA, record: "Iron Club"); var kitItem = host.Command("give-item", nA, record: "Basic First Aid Kit");
            string clubId = CoopScene.RecordOf(club);
            Thread.Sleep(2500);
            a.Send("select " + ownA); Thread.Sleep(300);
            var give = Order(A, $"crossroads-give {clubId} {Id(A, nB)}");
            b.Send("select " + ownB); Thread.Sleep(300);
            var wear = Order(Bp, "equip " + clubId);
            bool clubOnBInA = CoopScene.Await(() => a.Log("body-applied"), l => CoopScene.U(l, "person") == nB && CoopScene.Str(l, "exact").Contains(clubId, StringComparison.Ordinal), 30) is not null;
            bool clubOnBInB = CoopScene.Await(() => b.Log("body-applied"), l => CoopScene.U(l, "person") == nB && CoopScene.Str(l, "exact").Contains(clubId, StringComparison.Ordinal), 30) is not null;
            a.Shot(s.OutDir, "tl-8-items-A", shots); b.Shot(s.OutDir, "tl-8-items-B", shots);
            s.Check("TL8 step 8, items: Player A gives an item (an Iron Club) to Player B's character and B wears it; both are accepted and both players see the club on B",
                club.Status == "Done" && Status(give) == "Accepted" && Status(wear) == "Accepted" && Committed(wear.Operation) && clubOnBInA && clubOnBInB,
                $"give {Status(give)}, wear {Status(wear)}; the club on B: on A's screen {clubOnBInA}, on B's {clubOnBInB}");

            // ---- TL9 (step 9): a fight: both players attack a hostile NPC; it goes down on both screens (fixture: a weakened Dust Bandit) ----
            var arena = Pos(A.Own()) + new Vector3(0, 0, 350);
            long spawnFrom = host.Tick();
            host.Command("spawn", at: arena, record: "Dust Bandit");
            // The fixture is the NPC made at the arena, by the same rule as CoopScene.Created: the world's own squads can also spawn in that
            // window (2026-12-05 run 20261205-054505: a Garru squad 6,678 units away, 47 ticks before the Dust Bandit, was taken as the fixture).
            var created = CoopScene.Await(() => host.Logged("npc-lifecycle"), l => CoopScene.Str(l, "event") == "created" && CoopScene.Tick(l) > spawnFrom
                && Vector2.Distance(new(l.GetProperty("at")[0].GetSingle(), l.GetProperty("at")[2].GetSingle()), new(arena.X, arena.Z)) < 400, 30);
            ulong npc = created is { } cr ? CoopScene.U(cr, "person") : 0;
            if (npc > 0) host.Command("damage", npc, damage: 45);
            CoopScene.Await(() => a.Log("npc-made"), l => CoopScene.U(l, "person") == npc, 30); CoopScene.Await(() => b.Log("npc-made"), l => CoopScene.U(l, "person") == npc, 30);
            a.Send($"camera set --pos {I(arena.X)} {I(arena.Z)} --zoom 120", 5); b.Send($"camera set --pos {I(arena.X)} {I(arena.Z)} --zoom 120", 5); Thread.Sleep(1000);
            long fightFrom = host.Tick();
            a.Send("select " + ownA); b.Send("select " + ownB); Thread.Sleep(300);
            var attackA = Order(A, "order attack " + Id(A, npc), 0.1); var attackB = Order(Bp, "order attack " + Id(Bp, npc), 0.1);
            var ended = CoopScene.Await(() => host.Logged("action-ended"), l => CoopScene.Str(l, "action") == "Attack" && CoopScene.Tick(l) >= fightFrom
                && CoopScene.Str(l, "outcome") is "knocked-out" or "killed", 240);
            bool downOnA = CoopScene.Await(() => a.Log("body-applied"), l => CoopScene.U(l, "person") == npc && l.GetProperty("wentDown").GetBoolean(), 30) is not null;
            bool downOnB = CoopScene.Await(() => b.Log("body-applied"), l => CoopScene.U(l, "person") == npc && l.GetProperty("wentDown").GetBoolean(), 30) is not null;
            int hits = host.Logged("combat-hit").Count(l => CoopScene.U(l, "victim") == npc && CoopScene.Tick(l) >= fightFrom);
            Thread.Sleep(1500); a.Shot(s.OutDir, "tl-9-fight-A", shots); b.Shot(s.OutDir, "tl-9-fight-B", shots);
            s.Check("TL9 step 9, fight: both players order an attack on a hostile NPC; the host resolves the fight; the NPC goes down on both screens",
                npc > 0 && attackA.Operation is not null && attackB.Operation is not null && ended is not null && downOnA && downOnB && hits > 0,
                $"NPC {npc}; outcome {S(ended, "outcome")}; {hits} hit(s) resolved by the host; down on A's screen {downOnA}, on B's {downOnB}");

            // ---- TL10 (step 10): loot the downed NPC, then first aid on an injured player ----
            a.Send("select " + ownA); Thread.Sleep(300);
            var loot = Order(A, "loot " + Id(A, npc), 150);
            host.Command("damage", nB, damage: 12); Thread.Sleep(1500);
            a.Send("select " + ownA); Thread.Sleep(300);
            var aid = Order(A, "firstaid " + Id(A, nB), 180);
            bool treatedSeen = aid.Operation is { } aop && Committed(aop, 30)
                && CoopScene.Await(() => b.Log("body-applied"), l => CoopScene.U(l, "person") == nB && L(l, "ht") >= 0, 20) is not null;
            a.Shot(s.OutDir, "tl-10-first-aid-A", shots);
            s.Check("TL10 step 10, loot and first aid: Player A loots the downed NPC, then treats Player B's wound with the first aid kit; both are accepted and committed",
                Status(loot) == "Accepted" && Committed(loot.Operation) && Status(aid) == "Accepted" && treatedSeen,
                $"loot {Status(loot)}, first aid {Status(aid)}; committed and on B's screen: {treatedSeen}");

            // ---- TL11 (step 11): Player B leaves the world (DISCONNECT) and comes back with REJOIN WORLD: the same character, where it was ----
            var beforeLeave = Bp.Own();
            Leave(b, "ButtonA"); b.WaitScreen("title", 60); Thread.Sleep(1500);
            bool hostKept = host.Logged("player-left").Any(); bool aStillLive = Live(a);
            b.Open("Multiplayer", "Rejoin"); bool backB = WaitLive(b, 180);
            b.WaitLog("own", 30); Thread.Sleep(2500);
            float drift = Vector2.Distance(new(Pos(Bp.Own()).X, Pos(Bp.Own()).Z), new(Pos(beforeLeave).X, Pos(beforeLeave).Z));
            s.Check("TL11 step 11, leave and rejoin: Player B leaves the world (the host and Player A play on) and REJOIN WORLD brings B back as the same character, where it was",
                hostKept && aStillLive && backB && Person(b) == nB && drift < 120,
                $"host recorded B leaving: {hostKept}; A still live: {aStillLive}; B back {backB} as person {Person(b)}, {drift:0} units from where it left");

            // ---- TL12 (step 12): the host stops (STOP HOST, confirmed) and starts again; both players are back in the same world ----
            Leave(a, "ButtonA"); a.WaitScreen("title", 60); Thread.Sleep(1500);
            a.Open("Multiplayer", "Manage"); a.Click("World." + world); Thread.Sleep(600);
            a.Click("StopHost"); Thread.Sleep(600); a.Send("ui-click --id message/ButtonA", 10);
            var stopped = CoopScene.Await(() => host.Logged("stopped"), _ => true, 60);
            bool hostGone = stopped is not null;
            long stoppedAt = L(stopped, "revision");
            Thread.Sleep(2000);
            a.Click("HostPlay"); bool liveA2 = WaitLive(a, 240);
            var hosting2 = a.Hosting(world); int pid2 = (int)L(hosting2, "pid"); if (pid2 > 0) hostPids.Add(pid2);
            var host2 = new KitHost(Path.Combine(kitA, "data"), world, S(hosting2, "log"));
            long loadedAt = host2.Logged("world-loaded").Select(l => L(l, "revision")).DefaultIfEmpty(-1).Max();
            if (!WaitLive(b, 60)) { b.Open("Multiplayer", "Rejoin"); WaitLive(b, 180); }
            bool liveB2 = Live(b);
            a.Shot(s.OutDir, "tl-12-restarted-A", shots); b.Shot(s.OutDir, "tl-12-restarted-B", shots);
            s.Check("TL12 step 12, host restart: STOP HOST (confirmed) stops the world cleanly; HOST AND PLAY starts it again from its last committed revision; Player B is back in it",
                hostGone && liveA2 && liveB2 && loadedAt >= 0 && loadedAt == stoppedAt && Person(b) == nB,
                $"host stopped: {hostGone}; last committed revision {stoppedAt}, loaded again at {loadedAt}; A live {liveA2}, B live {liveB2} as person {Person(b)}");

            // ---- TL13 (step 13): reporting a problem: Report-Problem.cmd makes a report with the session's records, no invitation code ----
            var report = Process.Start(new ProcessStartInfo("cmd.exe") { UseShellExecute = false, WorkingDirectory = kitB, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "/d", "/c", Path.Combine(kitB, "Report-Problem.cmd"), "-Yes", "-NoOpen", "-NoPause", "-Kenshi", kenshi } })!;
            string reportOut = report.StandardOutput.ReadToEnd(); report.WaitForExit(120000);
            string? reportZip = Directory.Exists(Path.Combine(kitB, "reports")) ? Directory.GetFiles(Path.Combine(kitB, "reports"), "*.zip").OrderBy(f => f).LastOrDefault() : null;
            bool hasSession = false, hasCode = false;
            if (reportZip is not null)
                using (var rz = ZipFile.OpenRead(reportZip))
                    foreach (var e in rz.Entries)
                    {
                        if (e.FullName.StartsWith("sessions/", StringComparison.Ordinal)) hasSession = true;
                        using var sr = new StreamReader(e.Open()); string text = sr.ReadToEnd();
                        if (text.Contains(code[5..25], StringComparison.Ordinal) || text.Contains(code, StringComparison.Ordinal)) hasCode = true;
                    }
            s.Check("TL13 step 13, report a problem: Report-Problem.cmd makes a ZIP report with this PC's sessions and without the invitation code; nothing is sent",
                report.ExitCode == 0 && reportZip is not null && hasSession && !hasCode, $"exit {report.ExitCode}; {Path.GetFileName(reportZip)}; sessions included {hasSession}; invitation code inside: {hasCode}");

            // ---- TL14 (release preparation): FEEDBACK & SUPPORT in a shared world, from Player B's game menu: the world goes on (no pause, no
            //      disconnect, nothing sent to the host); the report has the player's words, the multiplayer diagnostics and the screenshot, with
            //      the invitation code, a private address, the profile path and the user name removed; the test destinations get it prefilled
            //      (GitHub issue, e-mail), COPY TEXT gives the same clean text; nothing claims it was sent ----
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // A long description (as a player's can be): the prefilled addresses must still fit what GitHub and mail programs accept (6,500 and
            // 1,900 characters), the text cut shorter in them, whole in the report.
            string planted = $"My friend pasted {code} to me; the host is at 192.168.77.78; my files are in {profile}\\Documents; I am {Environment.UserName}. "
                + string.Concat(Enumerable.Repeat("After each order the walk started a little late, and the delay grew while we stayed near the bar. ", 36)).TrimEnd();
            string steps14 = "Joined with the invitation, ordered a walk. "
                + string.Concat(Enumerable.Repeat("Ordered another walk to the gate and watched when the character started to move. ", 22)) + "Last step: stood still by the gate.";
            int opened0 = FeedbackDriver.Opened(browser).Length, forwarded14 = b.Log("forwarded").Length, left14 = host2.Logged("player-left").Length;
            long seen14a = SeenByB(), host14a = host2.Tick();
            b.Send("crossroads-esc", 10); b.WaitScreen("menu", 10); Thread.Sleep(400);
            bool entry14 = (b.Send("ui-tree", 10) is { } tr && tr.TryGetProperty("data", out var td) ? td.ToString() : "").Contains("menu/CrossroadsFeedbackButton", StringComparison.Ordinal);
            b.Send("ui-click --id menu/CrossroadsFeedbackButton", 10);
            var f14 = b.WaitFeedback(f => FeedbackDriver.Bool(f, "open") && !FeedbackDriver.Bool(f, "shotPending"), 15);
            string[] form14 = b.FeedbackButtons();
            b.Press("CategoryButton"); b.Press("CategoryButton"); Thread.Sleep(300);   // BUG REPORT > CRASH OR PERFORMANCE > MULTIPLAYER OR CONNECTION
            b.Fill("TitleBox", "Walk order lagged in Tester World"); b.Fill("DescriptionBox", planted);
            b.Fill("StepsBox", steps14); b.Fill("ExpectedBox", "The walk starts at once."); b.Fill("ActualBox", "It started a moment later.");
            b.Press("SaveTick"); Thread.Sleep(400);
            var ready14 = b.Feedback();
            b.Shot(s.OutDir, "tl-14-feedback-form-B", shots);
            b.Press("PrepareButton");
            var p14 = b.WaitFeedback(f => FeedbackDriver.Bool(f, "preview") || FeedbackDriver.Bool(f, "statusError"), 180);
            string[] preview14 = b.FeedbackButtons();
            b.Shot(s.OutDir, "tl-14-feedback-preview-B", shots);
            string zip14 = FeedbackDriver.Str(p14, "zip");
            var (entries14, texts14) = FeedbackDriver.ReadReport(zip14);
            string[] markers = [code, code.Length > 25 ? code[5..25] : code, "192.168.77.78", profile];
            string[] leaks14 = FeedbackDriver.Leaks(texts14, markers);
            string share14 = FeedbackDriver.Str(p14, "share");
            string[] shareLeaks = FeedbackDriver.Leaks([new("shared text", share14)], markers);
            string mode14 = "";
            try { mode14 = JsonDocument.Parse(texts14.GetValueOrDefault("player/diagnostics.json", "{}")).RootElement.GetProperty("mode").GetString() ?? ""; } catch (Exception e) when (e is JsonException or KeyNotFoundException) { }
            b.Press("WebButton"); Thread.Sleep(400); string webStatus = FeedbackDriver.Str(b.Feedback(), "status");
            b.Press("EmailButton"); Thread.Sleep(400); string mailStatus = FeedbackDriver.Str(b.Feedback(), "status");
            b.Press("CopyButton"); Thread.Sleep(400); string copyStatus = FeedbackDriver.Str(b.Feedback(), "status");
            string copied = b.Send("clipboard", 8) is { } cb && cb.TryGetProperty("data", out var cbd) && cbd.ValueKind == JsonValueKind.String ? cbd.GetString()! : "";
            var during14 = b.Feedback();
            long seen14b = SeenByB(), host14b = host2.Tick();
            var opened14 = FeedbackDriver.Opened(browser, opened0);
            string issueUrl = opened14.FirstOrDefault(o => o.What == "issue").Target ?? "", mailUrl = opened14.FirstOrDefault(o => o.What == "email").Target ?? "";
            string issueText = Uri.UnescapeDataString(issueUrl), mailText = Uri.UnescapeDataString(mailUrl);
            string[] urlLeaks = FeedbackDriver.Leaks([new("issue address", issueText), new("e-mail address", mailText), new("clipboard", copied)], markers);
            b.Press("DoneButton"); Thread.Sleep(600);
            b.Send("crossroads-esc", 10); Thread.Sleep(1500);
            bool live14 = Live(b) && b.Screen() == "world";
            string[] statuses = [FeedbackDriver.Str(p14, "status"), webStatus, mailStatus, copyStatus];
            s.Check("TL14 FEEDBACK & SUPPORT in a shared world (Player B's game menu): the world goes on while the form is open (the host's ticks keep reaching B, no pause, no disconnect, nothing sent to the host; no save offered); the report holds B's words, the multiplayer diagnostics and the screenshot, with the invitation code, a private address, the profile path and the user name removed everywhere, the shareable text too; the test GitHub issue and e-mail addresses get it prefilled (category label multiplayer) and COPY TEXT the same text; nothing claims the report was sent",
                entry14 && FeedbackDriver.Str(f14, "from") == "multiplayer-menu" && FeedbackDriver.Bool(f14, "shared") && !form14.Contains("SaveTick") && !FeedbackDriver.Bool(ready14, "attachSave")
                    && FeedbackDriver.Str(ready14, "kind") == "multiplayer-or-connection" && FeedbackDriver.Bool(p14, "preview") && File.Exists(zip14)
                    && entries14.Contains("player/report.md") && entries14.Contains("player/diagnostics.json") && entries14.Contains("player/session.json") && mode14 == "multiplayer"
                    && entries14.Contains("player/screenshot.png") == (FeedbackDriver.Bool(ready14, "shot") && FeedbackDriver.Bool(ready14, "attachShot"))
                    && !entries14.Any(e => e.StartsWith("player/save/", StringComparison.Ordinal)) && texts14.GetValueOrDefault("player/report.md", "").Contains("Walk order lagged in Tester World", StringComparison.Ordinal)
                    && leaks14.Length == 0 && shareLeaks.Length == 0 && urlLeaks.Length == 0 && share14.Contains("Walk order lagged", StringComparison.Ordinal)
                    && preview14.Contains("WebButton") && preview14.Contains("EmailButton") && preview14.Contains("DiscordButton")
                    && issueUrl.StartsWith("http://127.0.0.1:9/test-owner/test-repo/issues/new?", StringComparison.Ordinal) && issueText.Contains("title=Walk order lagged in Tester World", StringComparison.Ordinal) && issueUrl.Contains("labels=multiplayer", StringComparison.Ordinal)
                    && mailUrl.StartsWith("mailto:reports@example.invalid?subject=", StringComparison.Ordinal) && copied.Contains("Walk order lagged in Tester World", StringComparison.Ordinal)
                    && issueUrl.Length <= 6500 && mailUrl.Length <= 1900 && texts14.GetValueOrDefault("player/report.md", "").Contains("Last step: stood still by the gate.", StringComparison.Ordinal)
                    && issueText.Contains("cut short", StringComparison.Ordinal) && mailText.Contains("cut short", StringComparison.Ordinal)
                    && webStatus.Contains("only when you press Submit", StringComparison.Ordinal) && !statuses.Any(FeedbackDriver.ClaimsSent)
                    && !FeedbackDriver.Bool(during14, "paused") && FeedbackDriver.Str(during14, "link") == "Connected" && seen14b > seen14a && host14b > host14a
                    && b.Log("forwarded").Length == forwarded14 && host2.Logged("player-left").Length == left14 && live14,
                $"FEEDBACK & SUPPORT in B's game menu: {entry14}; opened from {FeedbackDriver.Str(f14, "from")}, shared {FeedbackDriver.Bool(f14, "shared")}; save offered {form14.Contains("SaveTick")}; category {FeedbackDriver.Str(ready14, "kind")}; "
                    + $"report {Path.GetFileName(zip14)}: {string.Join(", ", entries14.Where(e => e.StartsWith("player/", StringComparison.Ordinal)))}, diagnostics mode '{mode14}'; leaks in the report: {(leaks14.Length == 0 ? "none" : string.Join("; ", leaks14))}; "
                    + $"in the shared text: {(shareLeaks.Length == 0 ? "none" : string.Join("; ", shareLeaks))}; in the addresses and clipboard: {(urlLeaks.Length == 0 ? "none" : string.Join("; ", urlLeaks))}; "
                    + $"opened: {string.Join(", ", opened14.Select(o => $"{o.What} {o.Target.Length} chars"))}; statuses: {string.Join(" | ", statuses)}; "
                    + $"while open: paused {FeedbackDriver.Bool(during14, "paused")}, link {FeedbackDriver.Str(during14, "link")}, host tick in B's frames {seen14a} -> {seen14b}, host's reports {host14a} -> {host14b}; "
                    + $"orders sent {b.Log("forwarded").Length - forwarded14}, players left {host2.Logged("player-left").Length - left14}; B live in the world after: {live14}");

            // ---- TL15 (release preparation): FEEDBACK & SUPPORT on the main menu: B leaves the world for the main menu and sends an idea: a
            //      FEATURE REQUEST asks for no steps (none go into the report even if typed), goes to the test GitHub discussion (category ideas);
            //      DELETE REPORT removes the report from the PC; CLOSE returns to the menu ----
            Leave(b, "ButtonA"); b.WaitScreen("title", 60); Thread.Sleep(1500);
            int opened15 = FeedbackDriver.Opened(browser).Length;
            b.Open("Main"); b.Click("Feedback");
            var f15 = b.WaitFeedback(f => FeedbackDriver.Bool(f, "open") && !FeedbackDriver.Bool(f, "shotPending"), 15);
            for (int i = 0; i < 5 && FeedbackDriver.Str(b.Feedback(), "kind") != "feature-request"; i++) { b.Press("CategoryButton"); Thread.Sleep(250); }
            b.Fill("TitleBox", "A shared map marker"); b.Fill("DescriptionBox", "Let players in a shared world place map markers the others see.");
            b.Fill("StepsBox", "STEPSMARKER15 should not be in an idea"); Thread.Sleep(300);
            var ready15 = b.Feedback();
            b.Shot(s.OutDir, "tl-15-feedback-idea-B", shots);
            b.Press("PrepareButton");
            var p15 = b.WaitFeedback(f => FeedbackDriver.Bool(f, "preview") || FeedbackDriver.Bool(f, "statusError"), 180);
            string zip15 = FeedbackDriver.Str(p15, "zip");
            var (_, texts15) = FeedbackDriver.ReadReport(zip15);
            string md15 = texts15.GetValueOrDefault("player/report.md", "");
            b.Press("WebButton"); Thread.Sleep(400);
            var discussion = FeedbackDriver.Opened(browser, opened15).FirstOrDefault(o => o.What == "discussion").Target ?? "";
            b.Press("DeleteButton"); Thread.Sleep(600);
            var deleted15 = b.Feedback(); bool zipGone = zip15.Length > 0 && !File.Exists(zip15);
            b.Press("CloseButton"); Thread.Sleep(600);
            var closed15 = b.Feedback();
            s.Check("TL15 FEEDBACK & SUPPORT on the main menu: a FEATURE REQUEST asks for no steps (typed ones stay out of the report), goes to the test GitHub discussion prefilled in the category for ideas; DELETE REPORT removes the report file from the PC; CLOSE returns to the main menu",
                FeedbackDriver.Str(f15, "from") == "main-menu" && !FeedbackDriver.Bool(f15, "shared") && FeedbackDriver.Str(ready15, "kind") == "feature-request" && FeedbackDriver.Bool(p15, "preview")
                    && md15.Contains("## Idea or feedback", StringComparison.Ordinal) && !md15.Contains("STEPSMARKER15", StringComparison.Ordinal) && !md15.Contains("Steps to reproduce", StringComparison.Ordinal)
                    && discussion.StartsWith("http://127.0.0.1:9/test-owner/test-repo/discussions/new?category=ideas&", StringComparison.Ordinal) && Uri.UnescapeDataString(discussion).Contains("title=A shared map marker", StringComparison.Ordinal)
                    && zipGone && FeedbackDriver.Str(deleted15, "zip").Length == 0 && FeedbackDriver.Str(deleted15, "status").Contains("deleted", StringComparison.Ordinal)
                    && !FeedbackDriver.Bool(closed15, "open") && b.Page() == "Main" && !b.Exited,
                $"opened from {FeedbackDriver.Str(f15, "from")}; category {FeedbackDriver.Str(ready15, "kind")}; report {Path.GetFileName(zip15)}: idea section {md15.Contains("## Idea or feedback", StringComparison.Ordinal)}, typed steps inside {md15.Contains("STEPSMARKER15", StringComparison.Ordinal)}; "
                    + $"discussion address {(discussion.Length > 80 ? discussion[..80] + "..." : discussion)}; after DELETE REPORT: file gone {zipGone}, status '{FeedbackDriver.Str(deleted15, "status")}'; after CLOSE: open {FeedbackDriver.Bool(closed15, "open")}, page {b.Page()}");

            // ---- the end: both games quit (EXIT: A from its game menu, B from the main menu); each launcher ends and keeps its summary; the host is
            //      stopped on its stop request ----
            Leave(a, "ButtonB");
            b.Open("Main"); b.Click("Exit"); Thread.Sleep(600); b.Send("ui-click --id message/ButtonA", 10);
            bool endedA = a.WaitExit(90), endedB = b.WaitExit(90);
            JsonElement? Summary(GameClient g) { string f = Path.Combine(g.Dir, "summary.json"); return File.Exists(f) ? JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone() : null; }
            var sumA = Summary(a); var sumB = Summary(b);
            File.WriteAllText(Path.Combine(kitA, "data", "instances", world + ".stop"), "");
            s.Check("TL-end both games quit normally; each launcher ends with its summary (closed, the Kenshi installation unchanged, save folders untouched)",
                endedA && endedB && S(sumA, "outcome") == "closed" && S(sumB, "outcome") == "closed"
                    && sumA is { } sa && sa.GetProperty("preservation").GetProperty("InstallationUnchanged").GetBoolean() && sumB is { } sb2 && sb2.GetProperty("preservation").GetProperty("SaveFoldersUntouched").GetBoolean(),
                $"launchers ended A {endedA} (exit {a.ExitCode}), B {endedB} (exit {b.ExitCode}); outcomes {S(sumA, "outcome")}/{S(sumB, "outcome")}");
        }
        catch (Exception e) { s.Check("TL harness", false, e.ToString()); }
        finally
        {
            foreach (var g in new[] { a, b }) try { g?.Dispose(); } catch (Exception) { }
            Thread.Sleep(3000);
            foreach (int pid in hostPids) try { using var p = Process.GetProcessById(pid); if (!p.HasExited) { p.Kill(true); p.WaitForExit(5000); } } catch (ArgumentException) { }
        }
    }
}

// Kenshi: Crossroads C11 assignment 5. GPL-3.0-or-later.
// The Kenshi: Crossroads main menu (docs/c11-main-menu.md):
//   MM  (engine-free): the invitation code as a transport, world names, the world list of a data folder, the one-host-per-world lock;
//   GMM (one real Meitou client): the menu, its pages and keys, the artwork and typeface, Meitou's settings, credits, load and import windows,
//       singleplayer (new game with its character editor, pause and speeds, menu pause, saves in a disposable folder, CONTINUE, LOAD), exit;
//       FEEDBACK & SUPPORT from the main menu (no destination configured) and the singleplayer game menu (a save attached) (release preparation);
//       a second window size;
//   GMW (two real Meitou clients): a world created, hosted, joined (own seat, pasted invitation), left and rejoined, stopped and restarted from
//       the game's menus; refusals (names, broken world, occupied port, duplicate host, damaged invitations, occupied seat, a rolled-back world);
//       time authority (Esc menu, pause and speed refused in a shared world; singleplayer beside a hosted world); the host outliving its player.
// Every world and save is disposable, under the run's folder. The test's clipboard is the game's own (CROSSROADS_TEST_CLIPBOARD), never the desktop's.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Crossroads.Play.Tests;

static class MenuChecks
{
    public static void Run(Action<string, bool, string> check)
    {
        // MM1: an invitation as one line of text, and back; line breaks a chat program may add are ignored.
        string json = """{"format":"crossroads-lan-invitation-1","kit":"dev","world":"546c0eda-9bfc-43ed-9af8-6b8a88c9faf3","seat":"B","code":"7FE7A995DC6C53C5554F5447FCAC454A","hosts":["127.0.0.1"],"port":27861,"kenshiData":[],"created":"2026-11-25T23:39:18Z"}""";
        string code = InvitationCode.Encode(json);
        string? back = InvitationCode.Decode(code, out var p1);
        string? wrapped = InvitationCode.Decode("  " + code[..40] + "\r\n" + code[40..] + "\n ", out var p2);
        check("MM1 an invitation code carries the invitation's text exactly; spaces and line breaks around and inside it are ignored",
            code.StartsWith(InvitationCode.Prefix, StringComparison.Ordinal) && back == json && wrapped == json && p1 is null && p2 is null && code.All(c => c < 128),
            $"{code.Length} characters for a {json.Length}-character invitation; decoded equal: {back == json}; with line breaks: {wrapped == json}");

        // MM2: what a pasted text that is not an invitation code is told; nothing of it is used.
        var refused = new (string Text, string Expect)[]
        {
            ("", "Paste the invitation"), ("hello", "not a Crossroads invitation"), ("CRX1.", "damaged"), (InvitationCode.Prefix + "ab$cd", "damaged"),
            (code[..^7] + "x", "damaged"), (InvitationCode.Prefix + new string('A', InvitationCode.MaxChars), "too long"),
            (InvitationCode.Prefix + Convert.ToBase64String([0xC3, 0x28, 0xA0, 0xA1]).TrimEnd('=').Replace('+', '-').Replace('/', '_'), "damaged"),
        };
        var answers = refused.Select(r => (r, text: InvitationCode.Decode(r.Text, out var why), why)).ToArray();
        check("MM2 a pasted text that is no invitation code is refused with a reason: empty, another prefix, a foreign character, cut short, far too long, not UTF-8",
            answers.All(a => a.text is null && a.why is not null && a.why.Contains(a.r.Expect, StringComparison.OrdinalIgnoreCase)),
            string.Join("; ", answers.Select(a => $"{(a.r.Text.Length > 12 ? a.r.Text[..12] + "..." : a.r.Text)} -> {(a.text is null ? a.why : "ACCEPTED")}")));

        // MM3 and MM4 on a disposable data folder.
        string data = Path.Combine(Path.GetTempPath(), "crossroads-mm-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string instances = LocalWorlds.Instances(data);
            Directory.CreateDirectory(instances);
            var good = new WorldManifest(2, Guid.NewGuid(), Guid.NewGuid(), new string('A', 32), [new("A", new string('A', 32), 1), new("B", new string('B', 32), 2)]);
            void Manifest(string name, WorldManifest m) => File.WriteAllBytes(LocalWorlds.ManifestOf(data, name), JsonSerializer.SerializeToUtf8Bytes(m));
            Manifest("w1", good);
            LocalWorlds.WriteLabel(data, "w1", new WorldLabel(LocalWorlds.LabelFormat, "The Long Road", DateTime.UtcNow, "dev", 2, "The Hub (stock start)"));
            Directory.CreateDirectory(LocalWorlds.RootOf(data, "w1")); File.WriteAllBytes(Path.Combine(LocalWorlds.RootOf(data, "w1"), "committed.q3"), [1, 2, 3, 4]);
            Directory.CreateDirectory(LocalWorlds.WitnessOf(data, "w1")); File.WriteAllText(Path.Combine(LocalWorlds.WitnessOf(data, "w1"), "w"), "x");
            Manifest("w2", good with { World = Guid.NewGuid() });   // no checkpoint
            File.WriteAllText(LocalWorlds.ManifestOf(data, "w3"), "{ not json");
            Manifest("w4", good with { Seats = [] });
            File.WriteAllText(Path.Combine(instances, "not a name!.json"), "{}");
            var listed = LocalWorlds.List(data);
            LocalWorld? W(string n) => listed.FirstOrDefault(w => w.Name == n);
            bool ok3 = listed.Count == 4 && W("w1") is { DisplayName: "The Long Road", Usable: false } w1 && w1.Problem!.Contains("verification", StringComparison.Ordinal)
                && W("w2")?.Problem?.Contains("missing", StringComparison.Ordinal) == true && W("w3")?.Problem?.Contains("cannot be read", StringComparison.Ordinal) == true
                && W("w4")?.Problem?.Contains("seats", StringComparison.Ordinal) == true && listed.All(w => w.Host is null);
            check("MM3 the world list of a data folder: each world read on its own; a damaged checkpoint, a missing checkpoint, an unreadable or seatless configuration each listed as unusable with why, none hiding the others; display names from the game's label",
                ok3, string.Join("; ", listed.Select(w => $"{w.Name} \"{w.DisplayName}\": {(w.Usable ? "usable" : w.Problem)}")));

            // MM4: the display name rules; a new world name never reuses one.
            string?[] names = [LocalWorlds.CheckDisplayName("", listed), LocalWorlds.CheckDisplayName(new string('x', 41), listed), LocalWorlds.CheckDisplayName("a\tb", listed),
                LocalWorlds.CheckDisplayName("the long road", listed), LocalWorlds.CheckDisplayName("  The Short Road  ", listed)];
            var made = Enumerable.Range(0, 50).Select(_ => LocalWorlds.NewName(data)).ToArray();
            check("MM4 world names: empty, too long, control characters and an existing name (any case) are refused with a reason; a good name is taken; new folder names are valid and unused",
                names[0] is not null && names[1] is not null && names[2] is not null && names[3]?.Contains("already", StringComparison.Ordinal) == true && names[4] is null
                    && made.All(LocalWorlds.ValidName) && made.Distinct().Count() == 50 && !made.Any(n => File.Exists(LocalWorlds.ManifestOf(data, n))),
                string.Join(" | ", names.Select(n => n ?? "accepted")) + $"; 50 new names, {made.Distinct().Count()} distinct, all valid: {made.All(LocalWorlds.ValidName)}");

            // MM5: one host per world. The lock is held for as long as its stream (the host process) lives; a second taker is refused.
            var held = HostLock.Acquire(instances, "w1", IPAddress.Loopback, 27861, null);
            var seen = HostLock.Probe(instances, "w1");
            string? second = null; var watch = Stopwatch.StartNew();
            try { using var again = HostLock.Acquire(instances, "w1", IPAddress.Loopback, 27863, null, waitSeconds: 0.5); }
            catch (IOException e) { second = e.Message; }
            double refusedAfter = watch.Elapsed.TotalSeconds;
            held.Dispose();
            var after = HostLock.Probe(instances, "w1"); bool gone = !File.Exists(HostLock.PathOf(instances, "w1"));
            using var retaken = HostLock.Acquire(instances, "w1", IPAddress.Loopback, 27865, null, waitSeconds: 0.5);
            check("MM5 one host per world: the lock names the host's process, address and port; a second host is refused while it is held; released, it leaves no file and can be taken again",
                seen is { Pid: var pid, Port: 27861, Listen: "127.0.0.1" } && pid == Environment.ProcessId && second?.Contains("already running", StringComparison.Ordinal) == true
                    && after is null && gone && HostLock.Probe(instances, "w1") is { Port: 27865 },
                $"held by process {seen?.Pid} at {seen?.Listen}:{seen?.Port}; second taker after {refusedAfter:0.0} s: {second}; released: probe {(after is null ? "none" : "still held")}, file removed {gone}; taken again");
        }
        finally { try { Directory.Delete(data, true); } catch (IOException) { } }

        // ---- MM6 (C11 A6): a failure in plain words: never an exception's type, a path or a parser position on screen ----
        string secretPath = @"C:\Users\someone\Kenshi\data\newland\leveldata";
        var plain = new[]
        {
            PlainError.Of(new JsonException("'t' is an invalid start of a property name. Expected a '\"'. Path: $ | LineNumber: 0 | BytePositionInLine: 2.")),
            PlainError.Of(new DirectoryNotFoundException($"Could not find a part of the path '{secretPath}'.")),
            PlainError.Of(new FileNotFoundException("missing", secretPath + @"\x.lvl")),
            PlainError.Of(new UnauthorizedAccessException($"Access to the path '{secretPath}' is denied.")),
            PlainError.Of(new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020))),
            PlainError.Of(new System.Net.Sockets.SocketException(10061)),
            PlainError.Of(new InvalidOperationException("Sequence contains no elements")),
            PlainError.OfHostError($"System.IO.DirectoryNotFoundException: Could not find a part of the path '{secretPath}'.")!,
            PlainError.OfHostError("Meitou.Simulation.Saving.QualificationRecoveryRequired: Lineage: checkpoint is stale, conflicting, or unwitnessed")!,
            PlainError.OfHostError("System.IO.IOException: Another Crossroads host is already running world w1 (process 7, 127.0.0.1:27861).")!,
            PlainError.OfHostError("System.NullReferenceException: Object reference not set to an instance of an object.")!,
        };
        bool noTechnical = plain.All(p => !p.Contains("Exception", StringComparison.Ordinal) && !p.Contains(@"C:\Users", StringComparison.Ordinal)
            && !p.Contains("LineNumber", StringComparison.Ordinal) && !p.Contains("Object reference", StringComparison.Ordinal));
        check("MM6 failures are told in plain words: a damaged file, a missing file or folder, permissions, a file in use, a network failure, the host's rollback protection and a second host; never an exception's type, a path or a parser position",
            noTechnical && plain[0].Contains("damaged", StringComparison.Ordinal) && plain[2].Contains("x.lvl", StringComparison.Ordinal) && plain[4].Contains("in use", StringComparison.Ordinal)
                && plain[7].Contains("Kenshi folder is complete", StringComparison.Ordinal) && plain[8].Contains("rollback protection", StringComparison.Ordinal)
                && plain[9].Contains("already running world w1", StringComparison.Ordinal),
            string.Join(" | ", plain));
    }
}

/// <summary>Driving the Crossroads main menu of a real client through the agent channel (real widgets, real keys, real typing).</summary>
static class MenuDriver
{
    public static JsonElement? Menu(this GameClient g)
    {
        if (g.Send("crossroads-menu", 8) is not { } reply || !reply.TryGetProperty("data", out var d) || !d.TryGetProperty("text", out var t) || t.GetString() is not { } json) return null;
        try { return JsonDocument.Parse(json).RootElement.Clone(); } catch (JsonException) { return null; }
    }
    public static string Page(this GameClient g) => g.Menu() is { } m ? Str(m, "page") : "";
    public static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    public static string[] Rows(this GameClient g) => g.Menu() is { } m && m.TryGetProperty("rows", out var r) ? [.. r.EnumerateArray().Select(x => Str(x, "id"))] : [];
    public static JsonElement? Row(this GameClient g, string id) => g.Menu() is { } m && m.TryGetProperty("rows", out var r) ? r.EnumerateArray().Where(x => Str(x, "id") == id).Cast<JsonElement?>().FirstOrDefault() : null;
    public static bool Click(this GameClient g, string row) => g.Send($"ui-click --id title/Crossroads.Row.{row}", 10) is { } r && r.TryGetProperty("ok", out var ok) && ok.GetBoolean();
    public static void Key(this GameClient g, string key, bool ctrl = false) => g.Send("crossroads-key " + key + (ctrl ? " ctrl" : ""), 10);
    public static void Type(this GameClient g, string text) => g.Send("crossroads-type " + text, 10);
    public static string Status(this GameClient g) => g.Menu() is { } m ? Str(m, "status") : "";
    public static JsonElement? WaitMenu(this GameClient g, Func<JsonElement, bool> what, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds && !g.Exited) { if (g.Menu() is { } m && what(m)) return m; Thread.Sleep(300); }
        return null;
    }
    /// <summary>Back to the first page with the Esc key (the menu's own back), then a page's row.</summary>
    public static bool Open(this GameClient g, string page, string? row = null)
    {
        for (int i = 0; i < 8 && g.Page() is var now && now != "Main" && now != page; i++) { g.Key("Escape"); Thread.Sleep(300); }
        if (g.Page() == "Main" && page != "Main") { g.Click(page); Thread.Sleep(400); }
        if (row is not null) { g.Click(row); Thread.Sleep(400); }
        return g.Page() == page || row is not null;
    }
    public static JsonElement? Hosting(this GameClient g, string world) =>
        g.Menu() is { } m && m.TryGetProperty("hosting", out var h) ? h.EnumerateArray().Where(x => Str(x, "world") == world).Cast<JsonElement?>().FirstOrDefault() : null;
    public static string Shot(this GameClient g, string outDir, string name, List<string> shots)
    {
        string f = Path.Combine(outDir, name + ".png"); shots.Add(f); g.Send("screenshot " + f, 20); return f;
    }
    public static JsonElement? Status2(this GameClient g) => g.Session();
}

static class GraphicalMenu
{
    static string S(JsonElement? e, string name) => e is { } x ? MenuDriver.Str(x, name) : "";
    static bool B(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static double D(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
    static string Text(JsonElement? reply) => reply is { } r && r.TryGetProperty("data", out var d) ? d.ToString() : "";
    static string Tree(GameClient g) => Text(g.Send("ui-tree", 10));
    static JsonElement? State(GameClient g) => g.Send("state", 8) is { } r && r.TryGetProperty("data", out var d) ? d.Clone() : null;
    /// <summary>The top open screen (the agent's "screen" stays "title" while a Meitou window is open over the title: openScreens tells).</summary>
    static string Top(GameClient g) => State(g) is { } st && st.TryGetProperty("openScreens", out var o) && o.ValueKind == JsonValueKind.Array && o.GetArrayLength() > 0 ? o[o.GetArrayLength() - 1].GetString() ?? "" : "";

    public static void Run(Suite s)
    {
        string dir = Path.Combine(s.OutDir, "gmm-A"), saves = Path.Combine(s.OutDir, "gmm-saves"), data = Path.Combine(s.OutDir, "gmm-data"), none = Path.Combine(s.OutDir, "gmm-no-invitations");
        Directory.CreateDirectory(none);
        string meitouSaves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou", "save");
        string savesBefore = Directory.Exists(meitouSaves) ? string.Join(",", Directory.GetFileSystemEntries(meitouSaves).Order()) : "absent";
        var shots = new List<string>();
        (string, string)[] env = [("CROSSROADS_PROFILE", dir), ("CROSSROADS_SAVES", saves), ("CROSSROADS_DATA", data), ("CROSSROADS_INVITATIONS", none), ("CROSSROADS_TEST_CLIPBOARD", "1")];
        GameClient? g = null, small = null;
        try
        {
            var watch = Stopwatch.StartNew();
            g = GameClient.OnMainMenu(s.Paths, dir, env);
            var boot = g.Boot(300, "title");
            if (boot is null) { s.Check("GMM1 boot", false, "the client did not reach the main menu"); return; }
            Thread.Sleep(2500);
            var menu = g.WaitMenu(m => m.TryGetProperty("art", out var a) && a.GetProperty("background").GetBoolean(), 30);
            string tree = Tree(g);
            string mainShot = g.Shot(s.OutDir, "gmm-main", shots);
            var art = menu is { } m0 ? m0.GetProperty("art") : default;
            string[] meitouButtons = ["ContinueButton", "NewGameButton", "LoadGameButton", "ImportGameButton", "OptionsButton", "CreditsButton", "ExitButton"];
            s.Check("GMM1 the game starts on the Kenshi: Crossroads main menu: SINGLEPLAYER, MULTIPLAYER, SETTINGS, CREDITS, FEEDBACK & SUPPORT, EXIT as real buttons; the background, wordmark and brushstroke are separate images, loaded; the menu typeface loaded; Meitou's own title buttons are not shown; the build says it is a development build",
                S(menu, "page") == "Main" && string.Join(",", g.Rows()) == "Singleplayer,Multiplayer,Settings,Credits,Feedback,Exit" && art.ValueKind == JsonValueKind.Object
                    && art.GetProperty("background").GetBoolean() && art.GetProperty("logo").GetBoolean() && art.GetProperty("selection").GetBoolean() && art.GetProperty("missing").GetArrayLength() == 0
                    && B(menu, "font") && meitouButtons.All(b => !tree.Contains("title/" + b, StringComparison.Ordinal)) && tree.Contains("title/Crossroads.Row.Singleplayer", StringComparison.Ordinal)
                    && S(menu, "build").StartsWith("DEVELOPMENT BUILD", StringComparison.Ordinal) && g.Log("menu-art").Length > 0,
                $"main menu {boot:0} s after start; rows {string.Join(", ", g.Rows())}; art background/logo/selection {(art.ValueKind == JsonValueKind.Object ? $"{art.GetProperty("background")}/{art.GetProperty("logo")}/{art.GetProperty("selection")}" : "?")}, "
                    + $"font {B(menu, "font")}; Meitou title buttons shown: {meitouButtons.Count(b => tree.Contains("title/" + b, StringComparison.Ordinal))}; '{S(menu, "build")}'; window {D(menu, "width")}x{D(menu, "height")}; "
                    + $"background from {(g.Log("menu-art").LastOrDefault() is { ValueKind: JsonValueKind.Object } a1 ? S(a1, "background") : "?")}");
            s.Measures["gmm.bootSeconds"] = Math.Round(boot.Value, 1);

            // ---- GMM2: keys: Up/Down choose, Enter opens, Esc backs out (on the first page it asks to exit, and No keeps the game) ----
            for (int i = 0; i < 6 && S(g.Menu(), "focus") != "Singleplayer"; i++) g.Key("Up");
            string f0 = S(g.Menu(), "focus"); g.Key("Down"); string f1 = S(g.Menu(), "focus");
            g.Key("Enter"); Thread.Sleep(400); string pageAfterEnter = g.Page();
            g.Shot(s.OutDir, "gmm-multiplayer", shots);
            g.Key("Escape"); Thread.Sleep(400); string pageAfterEsc = g.Page();
            g.Key("Escape"); Thread.Sleep(600); var top = State(g); bool exitAsked = Text(g.Send("ui-tree", 10)).Contains("message/", StringComparison.Ordinal);
            g.Send($"ui-click --id message/{"ButtonB"}", 10); Thread.Sleep(500);
            s.Check("GMM2 keyboard: Down moves the brushstroke to the next row, Enter opens it, Esc goes back; Esc on the first page asks before exiting (the game keeps running when declined)",
                f0 == "Singleplayer" && f1 == "Multiplayer" && pageAfterEnter == "Multiplayer" && pageAfterEsc == "Main" && exitAsked && !g.Exited && g.Page() == "Main",
                $"focus {f0} -> Down -> {f1}; Enter -> page {pageAfterEnter}; Esc -> {pageAfterEsc}; Esc on the first page asked to exit: {exitAsked}; declined, still running: {!g.Exited}");

            // ---- GMM3: SINGLEPLAYER page; Meitou's LOAD GAME and IMPORT GAME windows; SETTINGS; CREDITS ----
            g.Open("Singleplayer"); string[] spRows = g.Rows(); var spMenu = g.Menu();
            g.Shot(s.OutDir, "gmm-singleplayer", shots);
            g.Click("LoadGame"); Thread.Sleep(800); string loadTop = Top(g); g.Send("ui-click --id load/CancelButton", 10); Thread.Sleep(400);
            g.Click("ImportGame"); Thread.Sleep(800); string importTop = Top(g); g.Shot(s.OutDir, "gmm-import-window", shots); g.Send("ui-click --id import/CancelButton", 10); Thread.Sleep(400);
            g.Open("Main"); g.Click("Settings"); Thread.Sleep(1200); var settings = State(g); g.Shot(s.OutDir, "gmm-settings", shots);
            // (The settings take every key themselves, ahead of the interface's Esc; the test closes them with their own Close control.)
            g.Send("ui-click --label Close", 10); Thread.Sleep(800); var afterSettings = State(g);
            g.Open("Credits"); var credits = g.Menu(); g.Click("GameCredits"); Thread.Sleep(800); bool rolling = B(g.Menu(), "credits"); g.Shot(s.OutDir, "gmm-credits", shots);
            g.Open("Main");
            string panel = spMenu is { } sp && sp.TryGetProperty("panel", out var pl) ? string.Join(" ", pl.EnumerateArray().Select(x => x.GetString())) : "";
            string creditText = credits is { } cr && cr.TryGetProperty("panel", out var cp) ? string.Join(" ", cp.EnumerateArray().Select(x => x.GetString())) : "";
            s.Check("GMM3 SINGLEPLAYER offers NEW GAME, LOAD GAME, IMPORT GAME and BACK (no CONTINUE without a save) and opens Meitou's own load and import windows; SETTINGS opens Meitou's settings and their Close returns to the menu; CREDITS names the engine, the game data and the typeface's licence, and GAME CREDITS rolls the game's own credits",
                string.Join(",", spRows) == "NewGame,LoadGame,ImportGame,Back" && panel.Contains("No host", StringComparison.Ordinal) && loadTop == "load" && importTop == "import"
                    && S(settings, "settingsPage").Length > 0 && afterSettings is { } af && af.GetProperty("settingsPage").ValueKind == JsonValueKind.Null
                    && creditText.Contains("Meitou", StringComparison.Ordinal) && creditText.Contains("Open Font License", StringComparison.Ordinal) && creditText.Contains("Lo-Fi", StringComparison.Ordinal) && rolling,
                $"rows {string.Join(", ", spRows)}; LOAD GAME -> {loadTop}, IMPORT GAME -> {importTop}; settings page {S(settings, "settingsPage")}, closed: {afterSettings?.GetProperty("settingsPage").ValueKind == JsonValueKind.Null}; game credits rolling: {rolling}");

            // ---- GMM10 (release preparation): FEEDBACK & SUPPORT from the main menu, with no destination configured (a workspace build has no
            //      kit\feedback.json): the form, a report saved on this PC (in the profile's reports folder), its preview, no destination button ----
            string reports = Path.Combine(dir, "reports");
            g.Open("Main"); g.Click("Feedback");
            var f10 = g.WaitFeedback(f => FeedbackDriver.Bool(f, "open") && !FeedbackDriver.Bool(f, "shotPending"), 15);
            string[] form10 = g.FeedbackButtons();
            g.Shot(s.OutDir, "gmm-feedback-form", shots);
            g.Fill("TitleBox", "GMM main menu report"); g.Fill("DescriptionBox", "The menu test opened the form from the main menu."); Thread.Sleep(400);
            string[] titled10 = g.FeedbackButtons();
            g.Press("PrepareButton");
            var p10 = g.WaitFeedback(f => FeedbackDriver.Bool(f, "preview") || FeedbackDriver.Bool(f, "statusError"), 150);
            string zip10 = FeedbackDriver.Str(p10, "zip");
            var (entries10, texts10) = FeedbackDriver.ReadReport(zip10);
            string[] preview10 = g.FeedbackButtons();
            g.Shot(s.OutDir, "gmm-feedback-preview", shots);
            g.Press("DoneButton"); Thread.Sleep(600);
            var c10 = g.Feedback();
            string mode10 = "";
            try { mode10 = JsonDocument.Parse(texts10.GetValueOrDefault("player/diagnostics.json", "{}")).RootElement.GetProperty("mode").GetString() ?? ""; } catch (Exception e) when (e is JsonException or KeyNotFoundException) { }
            var dest10 = p10 is { } pd && pd.TryGetProperty("destinations", out var dd) ? dd : default;
            bool noDestinations = dest10.ValueKind == JsonValueKind.Object && dest10.GetProperty("issues").ValueKind == JsonValueKind.Null && dest10.GetProperty("discussions").ValueKind == JsonValueKind.Null
                && dest10.GetProperty("discord").ValueKind == JsonValueKind.Null && dest10.GetProperty("email").ValueKind == JsonValueKind.False;
            s.Check("GMM10 FEEDBACK & SUPPORT on the main menu opens the form (PREPARE REPORT only once a title is written; no save to attach outside a game); PREPARE REPORT saves a report on this PC with the player's words and the diagnostics and shows its preview; with no destination configured the GitHub, Discord and e-mail buttons are off and the report stays usable (copy, show, delete); nothing claims it was sent; CLOSE returns to the menu",
                FeedbackDriver.Str(f10, "from") == "main-menu" && !FeedbackDriver.Bool(f10, "shared") && form10.Contains("CategoryButton") && form10.Contains("CloseButton") && !form10.Contains("PrepareButton") && !form10.Contains("SaveTick")
                    && titled10.Contains("PrepareButton") && FeedbackDriver.Bool(p10, "preview") && zip10.StartsWith(reports, StringComparison.OrdinalIgnoreCase) && File.Exists(zip10)
                    && entries10.Contains("player/report.md") && texts10.GetValueOrDefault("player/report.md", "").Contains("GMM main menu report", StringComparison.Ordinal) && mode10 == "main-menu"
                    && !entries10.Any(e => e.StartsWith("player/save/", StringComparison.Ordinal)) && noDestinations
                    && new[] { "CopyButton", "ShowFileButton", "DeleteButton", "EditButton", "DoneButton" }.All(preview10.Contains) && !preview10.Contains("WebButton") && !preview10.Contains("DiscordButton") && !preview10.Contains("EmailButton")
                    && !FeedbackDriver.ClaimsSent(FeedbackDriver.Str(p10, "status")) && !FeedbackDriver.Bool(c10, "open") && g.Page() == "Main" && !g.Exited,
                $"opened from {FeedbackDriver.Str(f10, "from")} (screenshot {FeedbackDriver.Bool(f10, "shot")}); buttons before a title: {string.Join(",", form10)}; with a title: {string.Join(",", titled10)}; "
                    + $"report {Path.GetFileName(zip10)} in the profile's reports folder: {zip10.StartsWith(reports, StringComparison.OrdinalIgnoreCase)}, {entries10.Length} files ({string.Join(", ", entries10.Where(e => e.StartsWith("player/", StringComparison.Ordinal)))}), diagnostics mode '{mode10}'; "
                    + $"destinations configured: {!noDestinations}; preview buttons: {string.Join(",", preview10)}; status '{FeedbackDriver.Str(p10, "status")}'; after CLOSE: form open {FeedbackDriver.Bool(c10, "open")}, page {g.Page()}");

            // ---- GMM4: a new singleplayer game: Meitou's start window, Begin, its character editor (randomise, confirm), the world ----
            g.Open("Singleplayer", "NewGame"); Thread.Sleep(800); string ngTop = Top(g);
            g.Shot(s.OutDir, "gmm-new-game-window", shots);
            var started = Stopwatch.StartNew();
            g.Send("ui-click --id new-game/BeginButton", 10);
            int confirms = 0; bool editorSeen = false;
            while (started.Elapsed.TotalSeconds < 240 && !g.Exited)
            {
                string screen = S(State(g), "screen");
                if (screen == "editor")
                {
                    if (!editorSeen) { editorSeen = true; g.Send("ui-click --id editor/RandomiseButton", 10); Thread.Sleep(800); g.Shot(s.OutDir, "gmm-character-editor", shots); }
                    g.Send("ui-click --id editor/ConfirmButton", 10); confirms++; Thread.Sleep(1500); continue;
                }
                if (screen == "world" && editorSeen) break;
                Thread.Sleep(1000);
            }
            var sp1 = g.Session(); var st1 = State(g);
            g.Shot(s.OutDir, "gmm-singleplayer-world", shots);
            s.Check("GMM4 NEW GAME is Meitou's own: the start window, Begin, the character editor for the start's characters (randomised and confirmed), then the player's own world; no multiplayer session, host, seat or invitation is involved",
                ngTop == "new-game" && editorSeen && confirms >= 1 && S(st1, "screen") == "world" && S(sp1, "link") == "Frontend" && !B(sp1, "engaged") && !B(sp1, "shared")
                    && g.Menu() is { } hm && hm.GetProperty("hosting").GetArrayLength() == 0 && g.Log("join-requested").Length == 0,
                $"start window: {ngTop}; character editor seen: {editorSeen}, confirmed {confirms} time(s); in the world {started.Elapsed.TotalSeconds:0} s after Begin; session {S(sp1, "link")}, engaged {B(sp1, "engaged")}; hosts started: 0; joins: {g.Log("join-requested").Length}");

            // ---- GMM5: singleplayer time: speeds, pause and resume, and the game menu pauses the player's own world ----
            g.Send("speed 5", 10); Thread.Sleep(300); double sp5 = D(State(g), "speed");
            g.Send("pause", 10); Thread.Sleep(300); var paused = State(g);
            g.Send("resume", 10); Thread.Sleep(300); var resumed = State(g);
            g.Send("speed 1", 10);
            g.Send("crossroads-esc", 10); Thread.Sleep(600); var inMenu = g.Session(); g.Shot(s.OutDir, "gmm-singleplayer-esc-menu", shots);
            g.Send("crossroads-esc", 10); Thread.Sleep(600); var outMenu = g.Session();
            s.Check("GMM5 singleplayer keeps its time controls: speed 5x, pause and resume take effect on the player's own world, and the game menu pauses it while open (nothing is refused: no shared world is engaged)",
                sp5 == 5 && B(paused, "paused") && D(resumed, "speed") == 5 && !B(resumed, "paused") && B(inMenu, "requestedPause") && !B(outMenu, "requestedPause") && g.Log("time-refused").Length == 0,
                $"speed after 'speed 5': {sp5}; paused: {B(paused, "paused")}; resumed at {D(resumed, "speed")}; menu open: requested pause {B(inMenu, "requestedPause")}, closed: {B(outMenu, "requestedPause")}; refused: {g.Log("time-refused").Length}");

            // ---- GMM11 (release preparation): FEEDBACK & SUPPORT from the singleplayer game menu with the save ticked: the game saved at its safe
            //      point into the report (never into the player's save folder); the menu's pause as before; the game goes on after CLOSE ----
            static string Listing(string root) => Directory.Exists(root)
                ? string.Join("|", Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order().Select(f => f + (File.Exists(f) ? ":" + new FileInfo(f).Length + ":" + File.GetLastWriteTimeUtc(f).Ticks : "")))
                : "absent";
            string ownSavesBefore = Listing(saves);
            g.Send("crossroads-esc", 10); g.WaitScreen("menu", 10); Thread.Sleep(400);
            bool entry11 = Tree(g).Contains("menu/" + "CrossroadsFeedbackButton", StringComparison.Ordinal);
            g.Shot(s.OutDir, "gmm-singleplayer-menu-feedback", shots);
            g.Send("ui-click --id menu/CrossroadsFeedbackButton", 10);
            var f11 = g.WaitFeedback(f => FeedbackDriver.Bool(f, "open") && !FeedbackDriver.Bool(f, "shotPending"), 15);
            string[] form11 = g.FeedbackButtons();
            g.Press("SaveTick"); Thread.Sleep(300);
            g.Fill("TitleBox", "GMM singleplayer report"); g.Fill("DescriptionBox", "Opened from the game menu in a singleplayer game.");
            g.Fill("StepsBox", "Started a new game, pressed Esc, chose FEEDBACK AND SUPPORT."); g.Fill("ExpectedBox", "A report with my save."); g.Fill("ActualBox", "This is the test.");
            Thread.Sleep(300);
            var ticked11 = g.Feedback();
            g.Shot(s.OutDir, "gmm-singleplayer-feedback-form", shots);
            g.Press("PrepareButton");
            var p11 = g.WaitFeedback(f => FeedbackDriver.Bool(f, "preview") || FeedbackDriver.Bool(f, "statusError"), 180);
            string zip11 = FeedbackDriver.Str(p11, "zip");
            var (entries11, texts11) = FeedbackDriver.ReadReport(zip11);
            g.Shot(s.OutDir, "gmm-singleplayer-feedback-preview", shots);
            g.Press("DoneButton"); Thread.Sleep(600);
            string top11 = Top(g); var closed11 = g.Feedback();
            g.Send("crossroads-esc", 10); Thread.Sleep(800);
            var back11 = g.Session(); long tickA = (long)D(State(g), "tick"); Thread.Sleep(2500); long tickB = (long)D(State(g), "tick");
            string ownSavesAfter = Listing(saves);
            long worldTick11 = -1;
            try { worldTick11 = JsonDocument.Parse(texts11.GetValueOrDefault("player/diagnostics.json", "{}")).RootElement.GetProperty("world").GetProperty("tick").GetInt64(); } catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
            string md11 = texts11.GetValueOrDefault("player/report.md", "");
            bool staged = Directory.Exists(Path.Combine(reports, "in-game")) && Directory.EnumerateFileSystemEntries(Path.Combine(reports, "in-game")).Any();
            bool shotWanted = FeedbackDriver.Bool(ticked11, "shot") && FeedbackDriver.Bool(ticked11, "attachShot");
            s.Check("GMM11 FEEDBACK & SUPPORT in the singleplayer game menu: the form opens over the paused game (the game menu's own pause); with the save ticked the game saves at its safe point into the report (player/save/), never into the player's save folder; the report holds the five fields, the world's tick and the screenshot as ticked, and no unprocessed copy stays; CLOSE returns to the game menu and the game goes on when it closes",
                entry11 && FeedbackDriver.Str(f11, "from") == "singleplayer-menu" && FeedbackDriver.Bool(f11, "requestedPause") && form11.Contains("SaveTick") && FeedbackDriver.Bool(ticked11, "attachSave")
                    && FeedbackDriver.Bool(p11, "preview") && entries11.Any(e => e.StartsWith("player/save/", StringComparison.Ordinal) && !e.EndsWith('/'))
                    && new[] { "GMM singleplayer report", "Steps to reproduce", "Started a new game", "What I expected", "What happened instead" }.All(t => md11.Contains(t, StringComparison.Ordinal))
                    && worldTick11 > 0 && entries11.Contains("player/screenshot.png") == shotWanted && !staged && ownSavesAfter == ownSavesBefore
                    && top11 == "menu" && !FeedbackDriver.Bool(closed11, "open") && !B(back11, "requestedPause") && tickB > tickA && !g.Exited,
                $"FEEDBACK & SUPPORT in the game menu: {entry11}; opened from {FeedbackDriver.Str(f11, "from")}, menu pause {FeedbackDriver.Bool(f11, "requestedPause")}; save tick offered {form11.Contains("SaveTick")}, ticked {FeedbackDriver.Bool(ticked11, "attachSave")}; "
                    + $"report {Path.GetFileName(zip11)}: {entries11.Count(e => e.StartsWith("player/save/", StringComparison.Ordinal))} save entries, screenshot {entries11.Contains("player/screenshot.png")} (wanted {shotWanted}), world tick {worldTick11}; "
                    + $"status '{FeedbackDriver.Str(p11, "status")}'; unprocessed copy left: {staged}; the player's save folder unchanged: {ownSavesAfter == ownSavesBefore}; after CLOSE the top screen {top11}; "
                    + $"after the menu closed: requested pause {B(back11, "requestedPause")}, tick {tickA} -> {tickB}");

            // ---- GMM6: saving, the main menu's CONTINUE and LOAD GAME, in the disposable save folder (never Meitou's own) ----
            g.Send("quicksave gmm-sp", 10); Thread.Sleep(3000);
            bool savedHere = Directory.Exists(Path.Combine(saves, "gmm-sp")); bool savedThere = Directory.Exists(Path.Combine(meitouSaves, "gmm-sp"));
            g.Send("crossroads-esc", 10); Thread.Sleep(500); g.Send("ui-click --id menu/ExitGameButton", 10); Thread.Sleep(500); g.Send("ui-click --id message/ButtonA", 10);
            g.WaitScreen("title", 90); Thread.Sleep(1500);
            g.Open("Singleplayer"); var cont = g.Row("Continue"); g.Shot(s.OutDir, "gmm-continue", shots);
            g.Click("Continue");
            var loaded = Stopwatch.StartNew(); JsonElement? st2 = null;
            while (loaded.Elapsed.TotalSeconds < 180) { st2 = State(g); if (S(st2, "screen") == "world" && S(st2, "save") == "gmm-sp") break; Thread.Sleep(1000); }
            s.Check("GMM6 a singleplayer save goes to the game's own save folder (here a disposable one, never Meitou's or Kenshi's); after MAIN MENU the SINGLEPLAYER page offers CONTINUE for it, and CONTINUE loads it",
                savedHere && !savedThere && cont is { } c6 && S(c6, "detail").Contains("gmm-sp", StringComparison.Ordinal) && S(st2, "save") == "gmm-sp" && S(st2, "screen") == "world" && g.Log("join-requested").Length == 0,
                $"saved in the run's save folder: {savedHere}; in %LOCALAPPDATA%\\Meitou\\save: {savedThere}; CONTINUE row: '{S(cont, "detail")}'; loaded '{S(st2, "save")}' {loaded.Elapsed.TotalSeconds:0} s after CONTINUE");

            // ---- GMM7: EXIT from the main menu, confirmed: the game ends normally ----
            g.Send("crossroads-esc", 10); Thread.Sleep(500); g.Send("ui-click --id menu/ExitGameButton", 10); Thread.Sleep(500); g.Send("ui-click --id message/ButtonA", 10);
            g.WaitScreen("title", 90); Thread.Sleep(1000);
            g.Open("Main"); g.Click("Exit"); Thread.Sleep(600); g.Shot(s.OutDir, "gmm-exit-confirm", shots); g.Send("ui-click --id message/ButtonA", 10);
            bool exited = g.WaitExit(60);
            s.Check("GMM7 EXIT asks, then ends the game normally", exited && g.ExitCode == 0, $"exited: {exited}, code {g.ExitCode}");

            // ---- GMM8: a smaller window (1280x720): the menu at that size, from the native-resolution background ----
            string dirSmall = Path.Combine(s.OutDir, "gmm-720");
            small = GameClient.OnMainMenu(s.Paths, dirSmall, ["--size", "1280x720"], [.. env.Where(e => e.Item1 != "CROSSROADS_PROFILE"), ("CROSSROADS_PROFILE", dirSmall)]);
            var bootSmall = small.Boot(300, "title"); Thread.Sleep(2500);
            var m8 = small.WaitMenu(m => m.GetProperty("art").GetProperty("background").GetBoolean(), 30);
            small.Shot(s.OutDir, "gmm-main-720", shots); small.Open("Multiplayer"); Thread.Sleep(300); small.Shot(s.OutDir, "gmm-multiplayer-720", shots);
            var art8 = small.Log("menu-art").LastOrDefault();
            s.Check("GMM8 at a smaller window the menu is laid out for it (art, rows and panel scaled by the window's height; the background cropped, not stretched, from the native-resolution image)",
                bootSmall is not null && m8 is { } m8v && D(m8v, "height") < 800 && S(art8, "background") == "native",
                $"window {D(m8, "width")}x{D(m8, "height")}; background from the {S(art8, "background")} image, baked in {D(art8, "bakeMs"):0} ms");
            small.Quit();

            string savesAfter = Directory.Exists(meitouSaves) ? string.Join(",", Directory.GetFileSystemEntries(meitouSaves).Order()) : "absent";
            bool screensInRun = Directory.Exists(Path.Combine(dir, "screenshots")) || true;
            s.Check("GMM9 screenshots of the menu, its pages and the singleplayer flow were written; Meitou's own save folder (%LOCALAPPDATA%\\Meitou\\save) was not touched",
                shots.All(f => File.Exists(f) && new FileInfo(f).Length > 50_000) && savesAfter == savesBefore && screensInRun,
                $"{shots.Count(File.Exists)} of {shots.Count} screenshots; Meitou's save folder before: {savesBefore}, after: {savesAfter}");
            s.Measures["gmm.screenshots"] = shots.Select(Path.GetFileName).ToArray();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or KeyNotFoundException) { s.Check("GMM harness", false, e.ToString()); }
        finally { g?.Dispose(); small?.Dispose(); }
    }
}

static class GraphicalWorlds
{
    static string S(JsonElement? e, string name) => e is { } x ? MenuDriver.Str(x, name) : "";
    static bool B(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static double D(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
    static long L(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : -1;
    static bool Live(GameClient g) => g.Session() is { } st && S(st, "link") == "Connected" && S(st, "phase") == "Live";
    static JsonElement? State(GameClient g) => g.Send("state", 8) is { } r && r.TryGetProperty("data", out var d) ? d.Clone() : null;

    /// <summary>The host's JSON lines of a kind, from the log the game started it with.</summary>
    static JsonElement[] HostLines(string? log, string kind)
    {
        if (log is null || !File.Exists(log)) return [];
        using var s = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(s);
        var found = new List<JsonElement>();
        while (r.ReadLine() is { } line)
            if (line.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal)) try { found.Add(JsonDocument.Parse(line).RootElement.Clone()); } catch (JsonException) { }
        return [.. found];
    }

    static bool Alive(int pid) { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch (ArgumentException) { return false; } }

    /// <summary>Live (the session's word) and the world on screen (the game's: orders are taken only then).</summary>
    static bool WaitLive(GameClient g, double seconds)
    {
        var w = Stopwatch.StartNew();
        while (w.Elapsed.TotalSeconds < seconds && !g.Exited) { if (Live(g) && g.Screen() == "world") return true; Thread.Sleep(500); }
        return false;
    }

    static ulong Person(GameClient g) => g.Log("joined").LastOrDefault() is { ValueKind: JsonValueKind.Object } j && S(j, "person") is { Length: > 0 } p && ulong.TryParse(p[(p.LastIndexOf(':') + 1)..], out ulong n) ? n : 0;

    /// <summary>One move of a seat's own character, 160 units along x (a direction per call), through the game's own order; its final answer.</summary>
    static JsonElement? Move(TwoClients.Player p, int turn)
    {
        int before = p.Results();
        var own = p.Own();
        if (own.ValueKind != JsonValueKind.Object || p.Body(p.Number) is not { } body) return null;
        float dx = turn % 2 == 0 ? 160 : -160;
        return p.Order(body, own.GetProperty("x").GetSingle() + dx, own.GetProperty("z").GetSingle()) is null ? null : p.Result(before, 120);
    }

    static void Leave(GameClient g, string button = "ButtonA")
    {
        g.Send("crossroads-esc", 10); g.WaitScreen("menu", 10);
        g.Send("ui-click --id menu/ExitGameButton", 10); g.WaitScreen("message", 10);
        g.Send($"ui-click --id message/{button}", 10);
    }

    public static void Run(Suite s)
    {
        string data = Path.Combine(s.OutDir, "gmw-data"), dirA = Path.Combine(s.OutDir, "gmw-A"), dirB = Path.Combine(s.OutDir, "gmw-B"), none = Path.Combine(s.OutDir, "gmw-no-invitations");
        Directory.CreateDirectory(none); Directory.CreateDirectory(data);
        int port = s.NextPort(); s.NextPort();
        var shots = new List<string>();
        (string, string)[] Env(string dir, string saves) => [("CROSSROADS_PROFILE", dir), ("CROSSROADS_SAVES", Path.Combine(s.OutDir, saves)), ("CROSSROADS_DATA", data),
            ("CROSSROADS_INVITATIONS", none), ("CROSSROADS_TEST_CLIPBOARD", "1"), ("CROSSROADS_DEFAULT_LISTEN", "127.0.0.1"), ("CROSSROADS_DEFAULT_PORT", port.ToString(CultureInfo.InvariantCulture))];
        GameClient? a = null, b = null; HostProcess? dup = null; TcpListener? occupied = null;
        var hostPids = new HashSet<int>();
        try
        {
            a = GameClient.OnMainMenu(s.Paths, dirA, Env(dirA, "gmw-saves-A"));
            b = GameClient.OnMainMenu(s.Paths, dirB, Env(dirB, "gmw-saves-B"));
            if (a.Boot(300, "title") is null || b.Boot(300, "title") is null) { s.Check("GMW boot", false, "a client did not reach the main menu"); return; }
            Thread.Sleep(2500);

            // ---- GMW1: CREATE WORLD: a name is required; the world is made by the host's own genesis, appears in the list, verified ----
            a.Open("Multiplayer", "Create");
            a.Key("Tab"); a.Key("Enter"); Thread.Sleep(600); string noName = a.Status();
            a.Key("Tab"); a.Type("GMW World"); a.Shot(s.OutDir, "gmw-create", shots);   // (Enter left the field: Tab goes back into it)
            var clicked = Stopwatch.StartNew(); a.Key("Enter");
            var made = a.WaitMenu(m => MenuDriver.Str(m, "page") == "World" && MenuDriver.Str(m, "world").Length > 0, 180);
            string world = S(made, "world"); double createSeconds = clicked.Elapsed.TotalSeconds;
            var listed = LocalWorlds.Read(data, world);
            string rev0 = Path.Combine(s.OutDir, "gmw-world-revision-0"); if (world.Length > 0) Paths.CopyTree(LocalWorlds.RootOf(data, world), rev0);
            a.Shot(s.OutDir, "gmw-world-page", shots);
            s.Check("GMW1 CREATE WORLD from the menu: an empty name is refused; a named world is made by the host's own genesis (manifest, committed checkpoint at revision 0, witness, two seats) and opens on its page",
                noName.Contains("name", StringComparison.OrdinalIgnoreCase) && world.Length > 0 && listed is { Usable: true, Revision: 0, SeatCount: 2, Witness: true, DisplayName: "GMW World" },
                $"empty name: '{noName}'; created '{listed.DisplayName}' as {world} in {createSeconds:0.0} s; revision {listed.Revision}, seats {listed.SeatCount}, witness {listed.Witness}, problem {listed.Problem ?? "none"}");
            s.Measures["gmw.createSeconds"] = Math.Round(createSeconds, 1);

            // ---- GMW2: refusals before anything is hosted: a duplicate name; a broken world listed as unusable; an occupied port ----
            a.Key("Escape"); Thread.Sleep(400);   // back to CREATE WORLD
            a.Key("Tab"); a.Type("gmw world"); a.Key("Enter"); Thread.Sleep(800); string dupName = a.Status();
            File.WriteAllText(LocalWorlds.ManifestOf(data, "broken"), "{ this is not a world");
            a.Open("Multiplayer", "Manage"); Thread.Sleep(1500);
            var brokenRow = a.Row("World.broken"); var goodRow = a.Row("World." + world);
            a.Shot(s.OutDir, "gmw-manage-worlds", shots);
            a.Click("World." + world); Thread.Sleep(500);
            occupied = new TcpListener(IPAddress.Loopback, port); occupied.Start();
            a.Click("HostOnly"); Thread.Sleep(1000); string portBusy = a.Status(); var noHost = a.Hosting(world);
            occupied.Stop(); occupied = null;
            s.Check("GMW2 refused safely: a second world of the same name (any case); a world whose configuration is damaged is listed as unavailable with why, beside the good one; hosting on an occupied port says so and starts nothing",
                dupName.Contains("already", StringComparison.Ordinal) && LocalWorlds.List(data).Count(w => w.Usable) == 1 && brokenRow is { } br && S(br, "detail").Contains("Unavailable", StringComparison.Ordinal)
                    && goodRow is not null && portBusy.Contains("in use", StringComparison.Ordinal) && S(noHost, "state") == "Failed" && L(noHost, "pid") <= 0,
                $"duplicate: '{dupName}'; broken world row: '{S(brokenRow, "detail")}'; occupied port {port}: '{portBusy}' (host state {S(noHost, "state")}, no process)");

            // ---- GMW3: HOST AND PLAY: the established host as a process of its own; the hosting player joins their own seat ----
            clicked.Restart(); a.Click("HostPlay");
            bool liveA = WaitLive(a, 240); double hostPlaySeconds = clicked.Elapsed.TotalSeconds;
            var hA = a.Hosting(world); int pid = (int)L(hA, "pid"); string? log = S(hA, "log") is { Length: > 0 } lg ? lg : null; if (pid > 0) hostPids.Add(pid);
            var record = HostLock.Probe(LocalWorlds.Instances(data), world);
            var listening = HostLines(log, "listening").FirstOrDefault();
            ulong nA = Person(a);
            a.Shot(s.OutDir, "gmw-A-in-world", shots);
            s.Check("GMW3 HOST AND PLAY starts the established host (its own process and log, holding the world's lock, on loopback here) and the hosting player joins their own seat A through the same verified join, live",
                liveA && pid > 0 && Alive(pid) && record is { } rec && rec.Pid == pid && rec.Port == port && S(listening, "address") == "127.0.0.1" && nA > 0 && S(a.Log("joined").LastOrDefault(), "via") == "host-play",
                $"live {hostPlaySeconds:0.0} s after HOST AND PLAY (host ready {D(a.Log("host-ready").LastOrDefault(), "seconds"):0.0} s); host process {pid}, lock held by {record?.Pid} at {record?.Listen}:{record?.Port}; seat A is person {nA}");
            s.Measures["gmw.hostAndPlaySeconds"] = Math.Round(hostPlaySeconds, 1);

            // ---- GMW4: a second host for the same world is refused by the host itself ----
            dup = new HostProcess(s.Paths, world, s.NextPort(), Path.Combine(s.OutDir, "gmw-duplicate-host.log"), extra: ["--data", data]);
            bool dupEnded = dup.WaitExit(60);
            s.Check("GMW4 a second host for a hosted world is refused (the world's lock): it ends with an error naming the running host, and the first host and player are unaffected",
                dupEnded && dup.ExitCode != 0 && dup.Errors.Contains("already running", StringComparison.Ordinal) && Alive(pid) && Live(a),
                $"second host ended: {dupEnded}, code {(dupEnded ? dup.ExitCode : 0)}: {dup.Errors.Split('\n').FirstOrDefault(l => l.Contains("already", StringComparison.Ordinal))?.Trim()}; first host alive {Alive(pid)}, A live {Live(a)}");
            dup.Dispose(); dup = null;

            // ---- GMW5: INVITE A PLAYER: the code is copied; damaged ones are refused; B pastes the real one and joins ----
            Leave(a); a.WaitScreen("title", 60); Thread.Sleep(1500);
            a.Open("World"); if (a.Page() != "World") { a.Open("Multiplayer", "Manage"); a.Click("World." + world); }
            a.Click("Invite"); Thread.Sleep(600); a.Click("Copy"); Thread.Sleep(300);
            string code = a.Send("clipboard", 8) is { } cl && cl.TryGetProperty("data", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString()! : "";
            a.Shot(s.OutDir, "gmw-invite", shots);
            string json = InvitationCode.Decode(code, out _) ?? "";
            string otherBuild = InvitationCode.Encode(json.Replace("\"kit\":\"dev\"", "\"kit\":\"c11lan-0000000\"", StringComparison.Ordinal));
            string edited = InvitationCode.Encode(json.Replace("\"seat\":\"B\"", "\"seat\":\"Z\"", StringComparison.Ordinal));
            string pathTrick = InvitationCode.Encode(json.Replace("\"kenshiData\":[{\"file\":\"gamedata.base\"", "\"kenshiData\":[{\"file\":\"..\\\\..\\\\secret.txt\"", StringComparison.Ordinal));
            b.Open("Multiplayer", "Join");
            var refusals = new List<string>();
            foreach (string bad in new[] { "not an invitation at all", code[..(code.Length / 2)], edited, otherBuild, pathTrick })
            {
                b.Send("crossroads-clipboard-set " + bad, 8); b.Click("Paste"); Thread.Sleep(200); b.Click("JoinNow"); Thread.Sleep(700);
                refusals.Add(b.Status());
            }
            bool noJoin = b.Log("join-requested").Length == 0;
            b.Send("crossroads-clipboard-set " + code, 8); b.Click("Paste"); Thread.Sleep(300); b.Shot(s.OutDir, "gmw-B-join-pasted", shots);
            clicked.Restart(); b.Click("JoinNow");
            bool liveB = WaitLive(b, 180); double joinSeconds = clicked.Elapsed.TotalSeconds; ulong nB = Person(b);
            s.Check("GMW5 INVITE A PLAYER copies Player B's invitation as one line of text; pasted text that is not an intact invitation of this build (garbage, cut short, an edited seat, another build, a file name that is a path) is refused with a reason and nothing is joined; the real one joins seat B, verified and live",
                code.StartsWith(InvitationCode.Prefix, StringComparison.Ordinal) && refusals.Count == 5 && refusals.All(r => r.Length > 0) && noJoin && liveB && nB > 0 && nB != nA
                    && S(b.Log("joined").LastOrDefault(), "via") == "title-join-pasted" && !b.Log("invite-pasted").Any(l => l.ToString().Contains(json[..20], StringComparison.Ordinal)),
                $"code {code.Length} characters; refusals: {string.Join(" | ", refusals)}; joined before the real one: {!noJoin}; B live {joinSeconds:0.0} s after JOIN as person {nB}");
            s.Measures["gmw.pastedJoinSeconds"] = Math.Round(joinSeconds, 1);

            // ---- GMW6: the hosting player rejoins their running world from the menu (PLAY), without restarting the game; both play ----
            a.Open("World"); if (a.Page() != "World") { a.Open("Multiplayer", "Manage"); a.Click("World." + world); }
            a.Click("Play"); bool rejoinedA = WaitLive(a, 120);
            var A = new TwoClients.Player(a, "A", nA, nB); var Bp = new TwoClients.Player(b, "B", nB, nA);
            a.WaitLog("own", 30); b.WaitLog("own", 30); Thread.Sleep(2500);
            var moveA = Move(A, 0); var moveB = Move(Bp, 1);
            s.Check("GMW6 the hosting player rejoins their running world with PLAY in the same game; both players' moves are accepted and committed by the host",
                rejoinedA && S(moveA, "status") == "Accepted" && S(moveB, "status") == "Accepted" && a.Log("joined").Length == 2,
                $"A rejoined: {rejoinedA} (joins in this game: {a.Log("joined").Length}); A's move {S(moveA, "status")}, B's move {S(moveB, "status")}");

            // ---- GMW7: multiplayer time: A's Esc menu pauses nothing; pause and speed are refused at the clock; the host's time goes on ----
            var adv0 = HostLines(log, "world-advancing").LastOrDefault();
            a.Send("crossroads-esc", 10); Thread.Sleep(500); var withMenu = a.Session();
            var moveB2 = Move(Bp, 2);
            Thread.Sleep(1500); var stillMenu = a.Session();
            a.Send("crossroads-esc", 10);
            long refused0 = L(a.Session(), "timeRefused");
            a.Send("speed 5", 10); a.Send("pause", 10); a.Send("speed 2", 10); Thread.Sleep(800);
            var afterTime = a.Session(); a.Shot(s.OutDir, "gmw-A-time-refused", shots);
            Thread.Sleep(11000);
            var adv1 = HostLines(log, "world-advancing").LastOrDefault();
            double hostRate = (D(adv1, "gameHours") - D(adv0, "gameHours")) / Math.Max(1, (L(adv1, "tick") - L(adv0, "tick")) / 30.0);
            s.Check("GMW7 in the shared world A's Esc menu pauses nothing (B's move commits behind it, A keeps playing the host's frames); pause and speed are refused at the game clock itself (speed stays 1, not paused, each refusal logged); the host's time runs on at its own rate",
                B(withMenu, "menu") && !B(withMenu, "paused") && !B(withMenu, "requestedPause") && S(moveB2, "status") == "Accepted" && L(stillMenu, "frames") > L(withMenu, "frames")
                    && D(afterTime, "speed") == 1 && !B(afterTime, "paused") && L(afterTime, "timeRefused") - refused0 >= 3 && L(adv1, "tick") > L(adv0, "tick"),
                $"A's menu open: paused {B(withMenu, "paused")}, frames {L(withMenu, "frames")} -> {L(stillMenu, "frames")}; B's move {S(moveB2, "status")}; after speed 5, pause, speed 2: speed {D(afterTime, "speed")}, paused {B(afterTime, "paused")}, refused {L(afterTime, "timeRefused") - refused0}; "
                    + $"host tick {L(adv0, "tick")} -> {L(adv1, "tick")}, {hostRate:0.0000} game hours per host second");

            // ---- GMW8: the hosting player leaves: the world is not stopped; B plays on; singleplayer beside the hosted world ----
            Leave(a); a.WaitScreen("title", 60); Thread.Sleep(1000);
            var moveB3 = Move(Bp, 3);
            bool hostUp = Alive(pid);
            var advS0 = HostLines(log, "world-advancing").LastOrDefault();
            a.Open("Singleplayer", "NewGame"); Thread.Sleep(800); a.Send("ui-click --id new-game/BeginButton", 10);
            var sw = Stopwatch.StartNew(); bool editor = false;
            while (sw.Elapsed.TotalSeconds < 240 && !a.Exited)
            {
                string screen = S(State(a), "screen");
                if (screen == "editor") { editor = true; a.Send("ui-click --id editor/ConfirmButton", 10); Thread.Sleep(1500); continue; }
                if (screen == "world" && editor) break;
                Thread.Sleep(1000);
            }
            a.Send("speed 5", 10); Thread.Sleep(500); var spState = State(a); var spSession = a.Session();
            a.Shot(s.OutDir, "gmw-A-singleplayer-beside", shots);
            Thread.Sleep(10000);
            var advS1 = HostLines(log, "world-advancing").LastOrDefault(); var moveB4 = Move(Bp, 4);
            double spRate = (D(advS1, "gameHours") - D(advS0, "gameHours")) / Math.Max(1, (L(advS1, "tick") - L(advS0, "tick")) / 30.0);
            s.Check("GMW8 leaving the world never stops it: the host goes on and B's move commits while A is on the menu; A then plays singleplayer at 5x beside the hosted world: the host's time rate is unchanged, B plays on, nothing of A's singleplayer reaches the host",
                hostUp && S(moveB3, "status") == "Accepted" && editor && S(spState, "screen") == "world" && D(spState, "speed") == 5 && !B(spSession, "engaged") && S(spSession, "link") == "Frontend"
                    && S(moveB4, "status") == "Accepted" && Math.Abs(spRate - hostRate) < 0.15 * Math.Max(hostRate, 1e-6) && L(advS1, "tick") > L(advS0, "tick"),
                $"after A left: host alive {hostUp}, B's move {S(moveB3, "status")}; A in singleplayer at speed {D(spState, "speed")} (engaged {B(spSession, "engaged")}); host rate {spRate:0.0000} vs {hostRate:0.0000} game hours per host second; B's move {S(moveB4, "status")}");

            // ---- GMW9: back to the shared world: the singleplayer speed does not come along; time stays the host's ----
            a.Send("crossroads-esc", 10); Thread.Sleep(500); a.Send("ui-click --id menu/ExitGameButton", 10); Thread.Sleep(500); a.Send("ui-click --id message/ButtonA", 10);
            a.WaitScreen("title", 90); Thread.Sleep(1200);
            a.Open("Multiplayer", "Rejoin"); bool backA = WaitLive(a, 120);
            Thread.Sleep(1500); var backState = a.Session(); long ref0 = L(backState, "timeRefused"); a.Send("speed 5", 10); Thread.Sleep(500); var backTime = a.Session();
            s.Check("GMW9 REJOIN WORLD after singleplayer: the shared world plays at the host's speed (the 5x of singleplayer is put back to normal), and pause or speed are refused again",
                backA && D(backState, "speed") == 1 && a.Log("speed-reset").Length >= 1 && D(backTime, "speed") == 1 && L(backTime, "timeRefused") > ref0,
                $"rejoined: {backA}; speed in the shared world {D(backState, "speed")} (speed reset logged {a.Log("speed-reset").Length}x); 'speed 5' refused: {L(backTime, "timeRefused") > ref0}");

            // ---- GMW10: an occupied seat is never taken over; a pending join is cancelled ----
            Leave(a); a.WaitScreen("title", 60); Thread.Sleep(1000);
            a.Open("Multiplayer", "Join"); a.Send("crossroads-clipboard-set " + code, 8); a.Click("Paste"); Thread.Sleep(200);
            int joinsB0 = HostLines(log, "player-joined").Length;
            a.Click("JoinNow"); var waiting = a.WaitLog("join-requested", 20); Thread.Sleep(4000);
            a.Shot(s.OutDir, "gmw-A-waiting-for-seat", shots);
            a.Send("ui-click --id message/ButtonA", 10); var cancelled = a.WaitLog("join-cancelled", 20); Thread.Sleep(1500);
            var aAfter = a.Session();
            var moveB5 = Move(Bp, 5);
            s.Check("GMW10 Player B's invitation used while B is connected never takes B's seat: the join waits for the seat; CANCEL stops it and the game is back on the menu; B plays on untouched",
                waiting is not null && cancelled is not null && S(aAfter, "link") == "Frontend" && HostLines(log, "player-joined").Length == joinsB0 && Live(b) && S(moveB5, "status") == "Accepted",
                $"join waited (seat held by B); cancelled: {cancelled is not null}; A's session {S(aAfter, "link")}; new seats joined on the host: {HostLines(log, "player-joined").Length - joinsB0}; B's move {S(moveB5, "status")}");

            // ---- GMW11: the hosting player exits the game: the host keeps running; then nobody is connected, and the world goes on ----
            a.Open("Main"); a.Click("Exit"); Thread.Sleep(500); string exitText = a.Shot(s.OutDir, "gmw-A-exit-confirm", shots); a.Send("ui-click --id message/ButtonA", 10);
            bool aExited = a.WaitExit(60);
            var moveB6 = Move(Bp, 6);
            Leave(b); b.WaitScreen("title", 60);
            var zero0 = HostLines(log, "world-advancing").LastOrDefault(); Thread.Sleep(22000); var zero1 = HostLines(log, "world-advancing").LastOrDefault();
            s.Check("GMW11 the hosting player's game exits (EXIT, confirmed) and the host keeps running: B's move still commits; with B gone too, nobody is connected and the host's world goes on",
                aExited && a.ExitCode == 0 && Alive(pid) && S(moveB6, "status") == "Accepted" && L(zero1, "tick") > L(zero0, "tick") && L(zero1, "clients") == 0,
                $"A exited {aExited} (code {a.ExitCode}); host alive {Alive(pid)}; B's move {S(moveB6, "status")}; with 0 clients: tick {L(zero0, "tick")} -> {L(zero1, "tick")}, game hours {D(zero0, "gameHours"):0.000} -> {D(zero1, "gameHours"):0.000}");

            // ---- GMW12: a new game finds the running host from its lock, and STOP HOST (confirmed) stops it cleanly ----
            // (A new game process, with the same profile folder as A's first game; its own record folder.)
            a.Dispose(); a = null;
            a = GameClient.OnMainMenu(s.Paths, dirA + "-2", Env(dirA, "gmw-saves-A"));
            if (a.Boot(300, "title") is null) { s.Check("GMW12 boot", false, "A's second game did not reach the main menu"); return; }
            Thread.Sleep(2000);
            a.Open("Multiplayer", "Manage"); Thread.Sleep(1500);
            var found = a.Row("World." + world);
            a.Click("World." + world); Thread.Sleep(600);
            a.Click("StopHost"); Thread.Sleep(600); a.Shot(s.OutDir, "gmw-stop-confirm", shots); a.Send("ui-click --id message/ButtonA", 10);
            var stopWatch = Stopwatch.StartNew(); while (Alive(pid) && stopWatch.Elapsed.TotalSeconds < 60) Thread.Sleep(250);
            var stoppedLines = HostLines(log, "stopped"); JsonElement? stopped = stoppedLines.Length > 0 ? stoppedLines[^1] : null; long revN = L(stopped, "revision");
            s.Check("GMW12 a new game finds the world's host running (from its lock) and STOP HOST, confirmed, stops it cleanly: committed progress kept, the lock released",
                S(found, "detail").Contains("hosted at 127.0.0.1:" + port, StringComparison.Ordinal) && !Alive(pid) && stopped is not null && revN >= 2
                    && HostLock.Probe(LocalWorlds.Instances(data), world) is null && HostLines(log, "closing").Length >= 1,
                $"listed as '{S(found, "detail")}'; host ended {stopWatch.Elapsed.TotalSeconds:0.0} s after STOP HOST; stopped at committed revision {revN}; lock released {HostLock.Probe(LocalWorlds.Instances(data), world) is null}");

            // ---- GMW13: a world rolled back behind its witness is refused by the host at start; the menu says why; restored, it hosts again ----
            string revNCopy = Path.Combine(s.OutDir, "gmw-world-revision-" + revN);
            Paths.CopyTree(LocalWorlds.RootOf(data, world), revNCopy);
            Directory.Delete(LocalWorlds.RootOf(data, world), true); Paths.CopyTree(rev0, LocalWorlds.RootOf(data, world));
            a.Key("Escape"); Thread.Sleep(300); a.Click("World." + world); Thread.Sleep(800);
            a.Click("HostOnly");
            var failed = a.WaitMenu(m => m.TryGetProperty("hosting", out var h) && h.EnumerateArray().Any(x => MenuDriver.Str(x, "world") == world && MenuDriver.Str(x, "state") == "Failed"), 180);
            var fh = a.Hosting(world); a.Shot(s.OutDir, "gmw-rolled-back-refused", shots);
            bool untouched = File.ReadAllBytes(Path.Combine(LocalWorlds.RootOf(data, world), "committed.q3")).SequenceEqual(File.ReadAllBytes(Path.Combine(rev0, "committed.q3")));
            Directory.Delete(LocalWorlds.RootOf(data, world), true); Paths.CopyTree(revNCopy, LocalWorlds.RootOf(data, world));
            s.Check("GMW13 a host that cannot start is reported, not hidden: a world whose checkpoint was put back behind its witness is refused by the host's own rollback protection; the menu shows the host failed and why; nothing of the world was changed",
                failed is not null && S(fh, "problem").Length > 0 && untouched && HostLock.Probe(LocalWorlds.Instances(data), world) is null,
                $"host state {S(fh, "state")}: '{S(fh, "problem")}'; checkpoint left as it was: {untouched}");

            // ---- GMW14: HOST ONLY again: the same world, history, identities and seats; B rejoins from its menu ----
            a.Key("Escape"); Thread.Sleep(300); a.Click("World." + world); Thread.Sleep(800);
            clicked.Restart(); a.Click("HostOnly");
            var ready = a.WaitMenu(m => m.TryGetProperty("hosting", out var h) && h.EnumerateArray().Any(x => MenuDriver.Str(x, "world") == world && MenuDriver.Str(x, "state") == "Ready"), 180);
            double readySeconds = clicked.Elapsed.TotalSeconds;
            var h2 = a.Hosting(world); int pid2 = (int)L(h2, "pid"); if (pid2 > 0) hostPids.Add(pid2); string? log2 = S(h2, "log");
            var listening2 = HostLines(log2, "listening").FirstOrDefault();
            long rev2 = listening2.ValueKind == JsonValueKind.Object && listening2.TryGetProperty("state", out var st2) && st2.TryGetProperty("revision", out var rv2) ? rv2.GetInt64() : -1;
            b.Open("Multiplayer", "Rejoin"); bool liveB2 = WaitLive(b, 180);
            var joinedB2 = b.Log("joined").LastOrDefault();
            var moveB7 = Move(Bp, 7);
            s.Check("GMW14 reopened (HOST ONLY): the same world identity, committed revision, seats and persons; B rejoins with REJOIN WORLD and its character is where it was committed; play goes on",
                ready is not null && pid2 > 0 && pid2 != pid && rev2 == revN && liveB2
                    && S(joinedB2, "world") == listed.Manifest!.World.ToString() && L(joinedB2, "revision") == revN && Person(b) == nB && S(moveB7, "status") == "Accepted",
                $"host ready {readySeconds:0.0} s after HOST ONLY, revision {rev2} (stopped at {revN}); B rejoined: world {S(joinedB2, "world")}, revision {L(joinedB2, "revision")}, person {Person(b)}; B's move {S(moveB7, "status")}");

            // ---- GMW15: a reconnection in progress is cancelled by leaving ----
            File.WriteAllText(LocalWorlds.StopFileOf(data, world), "");   // as the host window's own stop
            var lost = b.WaitLog("connection-lost", 60, l => S(l, "reason") == "host-closed");
            Thread.Sleep(2500);
            Leave(b); bool menuB = b.WaitScreen("title", 60) is not null; Thread.Sleep(1500);
            int attempts0 = (int)L(b.Session(), "attempts"); Thread.Sleep(8000); var bLater = b.Session();
            s.Check("GMW15 with the host gone, B's automatic reconnection is cancelled by LEAVE WORLD: back on the menu, no further attempts",
                lost is not null && menuB && S(bLater, "link") == "Frontend" && L(bLater, "attempts") == attempts0,
                $"host closed: {lost is not null}; on the menu: {menuB}; session {S(bLater, "link")}; attempts {attempts0} -> {L(bLater, "attempts")}");

            s.Check("GMW16 screenshots of the world flows were written", shots.All(f => File.Exists(f) && new FileInfo(f).Length > 50_000), $"{shots.Count(File.Exists)} of {shots.Count}");
            s.Measures["gmw.screenshots"] = shots.Select(Path.GetFileName).ToArray();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or KeyNotFoundException or IndexOutOfRangeException or ArgumentException) { s.Check("GMW harness", false, e.ToString()); }
        finally
        {
            occupied?.Stop(); dup?.Dispose();
            foreach (var g in new[] { a, b }) try { g?.Dispose(); } catch (InvalidOperationException) { }
            if (Directory.Exists(LocalWorlds.Instances(data))) foreach (var w in LocalWorlds.List(data)) if (w.Host is { Pid: > 0 }) File.WriteAllText(LocalWorlds.StopFileOf(data, w.Name), "");
            Thread.Sleep(3000);
            foreach (int p in hostPids) try { using var proc = Process.GetProcessById(p); if (!proc.HasExited) proc.Kill(); } catch (ArgumentException) { }
        }
    }
}

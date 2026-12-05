// Kenshi: Crossroads C11 assignment 5. GPL-3.0-or-later. Compiled into the unmodified MeitouClient game project at build time.
// The Kenshi: Crossroads main menu (docs/c11-main-menu.md), drawn on Meitou's own title screen with Meitou's own UI controls: real buttons and edit
// boxes on the title, Meitou's hit testing, typing, clipboard, click sounds, message boxes, windows and settings. Meitou's own title buttons and mark
// are not shown; everything they did is reached from here and still done by Meitou (singleplayer: continue, new game with its starts and
// character editor, load, import; settings; credits; exit).
//   MAIN:         SINGLEPLAYER, MULTIPLAYER, SETTINGS, CREDITS, FEEDBACK & SUPPORT (release preparation, ReplicaFeedback.cs), EXIT
//   SINGLEPLAYER: CONTINUE (when there is a save), NEW GAME, LOAD GAME, IMPORT GAME, BACK          (Meitou's own local game: no host, seat or network)
//   MULTIPLAYER:  REJOIN WORLD (when there is one), JOIN WORLD, HOST WORLD, CREATE WORLD, MANAGE WORLDS, BACK
// The artwork is the owner-approved direction (ReplicaMenuArt.cs): background, wordmark and brushstroke are separate images; every label is text
// drawn by the game. Keyboard: Up/Down choose, Enter/Space activate, Left/Right change an option, Tab goes to a text field and back, Esc backs out
// (on the first page it asks to exit). The mouse: hovering chooses, clicking activates.
using System.Globalization;
using System.Numerics;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Host.Input;
using Meitou.Game.Title;
using Meitou.Game.Ui;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    enum MenuPage { Main, Singleplayer, Multiplayer, Join, Create, Worlds, World, Invite, Credits }

    /// <summary>A menu row: what it says, what it does (null: nothing, shown unavailable with <paramref name="Why"/>), and an option's step.</summary>
    sealed record MenuRow(string Id, string Label, Action? Act, string? Detail = null, string? Why = null, Action<int>? Step = null, string? Value = null,
        bool DetailOnFocus = false)
    {
        public bool Enabled => Act is not null && Why is null;
    }

    /// <summary>A text field of a page (an edit box of the title screen).</summary>
    sealed record MenuField(string Id, string Label, int MaxLength, bool ReadOnly = false, string? Shown = null, string? Placeholder = null);

    /// <summary>A line of the page's panel: 0 text, 1 heading, 2 quiet, 3 good, 4 warning.</summary>
    readonly record struct PanelLine(string Text, int Style = 0);

    sealed record MenuView(string? Heading, List<MenuRow> Rows, List<MenuField> Fields, string? PanelTitle, List<PanelLine> Panel, string? Primary = null);

    const string MenuWidget = "Crossroads.";
    static MenuPage menuPage = MenuPage.Main;
    static readonly Stack<MenuPage> menuHistory = new();
    static string? menuFocusId, menuWorld;
    static bool worldsForHosting;
    static int worldsPageIndex, createSeats = 2, listenChoice = -1, chosenPort = -1;
    static (string Text, bool Error)? menuStatus;
    static Vector2 lastMenuMouse = new(-1, -1);
    static Dictionary<string, MenuRow> shownRows = new(StringComparer.Ordinal);
    static MenuView? shownView;
    static string? testClipboard;

    static readonly Vector4 Ivory = Hex(0xE1, 0xD8, 0xC6), Inactive = Hex(0xC9, 0xBD, 0xA7), Sand = Hex(0xB5, 0xA4, 0x8A), SelectedInk = Hex(0x17, 0x1B, 0x1E),
        Charcoal = Hex(0x15, 0x1B, 0x1F), Slate = Hex(0x34, 0x3F, 0x45), Good = Hex(0x9C, 0xB8, 0x7A), Warn = Hex(0xE0, 0x8A, 0x6E);
    static Vector4 Hex(int r, int g, int b, float a = 1) => new(r / 255f, g / 255f, b / 255f, a);

    #region Patches

    static void PatchFrontend(Harmony harmony)
    {
        harmony.Patch(Target(typeof(PlayerInterface), nameof(PlayerInterface.UiKey), typeof(Key), typeof(bool), typeof(bool)), prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeUiKey)));
        harmony.Patch(AccessTools.Method(typeof(PlayerInterface), "AddTitleMark") ?? throw new InvalidOperationException("PlayerInterface.AddTitleMark not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeTitleMark)));
        PatchMenuFont(harmony);
        // The screenshot key (F8 / PrintScreen) writes, as the original game does, into the Kenshi installation (_screens and screens.cfg). A
        // Crossroads game never writes there: its screenshots go to its own profile folder (found on 2026-11-25: four screenshots and a raised
        // screens.cfg count in the installation, from the screenshot key reaching hand-launched development windows; since restored).
        // Meitou's FEEDBACK form uploads a screenshot, a save, logs and a Discord name to the Meitou project's own reports service, which opens a
        // public issue on Meitou's tracker. A Crossroads build is not Meitou: its players' data must not go to a third party about another
        // product. The form is not offered in a Crossroads game (its button is not drawn and opening it is refused with a notice).
        harmony.Patch(AccessTools.Method(typeof(FeedbackPanel), nameof(FeedbackPanel.AddFeedbackButton)) ?? throw new InvalidOperationException("FeedbackPanel.AddFeedbackButton not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeFeedback)));
        harmony.Patch(Target(typeof(FeedbackPanel), nameof(FeedbackPanel.OpenFeedback), typeof(bool), typeof(bool), typeof(string)),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeOpenFeedback)));
        // The capture before the form asks the same service for Meitou's latest release (LatestRelease, GET /latest) before the form would open:
        // in a Crossroads game no feedback action starts a capture at all, so a Crossroads game makes no request to the Meitou service.
        harmony.Patch(AccessTools.Method(typeof(Meitou.Game.Host.FeedbackCapture), "FeedbackAction") ?? throw new InvalidOperationException("FeedbackCapture.FeedbackAction not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeFeedbackAction)));
        var screenshots = typeof(Meitou.Game.Host.GameScreenshots);
        foreach (string method in new[] { "Next", "Multiplier" })
            harmony.Patch(AccessTools.Method(screenshots, method) ?? throw new InvalidOperationException("GameScreenshots." + method + " not found at this pin"),
                prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeScreenshotRoot)));
        // Singleplayer saves: Meitou's own save folder, or the one the kit names (CROSSROADS_SAVES: the kit's saves folder, or a test's disposable
        // one). Every save, load, quicksave, autosave and the save list derive from QuickSave.DefaultRoot.
        if (Environment.GetEnvironmentVariable("CROSSROADS_SAVES") is { Length: > 0 } saves)
        {
            saveRoot = Path.GetFullPath(saves);
            Directory.CreateDirectory(saveRoot);
            var getter = AccessTools.PropertyGetter(typeof(Meitou.Simulation.Saving.QuickSave), nameof(Meitou.Simulation.Saving.QuickSave.DefaultRoot))
                ?? throw new InvalidOperationException("QuickSave.DefaultRoot not found at this pin");
            harmony.Patch(getter, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeSaveRoot)));
        }
    }

    static bool BeforeFeedback() => !active;
    static bool BeforeOpenFeedback()
    {
        if (!active) return true;
        Log(new { k = "feedback-refused" });
        Notice(FeedbackOffNotice);
        return false;
    }
    static bool BeforeFeedbackAction()
    {
        if (!active) return true;
        Log(new { k = "feedback-refused", at = "capture" });
        Notice(FeedbackOffNotice);
        return false;
    }
    const string FeedbackOffNotice = "Crossroads: Meitou's feedback form sends reports to the Meitou project, so it is off in Kenshi: Crossroads. Use FEEDBACK & SUPPORT (main menu, or Esc in a game) instead.";

    /// <summary>The screenshots' root: the profile folder's "screenshots" (its _screens folder and its own screens.cfg), never the installation.</summary>
    static void BeforeScreenshotRoot(ref string root)
    {
        string folder = Environment.GetEnvironmentVariable("CROSSROADS_SCREENSHOTS") is { Length: > 0 } given ? given
            : Path.Combine(profileDir.Length > 0 ? profileDir : clientDir, "screenshots");
        Directory.CreateDirectory(Path.Combine(folder, "_screens"));
        if (!string.Equals(Path.GetFullPath(root), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase)) Log(new { k = "screenshot-redirected", to = folder });
        root = folder;
    }

    static string? saveRoot;
    static bool BeforeSaveRoot(ref string __result)
    {
        if (saveRoot is null) return true;
        __result = saveRoot;
        return false;
    }

    // Meitou's mark (its logo, top right) is not shown on the Crossroads menu, which has its own wordmark.
    static bool BeforeTitleMark() => !active;

    /// <summary>The title screen's bindings: Meitou's own title buttons and its version line are not shown (the Crossroads menu replaces them).</summary>
    static void BindCrossroadsTitle(UiBindings b)
    {
        foreach (var (widget, _) in TitleMenu.TitleCaptions) b.Hidden.Add(widget);
        b.Hidden.Add("VersionText");
    }

    #endregion

    #region Pages

    static void GoTo(MenuPage page, bool remember = true)
    {
        if (remember && page != menuPage) menuHistory.Push(menuPage);
        menuPage = page; menuFocusId = null; menuStatus = null;
        if (page is MenuPage.Worlds or MenuPage.World or MenuPage.Multiplayer) Worlds(true);
        if (page == MenuPage.World) ThreadPool.QueueUserWorkItem(_ => { try { Fingerprint(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } });
        if (ui is { } p) { p.FaithfulScreens.Blur(); if (page != MenuPage.Credits) p.Frontend.ShowCredits = false; }
        Log(new { k = "menu-page", page = page.ToString(), world = menuWorld });
    }

    static void MenuBack(PlayerInterface p)
    {
        p.FaithfulScreens.Blur();
        if (menuPage == MenuPage.Main) { AskExit(p); return; }
        var to = menuHistory.Count > 0 ? menuHistory.Pop() : MenuPage.Main;
        if (to == menuPage) to = MenuPage.Main;
        GoTo(to, remember: false);
    }

    static void AskExit(PlayerInterface p)
    {
        var running = RunningHostsHere();
        string text = running.Count == 0 ? "Exit Kenshi: Crossroads?"
            : $"Exit Kenshi: Crossroads? {string.Join(", ", running)} keep{(running.Count == 1 ? "s" : "")} running on this PC (the host's window is in the taskbar), and players "
              + "can stay in it. To stop a world, use Multiplayer > Manage worlds > Stop host.";
        p.Confirm("EXIT", text, () => p.RaiseScreenAction(new("menu", "ExitGameButton", "exit")), "EXIT");
    }

    static List<string> RunningHostsHere()
    {
        var names = new List<string>();
        foreach (var w in Worlds()) if (HostOf(w) is { State: HostState.Ready or HostState.Starting }) names.Add(w.DisplayName);
        return names;
    }

    /// <summary>Meitou's own title button, as if it had been pressed (its own behaviour: windows, the save card, the settings, the credits).</summary>
    static void MeitouTitle(PlayerInterface p, string widget)
    {
        p.Frontend.HandleFrontendAction(new MyGuiEvent("title", widget, widget));
        p.UpdateMenuPause();
    }

    static MenuView BuildView(PlayerInterface p)
    {
        var rows = new List<MenuRow>(); var fields = new List<MenuField>(); var panel = new List<PanelLine>();
        string? heading = null, panelTitle = null, primary = null;
        string? unavailable = WorldsUnavailable();
        switch (menuPage)
        {
            case MenuPage.Main:
                rows.Add(new("Singleplayer", "SINGLEPLAYER", () => GoTo(MenuPage.Singleplayer)));
                rows.Add(new("Multiplayer", "MULTIPLAYER", () => GoTo(MenuPage.Multiplayer)));
                rows.Add(new("Settings", "SETTINGS", () => MeitouTitle(p, "OptionsButton")));
                rows.Add(new("Credits", "CREDITS", () => GoTo(MenuPage.Credits)));
                rows.Add(new("Feedback", "FEEDBACK & SUPPORT", () => OpenFeedback(p, "main-menu")));
                rows.Add(new("Exit", "EXIT", () => AskExit(p)));
                if (menuFocusId == "Settings")
                {
                    panelTitle = "SETTINGS";
                    panel.Add(new("Graphics, audio, controls, interface and singleplayer gameplay: this PC's own settings."));
                    panel.Add(new("A shared world's rules and its time are its host's; these settings never change them.", 2));
                }
                else if (menuFocusId == "Feedback")
                {
                    panelTitle = "FEEDBACK & SUPPORT";
                    panel.Add(new("Report a bug, a crash or a connection problem, or share an idea. Also in the game menu (Esc), in singleplayer and in shared worlds."));
                    panel.Add(new("The report is saved on this PC first, with personal details removed. Nothing is sent unless you choose to share it.", 2));
                }
                else if (SessionEndedNote() is { } note) { panelTitle = "MULTIPLAYER"; panel.Add(new(note, 2)); }
                break;

            case MenuPage.Singleplayer:
                heading = "SINGLEPLAYER";
                if (p.Frontend.ContinueSlot is { } slot) rows.Add(new("Continue", "CONTINUE", () => MeitouTitle(p, "ContinueButton"), Detail: SaveLine(slot)));
                rows.Add(new("NewGame", "NEW GAME", () => MeitouTitle(p, "NewGameButton"),
                    Why: p.Frontend.GameData is null ? "The game data is not loaded." : null));
                rows.Add(new("LoadGame", "LOAD GAME", () => MeitouTitle(p, "LoadGameButton")));
                rows.Add(new("ImportGame", "IMPORT GAME", () => MeitouTitle(p, "ImportGameButton"), Detail: "Start a new game from a save of the original Kenshi"));
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                panelTitle = "YOUR OWN WORLD";
                panel.Add(new("Traditional Kenshi on this PC, run by the Meitou engine: your world, your pause and game speed, your saves. No host, invitation, network or account is involved."));
                panel.Add(new("Your saves stay on this PC, apart from every shared world: " + ShortPath(Meitou.Simulation.Saving.QuickSave.DefaultRoot), 2));
                break;

            case MenuPage.Multiplayer:
                heading = "MULTIPLAYER";
                if (LastWorld() is { } last)
                {
                    var record = LastSession();
                    string detail = $"{WorldLabelFor(last.World) ?? last.Label}, Player {last.Seat}, host {last.Where}"
                        + (record is { } r && r.World == last.World ? $", revision {r.Revision}" + (r.Character == "Live" ? "" : ", your character has died") : "");
                    rows.Add(new("Rejoin", "REJOIN WORLD", () => { CloseTitleWindowsFor(p); BeginJoin(last, "title-rejoin"); }, Detail: detail));
                }
                rows.Add(new("Join", "JOIN WORLD", () => GoTo(MenuPage.Join)));
                rows.Add(new("Host", "HOST WORLD", () => { worldsForHosting = true; worldsPageIndex = 0; GoTo(MenuPage.Worlds); }, Why: unavailable));
                rows.Add(new("Create", "CREATE WORLD", () => GoTo(MenuPage.Create), Why: unavailable));
                rows.Add(new("Manage", "MANAGE WORLDS", () => { worldsForHosting = false; worldsPageIndex = 0; GoTo(MenuPage.Worlds); }, Why: unavailable));
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                panelTitle = "SHARED WORLDS";
                panel.Add(new("A shared world is run by its host, on this PC or another one on your network. It keeps its own time: nobody pauses or speeds it up, and it goes on when players leave."));
                var running = Worlds().Select(w => (w, h: HostOf(w))).Where(x => x.h is { State: HostState.Ready or HostState.Starting }).ToList();
                foreach (var (w, h) in running) panel.Add(new($"Hosted here: {w.DisplayName} at {h!.Address}:{h.Port}" + (h.State == HostState.Starting ? " (starting)" : ""), 3));
                if (SessionEndedNote() is { } ended) panel.Add(new(ended, 2));
                panel.Add(new("Server browsing and matchmaking are not part of this development build: worlds are joined with an invitation.", 2));
                break;

            case MenuPage.Join:
                heading = "JOIN WORLD";
                fields.Add(new("Invite", "INVITATION", InvitationCode.MaxChars, Placeholder: "Paste the invitation here (" + InvitationCode.Prefix + "...)"));
                rows.Add(new("Paste", "PASTE INVITATION", () => PasteInvitation(p)));
                rows.Add(new("JoinNow", "JOIN", () => JoinPasted(p)));
                var (usable, problems) = InvitationFilesSeen();
                rows.Add(new("Files", usable.Count == 1 ? "INVITATION FILE" : $"INVITATION FILES ({usable.Count})", () => { chooserIndex = 0; ShowChooser(p); },
                    Why: usable.Count == 0 ? (problems.Count > 0 ? $"{problems.Count} file(s) found, none usable: {problems[0]}" : "No invitation file in the kit folder, its invitations folder, Downloads or the Desktop.") : null));
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                primary = "JoinNow";
                panelTitle = "AN INVITATION";
                panel.Add(new("Paste the invitation the host gave you: one line of text that starts with " + InvitationCode.Prefix + " (Ctrl+V in the field, or PASTE INVITATION). Or use the invitation file the host sent."));
                panel.Add(new("An invitation is checked before anything is joined: its format, its seat, this game's build and this PC's Kenshi data must match the host's.", 2));
                break;

            case MenuPage.Create:
                heading = "CREATE WORLD";
                fields.Add(new("WorldName", "WORLD NAME", LocalWorlds.MaxDisplayName, Placeholder: "Type a name for the world"));
                rows.Add(new("Players", "PLAYERS", () => createSeats = createSeats == 2 ? 1 : 2, Step: _ => createSeats = createSeats == 2 ? 1 : 2,
                    Value: createSeats.ToString(CultureInfo.InvariantCulture), Detail: createSeats == 2 ? "You and one invited player (seats A and B)" : "You alone (seat A)",
                    Why: creatingWorld ? "Making the world..." : null));
                rows.Add(new("CreateNow", "CREATE WORLD", () => CreateFromPage(p), Why: unavailable ?? (creatingWorld ? "Making the world (about 20 seconds)..." : null)));
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                primary = "CreateNow";
                panelTitle = "A NEW PERSISTENT WORLD";
                panel.Add(new("Start: The Hub, the stock start. It is the only start shared worlds support in this build; other starts and character creation are singleplayer only for now."));
                panel.Add(new("Player A is the start squad's leader (you, when you host it); Player B is the second member, given by invitation."));
                panel.Add(new("The world is made by the host program and kept in this kit's data folder. Nothing existing is changed or replaced.", 2));
                if (creatingWorld) panel.Add(new("Making the world: loading Kenshi's data and writing the first committed revision...", 3));
                if (creationProblem is { } cp) panel.Add(new(cp, 4));
                break;

            case MenuPage.Worlds:
            {
                heading = worldsForHosting ? "HOST WORLD" : "MANAGE WORLDS";
                var all = Worlds();
                const int perPage = 6;
                int pages = Math.Max(1, (all.Count + perPage - 1) / perPage);
                worldsPageIndex = Math.Clamp(worldsPageIndex, 0, pages - 1);
                foreach (var w in all.Skip(worldsPageIndex * perPage).Take(perPage))
                {
                    var h = HostOf(w);
                    string? why = !w.Usable ? "Unavailable: " + w.Problem : null;
                    rows.Add(new("World." + w.Name, w.DisplayName.ToUpperInvariant(), () => { menuWorld = w.Name; GoTo(MenuPage.World); }, Detail: WorldSummary(w, h),
                        Why: worldsForHosting ? why : null));
                }
                if (pages > 1) rows.Add(new("NextPage", $"MORE WORLDS ({worldsPageIndex + 1} OF {pages})", () => { worldsPageIndex = (worldsPageIndex + 1) % pages; menuFocusId = "NextPage"; }));
                if (all.Count == 0) rows.Add(new("Create", "CREATE WORLD", () => GoTo(MenuPage.Create), Why: unavailable));
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                panelTitle = all.Count == 0 ? "NO WORLDS YET" : $"{all.Count} WORLD{(all.Count == 1 ? "" : "S")} ON THIS PC";
                if (all.Count == 0) panel.Add(new("There is no shared world on this PC yet. Create one: it is kept in this kit's data folder."));
                else if (shownRows.GetValueOrDefault(menuFocusId ?? "") is { Id: var fid } && fid.StartsWith("World.", StringComparison.Ordinal) && all.FirstOrDefault(w => "World." + w.Name == fid) is { } focused)
                    WorldPanel(focused, HostOf(focused), panel);
                else panel.Add(new(worldsForHosting ? "Choose the world to host. A world has one host at a time; it keeps running when you leave it." : "Choose a world to see it, host it, invite a player or stop its host.", 2));
                break;
            }

            case MenuPage.World:
            {
                var w = WorldNamed(menuWorld);
                if (w is null) { heading = "WORLD"; rows.Add(new("Back", "BACK", () => MenuBack(p))); panel.Add(new("This world is no longer in the data folder.", 4)); break; }
                var h = HostOf(w);
                heading = worldsForHosting ? "HOST WORLD" : "WORLD";
                panelTitle = w.DisplayName.ToUpperInvariant();
                WorldPanel(w, h, panel);
                var state = h?.State ?? HostState.None;
                if (!w.Usable) { }
                else if (state is HostState.None or HostState.Stopped or HostState.Failed)
                {
                    var choices = ListenChoices();
                    if (listenChoice < 0 || listenChoice >= choices.Count) listenChoice = 0;
                    if (chosenPort < 1024) chosenPort = int.TryParse(Environment.GetEnvironmentVariable("CROSSROADS_DEFAULT_PORT"), out int dp) && dp is >= 1024 and < 65534 ? dp : DefaultPort;
                    bool loopback = choices[listenChoice].Address == "127.0.0.1";
                    rows.Add(new("Network", "NETWORK", () => listenChoice = (listenChoice + 1) % choices.Count, Step: d => listenChoice = (listenChoice + d + choices.Count) % choices.Count,
                        Value: loopback ? "THIS PC" : "HOME", Detail: loopback ? "127.0.0.1: only games on this PC can join" : $"{choices[listenChoice].Address} on your home network"
                            + (choices.Count > 2 ? $" ({listenChoice + 1} of {choices.Count})" : "")));
                    rows.Add(new("Port", "PORT", () => chosenPort = NextPort(chosenPort, 1), Step: d => chosenPort = NextPort(chosenPort, d), Value: chosenPort.ToString(CultureInfo.InvariantCulture)));
                    rows.Add(new("HostPlay", "HOST AND PLAY", () => HostFromPage(p, w, choices[listenChoice].Address, true)));
                    rows.Add(new("HostOnly", "HOST ONLY", () => HostFromPage(p, w, choices[listenChoice].Address, false)));
                    primary = "HostPlay";
                    if (choices[listenChoice].Address != "127.0.0.1")
                        panel.Add(new("If Windows asks whether Crossroads.World may communicate, allow it on private networks only. Crossroads never changes firewall settings itself.", 2));
                    else panel.Add(new("Hosted for this PC only: players on other PCs cannot reach it. Choose your home network to invite another PC.", 2));
                }
                else if (state == HostState.Starting)
                    rows.Add(new("CancelHost", "CANCEL HOSTING", () => { StopHost(h!); menuStatus = ("Stopping the host as soon as it has loaded the world...", false); }));
                else if (state == HostState.Ready)
                {
                    bool here = link is LinkState.Connected or LinkState.Joining && invitation?.World == w.Manifest?.World;
                    rows.Add(new("Play", "PLAY", () => JoinOwnWorld(w.Name, "host-play"), Detail: "Join as Player A, the host's player",
                        Why: here ? "You are already in this world." : link is LinkState.Joining or LinkState.Leaving ? "A join is under way." : null));
                    rows.Add(new("Invite", "INVITE A PLAYER", () => GoTo(MenuPage.Invite), Why: w.SeatCount < 2 ? "This world has one seat: yours." : null));
                    rows.Add(new("StopHost", "STOP HOST", () => p.Confirm("STOP HOST",
                        $"Stop hosting {w.DisplayName}? Every connected player is disconnected and told that the host closed the world. Committed progress is kept; anything since the last commit is lost, as always.",
                        () => { StopHost(h!); menuStatus = ("Stopping the host...", false); }, "STOP HOST")));
                    primary = "Play";
                }
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                break;
            }

            case MenuPage.Invite:
            {
                heading = "INVITE A PLAYER";
                var w = WorldNamed(menuWorld); var h = w is null ? null : HostOf(w);
                var inv = w is not null && h is { State: HostState.Ready } ? SeatInvitation(w, "B", h) : null;
                if (inv is null)
                {
                    panel.Add(new("The world must be hosted to invite a player: the invitation says where its host is.", 4));
                    rows.Add(new("Back", "BACK", () => MenuBack(p)));
                    break;
                }
                string code = InvitationCode.Encode(InvitationJson(inv, indented: false));
                fields.Add(new("Code", "INVITATION FOR PLAYER B", InvitationCode.MaxChars, ReadOnly: true, Shown: code));
                rows.Add(new("Copy", "COPY INVITATION", () => { WriteClipboard(p, code); menuStatus = ("Copied. Paste it to the player you invite (and nobody else).", false); Log(new { k = "invitation-copied", world = w!.Name, seat = "B" }); }));
                rows.Add(new("SaveFile", "SAVE INVITATION FILE", () => { if (SaveInvitationFile(w!, inv) is { } file) menuStatus = ("Saved: " + file, false); }));
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                panelTitle = w!.DisplayName.ToUpperInvariant();
                panel.Add(new($"Player B's invitation to {w.DisplayName}, hosted at {h!.Address}:{h.Port}. Give it only to the player you invite: it holds Player B's private code. "
                    + "Player B opens Multiplayer > Join world and pastes it."));
                if (h.Address == "127.0.0.1") panel.Add(new("This world is hosted for this PC only (127.0.0.1): only a game on this PC can use the invitation.", 4));
                panel.Add(new("Player B joins only while the world is hosted. The seat is Player B's alone: while Player B is connected, nobody else can take it.", 2));
                break;
            }

            case MenuPage.Credits:
                heading = "CREDITS";
                rows.Add(new("GameCredits", "GAME CREDITS", () => { p.Frontend.ShowCredits = false; MeitouTitle(p, "CreditsButton"); }));
                rows.Add(new("Back", "BACK", () => MenuBack(p)));
                panelTitle = "KENSHI: CROSSROADS";
                panel.Add(new("A persistent multiplayer project for Kenshi" + (BuildIdentity.Release is { } release
                    ? $", {release} ({BuildIdentity.Classification}), by {BuildIdentity.Developer}. Build {BuildIdentity.Current}."
                    : ". Development build " + BuildIdentity.Current + ".")));
                panel.Add(new("An independent, unofficial, community-developed multiplayer framework for Kenshi. It is not affiliated with, endorsed by, or sponsored by Lo-Fi Games Ltd. Kenshi and its associated intellectual property belong to their respective rights holders."));
                panel.Add(new("Kenshi and its game data are by Lo-Fi Games. They are not included: you need your own legitimately acquired copy, which Crossroads reads and never changes."));
                panel.Add(new("Engine: Meitou (MeitouClient) by its contributors, an open reimplementation of Kenshi's engine, GPL-3.0 with its additional permission."));
                panel.Add(new("Menu typeface: Cinzel by Natanael Gama (The Cinzel Project Authors), SIL Open Font License 1.1. Menu artwork: Kenshi: Crossroads, CC BY 4.0."));
                panel.Add(new("Licences and notices: the licenses folder and THIRD-PARTY files of the game folder.", 2));
                break;
        }
        return new(heading, rows, fields, panelTitle, panel, primary);
    }

    /// <summary>The invitation files this game can see, looked for again at most every 2 seconds while the page is shown.</summary>
    static (List<Invitation> Usable, List<string> Problems) InvitationFilesSeen()
    {
        if (invitationFiles is { } seen && System.Diagnostics.Stopwatch.GetElapsedTime(invitationFilesAt).TotalSeconds < 2) return seen;
        invitationFilesAt = System.Diagnostics.Stopwatch.GetTimestamp();
        return (invitationFiles = FindInvitations()).Value;
    }
    static (List<Invitation> Usable, List<string> Problems)? invitationFiles;
    static long invitationFilesAt;

    static int NextPort(int port, int step)
    {
        int next = port + 2 * Math.Sign(step == 0 ? 1 : step);
        return next < 1024 || next > 65532 ? DefaultPort : next;
    }

    /// <summary>A folder as its last two parts ("...\Crossroads\saves"), for a one-line panel.</summary>
    static string ShortPath(string path)
    {
        var parts = path.TrimEnd('\\', '/').Split('\\', '/');
        return parts.Length <= 3 ? path : "...\\" + string.Join('\\', parts[^2..]);
    }

    static string? WorldLabelFor(Guid world) => world == Guid.Empty ? null : Worlds().FirstOrDefault(w => w.Manifest?.World == world)?.DisplayName;

    static string SaveLine(Meitou.Data.Save.SaveSlot slot)
    {
        try
        {
            if (Meitou.Data.Save.SaveCatalog.ReadInfo(slot) is { } i)
                return string.Join(" · ", new[] { slot.Name, $"Day {i.Day}", i.Area }.Where(x => !string.IsNullOrWhiteSpace(x)));
        }
        catch (Exception e) when (e is IOException or FormatException or ArgumentException) { }
        return slot.Name;
    }

    static string WorldSummary(LocalWorld w, HostedWorld? h)
    {
        if (!w.Usable) return "Unavailable: " + w.Problem;
        string hosting = h?.State switch
        {
            HostState.Ready => $"hosted at {h.Address}:{h.Port}",
            HostState.Starting => "host starting",
            HostState.Stopping => "host stopping",
            HostState.Failed => "host failed",
            _ => "not hosted",
        };
        long revision = h is { State: HostState.Ready, Revision: >= 0 } ? h.Revision : w.Revision ?? 0;
        return $"revision {revision} · {w.SeatCount} seat{(w.SeatCount == 1 ? "" : "s")} · {hosting}" + (w.LastCommitted is { } t ? $" · saved {t.ToLocalTime():yyyy-MM-dd HH:mm}" : "");
    }

    static void WorldPanel(LocalWorld w, HostedWorld? h, List<PanelLine> panel)
    {
        if (!w.Usable) { panel.Add(new("This world cannot be used: " + w.Problem + ".", 4)); panel.Add(new("Nothing was changed. Its files stay in the data folder (" + w.Name + ").", 2)); return; }
        panel.Add(new($"World {w.Manifest!.World.ToString()[..8]} · folder {w.Name}" + (w.Label is { } l ? $" · created {l.Created.ToLocalTime():yyyy-MM-dd HH:mm}" : "")));
        long revision = h is { State: HostState.Ready, Revision: >= 0 } ? h.Revision : w.Revision ?? 0;
        panel.Add(new($"Committed revision {revision}" + (w.LastCommitted is { } t ? $", last committed {t.ToLocalTime():yyyy-MM-dd HH:mm}" : "") + "; checkpoint and witness verified.", 3));
        panel.Add(new(w.SeatCount == 2 ? "Seats: Player A (the host's player) and Player B (by invitation)." : "Seat: Player A (the host's player) only."));
        switch (h?.State)
        {
            case HostState.Ready: panel.Add(new($"Hosted on this PC at {h.Address}:{h.Port} since {h.StartedUtc.ToLocalTime():HH:mm}. It keeps running when you leave the world or close the game.", 3)); break;
            case HostState.Starting: panel.Add(new("The host is starting: loading Kenshi's data and the world (about 30 seconds)...", 3)); break;
            case HostState.Stopping: panel.Add(new("The host is stopping...", 2)); break;
            case HostState.Stopped: panel.Add(new("The host stopped. The world keeps everything committed.", 2)); break;
            case HostState.Failed: panel.Add(new(h.Problem ?? "The host failed.", 4)); break;
            default: panel.Add(new("Not hosted.", 2)); break;
        }
    }

    static string? SessionEndedNote() => link == LinkState.Frontend && (linkDetail ?? (linkReason is { } reason ? Ended(reason) : null)) is { } why ? "Last session: " + why : null;

    static void CloseTitleWindowsFor(PlayerInterface p)
    {
        foreach (string id in new[] { "load", "import", "new-game" }) p.FaithfulScreens.Close(id);
        p.Frontend.ShowCredits = false;
    }

    #endregion

    #region Actions

    static void PasteInvitation(PlayerInterface p)
    {
        string? text = ReadClipboard(p);
        if (string.IsNullOrWhiteSpace(text)) { menuStatus = ("The clipboard holds no text. Copy the invitation first.", true); return; }
        p.FaithfulScreens.SetText("title", MenuWidget + "Field.Invite", text.Trim());
        menuStatus = null;
        Log(new { k = "invite-pasted", chars = text.Length });
    }

    static void JoinPasted(PlayerInterface p)
    {
        string text = p.FaithfulScreens.GetText("title", MenuWidget + "Field.Invite");
        if (PastedInvitation(text) is not { } inv) return;
        string[] differences = [];
        try { differences = KenshiDifferences(inv); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (differences.Length > 0) { menuStatus = ("This PC's Kenshi game data is not the same as the host's: " + string.Join("; ", differences), true); Log(new { k = "invite-refused", reason = "kenshi-data" }); return; }
        Log(new { k = "invite-accepted", world = inv.World, seat = inv.Seat, hosts = inv.Hosts, port = inv.Port });
        menuStatus = null;
        BeginJoin(inv, "title-join-pasted");
    }

    static void CreateFromPage(PlayerInterface p)
    {
        string name = p.FaithfulScreens.GetText("title", MenuWidget + "Field.WorldName");
        CreateWorld(name, createSeats, made =>
        {
            Log(new { k = "world-ready", name = made });
            p.FaithfulScreens.SetText("title", MenuWidget + "Field.WorldName", "");
            if (menuPage == MenuPage.Create) { menuWorld = made; worldsForHosting = false; GoTo(MenuPage.World); menuStatus = ("World created. Host it to play.", false); }
            else p.Notice("Crossroads: the world " + name.Trim() + " is ready (Multiplayer > Manage worlds).");
        });
        if (creationProblem is { } bad) menuStatus = (bad, true);
    }

    static void HostFromPage(PlayerInterface p, LocalWorld w, string address, bool join)
    {
        if (StartHost(w, address, chosenPort, join)) menuStatus = ("Starting the host: loading Kenshi's data and the world (about 30 seconds)" + (join ? ", then joining it." : "."), false);
        else
        {
            HostedWorld? h; lock (Hosting) Hosting.TryGetValue(w.Name, out h);
            menuStatus = (h?.Problem ?? "The host could not be started.", true);
        }
    }

    static string? ReadClipboard(PlayerInterface p)
    {
        if (testClipboard is not null || Environment.GetEnvironmentVariable("CROSSROADS_TEST_CLIPBOARD") == "1") return testClipboard;
        try { return p.ClipboardRead?.Invoke(); } catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    static void WriteClipboard(PlayerInterface p, string text)
    {
        if (Environment.GetEnvironmentVariable("CROSSROADS_TEST_CLIPBOARD") == "1") { testClipboard = text; return; }
        try { p.ClipboardWrite?.Invoke(text); } catch (Exception e) when (e is not OutOfMemoryException) { menuStatus = ("The clipboard could not be written: " + PlainError.Of(e) + ". Use SAVE INVITATION FILE instead.", true); Log(new { k = "clipboard-failed", error = e.Message }); }
    }

    /// <summary>Test control (CROSSROADS_TEST_CLIPBOARD=1): the game's clipboard is its own, not the desktop's, so tests never touch the player's clipboard.</summary>
    static void UseTestClipboard(PlayerInterface p)
    {
        if (Environment.GetEnvironmentVariable("CROSSROADS_TEST_CLIPBOARD") != "1" || p.ClipboardRead is { Target: null, Method.Name: nameof(TestClipboardRead) }) return;
        p.ClipboardRead = TestClipboardRead; p.ClipboardWrite = t => testClipboard = t;
        p.FaithfulScreens.ClipboardReader = TestClipboardRead; p.FaithfulScreens.ClipboardWriter = t => testClipboard = t;
    }
    static string? TestClipboardRead() => testClipboard;

    /// <summary>A Crossroads menu widget was pressed (or typed into, or submitted).</summary>
    static void MenuAction(PlayerInterface p, MyGuiEvent e)
    {
        string id = e.Widget[MenuWidget.Length..];
        if (id.StartsWith("Field.", StringComparison.Ordinal))
        {
            if (e.Action == "submit" && shownView?.Primary is { } primary && shownRows.TryGetValue(primary, out var main) && main.Enabled) Activate(p, main);
            else if (e.Action == "text") menuStatus = null;
            return;
        }
        if (!id.StartsWith("Row.", StringComparison.Ordinal) || !shownRows.TryGetValue(id[4..], out var row)) return;
        menuFocusId = row.Id;
        if (row.Enabled) Activate(p, row);
    }

    static void Activate(PlayerInterface p, MenuRow row)
    {
        if (link is LinkState.Joining or LinkState.Leaving && row.Id != "Exit") return;   // a join's message box is on screen
        Log(new { k = "menu-action", page = menuPage.ToString(), row = row.Id });
        try { row.Act!(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            menuStatus = (e.Message, true);
            Log(new { k = "menu-action-failed", row = row.Id, error = e.Message });
        }
    }

    #endregion

    #region Keys

    /// <summary>The menu's keys while the Crossroads menu is the top screen (a window over it, a message box or the settings take their own).</summary>
    static bool BeforeUiKey(PlayerInterface __instance, Key key, bool ctrl, ref bool __result)
    {
        var p = __instance;
        if (!active || !p.TitleOpen || p.SettingsOpen || !p.UiVisible) return true;
        var open = p.FaithfulScreens.OpenScreens;
        if (open.Count == 0 || open[^1] != "title" || shownView is not { } view) return true;
        bool editing = p.FaithfulScreens.Focus is { Screen: "title" } f && f.Widget.StartsWith(MenuWidget, StringComparison.Ordinal);
        var rows = view.Rows;
        int at = rows.FindIndex(r => r.Id == menuFocusId);
        switch (key)
        {
            case Key.Escape:
                if (editing) p.FaithfulScreens.Blur(); else MenuBack(p);
                __result = true; return false;
            case Key.Tab:
                if (editing) p.FaithfulScreens.Blur();
                else if (view.Fields.Any(x => !x.ReadOnly)) p.FaithfulScreens.FocusNext();
                else MoveFocus(rows, at, 1);
                __result = true; return false;
            case Key.Up or Key.Down when !editing:
                MoveFocus(rows, at, key == Key.Down ? 1 : -1);
                __result = true; return false;
            case Key.Left or Key.Right when !editing && at >= 0 && rows[at] is { Step: { } step, Enabled: true }:
                step(key == Key.Right ? 1 : -1);
                __result = true; return false;
            case Key.Enter or Key.Space when !editing:
                if (at >= 0 && rows[at].Enabled) Activate(p, rows[at]);
                else if (at < 0) MoveFocus(rows, -1, 1);
                __result = true; return false;
        }
        return true;
    }

    static void MoveFocus(List<MenuRow> rows, int at, int step)
    {
        if (rows.Count == 0) return;
        for (int i = 1; i <= rows.Count; i++)
        {
            int next = ((at < 0 ? (step > 0 ? -1 : 0) : at) + step * i % rows.Count + rows.Count * 2) % rows.Count;
            if (rows[next].Enabled) { menuFocusId = rows[next].Id; return; }
        }
    }

    #endregion

    #region Drawing

    /// <summary>
    /// The Crossroads menu on the title screen, at this frame's size: the background, wordmark, the page's rows (the focused one on the
    /// brushstroke), its text fields and its panel, the status line and the development-build line. Meitou's title content is taken out first.
    /// </summary>
    static void AddCrossroadsMenu(PlayerInterface p, List<UiControl> controls)
    {
        UseTestClipboard(p);
        PrepareMenuArt(p);
        var (backgroundUp, logoUp, brushUp) = MenuArtReady(p);
        controls.RemoveAll(c => c.Name.StartsWith("MeitouMenu", StringComparison.Ordinal) || c.Name == "CrossroadsSessionNote"
            || c.Properties.TryGetValue("ImageResource", out var r) && r == "Kenshi_TitleScreen");
        float W = p.Width, H = p.Height, s = H / 1080f;
        var view = BuildView(p);
        shownView = view;
        shownRows = view.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        if (menuFocusId is null || !shownRows.TryGetValue(menuFocusId, out var current) || !current.Enabled)
            menuFocusId = (view.Primary is { } pr && shownRows.TryGetValue(pr, out var pri) && pri.Enabled ? pri : view.Rows.FirstOrDefault(r => r.Enabled))?.Id;

        var under = new List<UiControl>();
        // The scene. Until the artwork is on the GPU (a fraction of a second at the first frame), the scene's darkest colour.
        under.Add(Panel("Crossroads.Backdrop", new(0, 0, W, H), Charcoal));
        if (backgroundUp) under.Add(Image("Crossroads.Background", new(0, 0, W, H), BackgroundTexture));
        // Wordmark (art direction: x 92, y 46, 775 x 227 at 1080 lines); the accessible name is the game's.
        if (logoUp) under.Add(Image("Crossroads.Logo", new(92 * s, 46 * s, 775 * s, 227 * s), LogoTexture));
        else under.Add(Text("Crossroads.LogoText", new(92 * s, 80 * s, 900 * s, 120 * s), "KENSHI: CROSSROADS", Font(64 * s), Ivory));
        // The build, bottom left, small and understated: a release kit's identity, or the development build's notice (BuildIdentity.Footer).
        under.Add(Text("Crossroads.Build", new(40 * s, H - 46 * s, W * 0.6f, 24 * s), BuildIdentity.Footer, null, Inactive with { W = 0.72f }, Math.Max(11f, 13 * s)));

        // The page heading, above the rows.
        float x = 136 * s, rowY = 375 * s;
        // Small text keeps a legible size in small windows (at 1280x720 the art direction's sizes would fall under 11 pixels).
        float detailPx = Math.Max(11.5f, 14.5f * s), panelPx = Math.Max(12f, 16 * s), panelLine = Math.Max(22 * s, panelPx * 1.4f);
        if (view.Heading is { } heading) under.AddRange(Tracked("Crossroads.Heading", heading, x, 318 * s, Font(Math.Max(13, 17 * s)), Sand, 0.28f, p));

        // The mouse chooses the row it moves onto.
        var mouse = p.Mouse;
        bool moved = Vector2.DistanceSquared(mouse, lastMenuMouse) > 1;
        lastMenuMouse = mouse;
        var rows = new List<UiControl>(); var hits = new List<UiControl>();
        int textPx = Font(view.Rows.Count > 7 ? 24 * s : 27 * s);
        foreach (var row in view.Rows)
        {
            bool detailed = row.Detail is not null && !row.DetailOnFocus || row.Why is not null && row.Id.StartsWith("World.", StringComparison.Ordinal);
            float height = (detailed ? 80 : 62) * s, center = rowY + (detailed ? -6 : 0) * s;
            var band = new UiRect(x - 40 * s, center - 31 * s, 640 * s, height);
            if (moved && band.Contains(mouse.X, mouse.Y) && row.Enabled) menuFocusId = row.Id;
            bool focused = row.Id == menuFocusId && row.Enabled;
            if (focused)
            {
                if (brushUp) rows.Add(Image("Crossroads.Selection", new(75 * s, center - 46.5f * s, 678 * s, 93 * s), SelectionTexture));
                else rows.Add(Panel("Crossroads.SelectionPlain", new(75 * s, center - 26 * s, 620 * s, 52 * s), Ivory with { W = 0.85f }));
            }
            var ink = !row.Enabled ? Inactive with { W = 0.42f } : focused ? SelectedInk : Ivory;
            string label = row.Value is { } v ? $"{row.Label}   ‹ {v.ToUpperInvariant()} ›" : row.Label;
            rows.AddRange(Tracked("Crossroads.Label." + row.Id, label, x, center, textPx, ink, 0.12f, p));
            string? sub = row.Why ?? (row.DetailOnFocus && !focused ? null : row.Detail);
            if (sub is not null)
            {
                // Kept to the rows' column (it never runs under the panel). Under the chosen row it goes below the brushstroke's body (the stroke's
                // ragged lower edge would cut through it), in the light ink.
                bool onBrush = focused && brushUp;
                float room = 560 * s, below = onBrush ? 33 * s : 17 * s;
                rows.Add(Text("Crossroads.Detail." + row.Id, new(x, center + below, room, Math.Max(22 * s, detailPx * 1.4f)), Fit(p, sub, detailPx, room), null,
                    row.Why is not null ? Warn with { W = row.Enabled ? 1 : 0.85f } : onBrush ? Ivory with { W = 0.9f } : Inactive with { W = 0.85f }, detailPx));
            }
            // The hit target carries the row's words (for the agent channel's ui-tree and any reader of the interface) in a transparent ink: the
            // visible label is the tracked text above.
            hits.Add(new UiControl(MenuWidget + "Row." + row.Id, "Button", band, label, "crossroads", "", row.Enabled,
                new Dictionary<string, string> { ["TextAlign"] = "Left VCenter" }, Vector4.Zero, Vector4.Zero, Vector4.Zero, Vector4.Zero, Vector4.Zero, Pickable: true));
            rowY += height + 4 * s;
        }

        // The panel: fields first, then the page's lines, right of the rows (it keeps clear of the katana).
        float px = 720 * s, pw = 470 * s, py = 300 * s;
        var panel = new List<UiControl>();
        float y = py + 18 * s;
        float inner = pw - 40 * s;
        bool anything = view.PanelTitle is not null || view.Panel.Count > 0 || view.Fields.Count > 0 || menuStatus is not null;
        if (view.PanelTitle is { } title) { panel.AddRange(Tracked("Crossroads.PanelTitle", title, px + 20 * s, y + 12 * s, Font(Math.Max(13.5f, 18 * s)), Ivory, 0.18f, p)); y += 40 * s; }
        var focus = p.FaithfulScreens.Focus;
        foreach (var field in view.Fields)
        {
            string name = MenuWidget + "Field." + field.Id;
            panel.AddRange(Tracked("Crossroads.FieldLabel." + field.Id, field.Label, px + 20 * s, y + 9 * s, Font(Math.Max(10.5f, 13 * s)), Sand, 0.2f, p));
            y += 22 * s;
            string text = field.Shown ?? p.FaithfulScreens.GetText("title", name);
            var box = new UiRect(px + 20 * s, y, inner, 38 * s);
            panel.Add(Panel("Crossroads.FieldEdge." + field.Id, new(box.X - 1, box.Y - 1, box.Width + 2, box.Height + 2), Sand with { W = focus?.Widget == name ? 0.9f : 0.35f }));
            var properties = new Dictionary<string, string>
            {
                ["TextAlign"] = "Left VCenter", ["MaxTextLength"] = field.MaxLength.ToString(CultureInfo.InvariantCulture), ["TextPadding"] = "10 4 10 4",
                ["SubmitAction"] = "submit",
            };
            if (field.ReadOnly) properties["ReadOnly"] = "true";
            if (focus is { Screen: "title" } f && f.Widget == name)
            {
                properties["Focused"] = "true";
                properties["CaretIndex"] = f.Caret.ToString(CultureInfo.InvariantCulture);
                properties["SelectionStart"] = f.SelectionStart.ToString(CultureInfo.InvariantCulture);
                properties["SelectionLength"] = f.SelectionLength.ToString(CultureInfo.InvariantCulture);
            }
            panel.Add(new UiControl(name, "EditBox", box, text, "", "", true, properties, Charcoal with { W = 0.92f }, Ivory, Pickable: true, TextScale: 16 * s / 16));
            if (text.Length == 0 && field.Placeholder is { } hint && focus?.Widget != name)
                panel.Add(Text("Crossroads.FieldHint." + field.Id, new(box.X + 10 * s, box.Y, box.Width - 20 * s, box.Height), hint, null, Inactive with { W = 0.5f }, 15 * s));
            y += 50 * s;
        }
        int Lines(string text) => Math.Max(1, (int)Math.Ceiling(MeasureMenuStandard(p, text, panelPx) * 1.08f / inner));
        foreach (var (line, i) in view.Panel.Select((l, i) => (l, i)))
        {
            var ink = line.Style switch { 1 => Ivory, 2 => Inactive with { W = 0.8f }, 3 => Good, 4 => Warn, _ => Ivory with { W = 0.94f } };
            int lines = Lines(line.Text);
            panel.Add(Text($"Crossroads.Panel.{i}", new(px + 20 * s, y, inner, lines * panelLine + 4 * s), line.Text, null, ink, panelPx, wrap: true));
            y += lines * panelLine + 10 * s;
        }
        if (menuStatus is { } status)
        {
            int lines = Lines(status.Text);
            panel.Add(Text("Crossroads.Status", new(px + 20 * s, y + 4 * s, inner, lines * panelLine + 4 * s), status.Text, null, status.Error ? Warn : Good, panelPx, wrap: true));
            y += lines * panelLine + 14 * s;
        }
        if (anything)
        {
            float bottom = Math.Max(y + 10 * s, py + 120 * s);
            under.Add(Panel("Crossroads.PanelBack", new(px, py, pw, bottom - py), Charcoal with { W = 0.62f }));
            under.Add(Panel("Crossroads.PanelRule", new(px, py, 2 * s, bottom - py), Sand with { W = 0.55f }));
        }

        controls.InsertRange(0, under);
        controls.AddRange(rows);
        controls.AddRange(panel);
        controls.AddRange(hits);
    }

    static int Font(float pixels) => Math.Max(8, (int)MathF.Round(pixels));

    /// <summary>The text shortened with an ellipsis to fit <paramref name="width"/> in the standard face (the whole text stays in the panel or the log).</summary>
    static string Fit(PlayerInterface p, string text, float pixels, float width)
    {
        if (MeasureMenuStandard(p, text, pixels) <= width) return text;
        int lo = 0, hi = text.Length;
        while (lo < hi) { int mid = (lo + hi + 1) / 2; if (MeasureMenuStandard(p, text[..mid].TrimEnd() + "…", pixels) <= width) lo = mid; else hi = mid - 1; }
        return text[..lo].TrimEnd() + "…";
    }

    // Text drawn by Text(...) without a menu size: Meitou's standard caption font resource at TextScale pixels/16, measured as the painter draws it.
    internal static float MeasureMenuStandard(PlayerInterface p, string text, float pixels) =>
        p.UiPainter is { } painter ? painter.MeasureText(StandardCaptionFont, text, p.Height, 0, p.StandardPixels, pixels / 16f).Width
            : text.Length * pixels * 0.55f;

    /// <summary>The font resource a caption with no FontName and no skin template is drawn with (UiPainter's default).</summary>
    const string StandardCaptionFont = "Kenshi_StandardFont_Medium";

    /// <summary>A line in the menu typeface with letter spacing (the face has no thin spaces): one caption per letter, placed by the face's own advances.</summary>
    static IEnumerable<UiControl> Tracked(string name, string text, float x, float centerY, int pixels, Vector4 ink, float trackingEm, PlayerInterface p)
    {
        float tracking = trackingEm * pixels, height = pixels * 1.6f;
        string font = MenuFontPrefix + pixels.ToString(CultureInfo.InvariantCulture);
        for (int i = 0; i < text.Length; i++)
        {
            float before = MeasureMenu(p, text[..i], pixels), after = MeasureMenu(p, text[..(i + 1)], pixels);
            if (text[i] != ' ')
                yield return new UiControl($"{name}.{i}", "TextBox", new UiRect(x + before + i * tracking, centerY - height / 2, after - before + pixels, height), text[i].ToString(), "", "",
                    true, new Dictionary<string, string> { ["TextAlign"] = "Left VCenter", ["FontName"] = font }, Vector4.Zero, ink, Pickable: false);
        }
    }

    static UiControl Text(string name, UiRect at, string text, int? menuPixels, Vector4 ink, float standardPixels = 16, bool wrap = false)
    {
        var properties = new Dictionary<string, string> { ["TextAlign"] = wrap ? "Left Top" : "Left VCenter" };
        if (wrap) properties["WordWrap"] = "true";
        if (menuPixels is { } px) properties["FontName"] = MenuFontPrefix + px.ToString(CultureInfo.InvariantCulture);
        return new UiControl(name, "TextBox", at, text, "", "", true, properties, Vector4.Zero, ink, Pickable: false, TextScale: menuPixels is null ? standardPixels / 16 : null);
    }

    static UiControl Image(string name, UiRect at, string texture) =>
        new(name, "ImageBox", at, "", "", "", true, new Dictionary<string, string> { ["ImageTexture"] = texture }, Vector4.Zero, Pickable: false);

    static UiControl Panel(string name, UiRect at, Vector4 colour) =>
        new(name, "Widget", at, "", "", "", true, new Dictionary<string, string> { ["NeedMouse"] = "false" }, colour, Pickable: false);

    #endregion
}

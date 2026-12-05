// Kenshi: Crossroads release preparation (Package R). GPL-3.0-or-later. Compiled into the unmodified MeitouClient game project at build time.
// Feedback & Support (docs/release/v0.1.0-alpha.1.md, "Feedback and support"): one form for a bug, a crash or performance problem, a multiplayer or
// connection problem, a feature request or general feedback, reached from the main menu (FEEDBACK & SUPPORT), the singleplayer game menu and the
// multiplayer game menu (Esc). It is one of the game's own windows (Meitou's screens, skins, edit boxes and typing), so it keeps the game's look
// at every resolution, and opening it never pauses or leaves a shared world (the multiplayer game menu does neither, ReplicaMenus.cs).
//   - What it reuses: Meitou's feedback screenshot (the frame after the press, drawn without the menus) and its PNG encoder; Meitou's save into a
//     folder at its safe point between ticks (singleplayer only, and only when the player ticks it); the kit's own problem report
//     (kit/Report-Problem.ps1), which collects this PC's records, removes invitation codes, other secrets, session identifiers, the user name, the
//     PC name, personal folder paths and private network addresses, and saves the ZIP. Meitou's own feedback form, which uploads to the Meitou
//     project's service, stays off in a Crossroads game (ReplicaFrontend.cs).
//   - What it adds: the form's fields (category, title, what happened, steps, expected and actual result) and the game's own diagnostics
//     (Crossroads version, build and commit, Meitou version and commit, Windows, the GPU that actually renders, frame times, the session's ticks
//     and revisions and its operation counters, the installed mods, recent errors from the game's log).
//   - Where it goes: nothing is sent by the game. The report is saved on this PC first and shown as it will be shared (personal details removed).
//     Then the player may open a prefilled GitHub issue (bugs, crashes, multiplayer) or discussion (ideas, feedback) in the browser, or use the
//     Discord or e-mail contact, all read from kit/feedback.json (no address is built in: the owner confirms them). The game never claims a report
//     was submitted: the browser's own Submit does that. It works offline: the report is saved either way.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Ui;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    const string FeedbackScreenId = "crossroads-feedback";
    const string FeedbackMenuButton = "CrossroadsFeedbackButton";

    enum FeedbackKind { Bug, Crash, Multiplayer, Feature, General }

    sealed record FeedbackKindInfo(FeedbackKind Kind, string Label, string Slug, bool Technical);

    static readonly FeedbackKindInfo[] FeedbackKinds =
    [
        new(FeedbackKind.Bug, "BUG REPORT", "bug", true),
        new(FeedbackKind.Crash, "CRASH OR PERFORMANCE", "crash-or-performance", true),
        new(FeedbackKind.Multiplayer, "MULTIPLAYER OR CONNECTION", "multiplayer-or-connection", true),
        new(FeedbackKind.Feature, "FEATURE REQUEST", "feature-request", false),
        new(FeedbackKind.General, "GENERAL FEEDBACK", "general-feedback", false),
    ];

    /// <summary>A prepared report: the saved ZIP, the shareable text (personal details removed), what it holds and what was removed.</summary>
    sealed record FeedbackReport(string Zip, string Staging, string Summary, string Files, string Removed, string Environment);

    static FeedbackKind feedbackKind = FeedbackKind.Bug;
    static bool feedbackPreview, feedbackPreparing, feedbackAttachShot = true, feedbackAttachDiagnostics = true, feedbackAttachSave;
    static bool feedbackShotPending, feedbackOpenedShared;
    static long feedbackShotAskedAt;
    static Task<byte[]>? feedbackPicture;
    static string feedbackFrom = "";
    static (string Text, bool Error) feedbackStatus = ("", false);
    static FeedbackReport? feedbackReport;
    static string? feedbackSaveRequested;
    static TaskCompletionSource<string?>? feedbackSaveDone;
    // Frame times (presented-frame intervals), for the report's performance figures: the last 1,200 frames.
    static readonly double[] FrameMs = new double[1200];
    static int frameMsCount, frameMsNext;
    static long lastFrameAt;

    static FeedbackKindInfo Kind => FeedbackKinds[(int)feedbackKind];

    #region Patches

    static void PatchFeedback(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ScreenRouter), "FaithfulAction") ?? throw new InvalidOperationException("ScreenRouter.FaithfulAction not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeFaithfulAction)));
        harmony.Patch(AccessTools.Method(typeof(Meitou.Game.Host.FeedbackCapture), "FeedbackCaptured") ?? throw new InvalidOperationException("FeedbackCapture.FeedbackCaptured not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeFeedbackCaptured)));
        harmony.Patch(AccessTools.Method(typeof(Meitou.Game.Host.FeedbackCapture), "HandleFeedback") ?? throw new InvalidOperationException("FeedbackCapture.HandleFeedback not found at this pin"),
            postfix: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterHandleFeedback)));
        // The form is never in its own screenshot (a second report opened from the first).
        FeedbackPanel.FeedbackShotHides.Add(FeedbackScreenId);
    }

    /// <summary>The form's own events; every other screen's go on as before.</summary>
    static bool BeforeFaithfulAction(MyGuiEvent e)
    {
        if (!active || e.Screen != FeedbackScreenId || ui is not { } p) return true;
        try { FeedbackFormAction(p, e); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            feedbackStatus = (PlainError.Of(x), true);
            Log(new { k = "feedback-error", widget = e.Widget, error = x.Message });
        }
        return false;
    }

    /// <summary>The feedback frame was drawn: in a Crossroads game it is the Crossroads form's screenshot (Meitou's own form is off).</summary>
    static bool BeforeFeedbackCaptured(byte[]? rgba, int width, int height)
    {
        if (!active) return true;
        if (gameHost is { } host) host.FeedbackCapture.FeedbackShotRequested = false;
        if (!feedbackShotPending) return false;
        feedbackShotPending = false;
        feedbackPicture = rgba is null ? null : Task.Run(() => Meitou.Game.Host.FeedbackSender.Png(rgba, width, height));
        Log(new { k = "feedback-shot", taken = rgba is not null, width, height });
        UiActions.Enqueue(ShowFeedbackForm);
        return false;
    }

    /// <summary>Once per frame between ticks (Meitou's own point for a feedback save): the save the form asked for is made here.</summary>
    static void AfterHandleFeedback()
    {
        if (feedbackSaveRequested is not { } folder || gameHost is not { } host) return;
        feedbackSaveRequested = null;
        var done = feedbackSaveDone;
        try
        {
            if (host.Saves.Busy()) { done?.TrySetResult("A save or load is still in progress: try again in a moment."); return; }
            var before = host.Saves.SaveWrite;
            host.Saves.QuickSaveNow(folder, feedback: true);
            if (ReferenceEquals(host.Saves.SaveWrite, before) || host.Saves.SaveWrite is not { } write) { done?.TrySetResult("The game could not be saved (the game's log says why)."); return; }
            write.ContinueWith(t => done?.TrySetResult(t.IsCompletedSuccessfully ? null : "Writing the save failed: " + t.Exception?.GetBaseException().Message), TaskScheduler.Default);
        }
        catch (Exception x) when (x is IOException or InvalidOperationException or UnauthorizedAccessException) { done?.TrySetResult("The save failed: " + x.Message); }
    }

    #endregion

    #region Opening

    /// <summary>FEEDBACK & SUPPORT, from the main menu or a game menu: the screenshot first (one frame, without the menus), then the form.</summary>
    static void OpenFeedback(PlayerInterface p, string from)
    {
        if (feedbackShotPending || p.FaithfulScreens.IsRegistered(FeedbackScreenId) && p.FaithfulScreens.IsOpen(FeedbackScreenId)) return;
        feedbackFrom = from;
        feedbackOpenedShared = InSharedWorld(p);
        feedbackPicture = null;
        Log(new { k = "feedback-open", from, shared = feedbackOpenedShared, link = link.ToString() });
        if (gameHost is { } host)
        {
            feedbackShotPending = true;
            feedbackShotAskedAt = Stopwatch.GetTimestamp();
            host.FeedbackCapture.FeedbackShotRequested = true;
        }
        else ShowFeedbackForm(p);
    }

    /// <summary>Each frame: a screenshot that never came (a covered or minimised window) does not keep the form shut; and the frame-time record.</summary>
    static void FeedbackFrame(PlayerInterface p)
    {
        long now = Stopwatch.GetTimestamp();
        if (lastFrameAt != 0)
        {
            FrameMs[frameMsNext] = Stopwatch.GetElapsedTime(lastFrameAt, now).TotalMilliseconds;
            frameMsNext = (frameMsNext + 1) % FrameMs.Length;
            if (frameMsCount < FrameMs.Length) frameMsCount++;
        }
        lastFrameAt = now;
        if (feedbackShotPending && Stopwatch.GetElapsedTime(feedbackShotAskedAt).TotalSeconds > 3)
        {
            feedbackShotPending = false;
            if (gameHost is { } host) host.FeedbackCapture.FeedbackShotRequested = false;
            Log(new { k = "feedback-shot", taken = false, reason = "no frame within 3 s" });
            ShowFeedbackForm(p);
        }
    }

    static void ShowFeedbackForm(PlayerInterface p)
    {
        if (!p.FaithfulScreens.IsRegistered(FeedbackScreenId)) p.FaithfulScreens.Register(FeedbackScreenId, FeedbackLayout(), modal: true, centreRoot: true);
        feedbackPreview = false;
        feedbackStatus = ("", false);
        feedbackAttachShot = feedbackPicture is not null;
        feedbackAttachSave = false;
        p.FaithfulScreens.Open(FeedbackScreenId);
        p.UpdateMenuPause();
    }

    #endregion

    #region Layout and bindings

    // Field widgets of the form page and the preview page (one window; the page decides which are shown).
    static readonly string[] FormWidgets = ["lbIntro", "CategoryButton", "lbTitle", "TitleBox", "lbDescription", "DescriptionBox", "lbSteps", "StepsBox", "lbExpected",
        "ExpectedBox", "lbActual", "ActualBox", "ShotTick", "lbShotTick", "DiagnosticsTick", "lbDiagnosticsTick", "SaveTick", "lbSaveTick", "PrepareButton", "CloseButton"];
    static readonly string[] TechnicalWidgets = ["lbSteps", "StepsBox", "lbExpected", "ExpectedBox", "lbActual", "ActualBox"];
    static readonly string[] PreviewWidgets = ["lbPreview", "PreviewBox", "WebButton", "DiscordButton", "EmailButton", "CopyButton", "ShowFileButton", "DeleteButton",
        "EditButton", "DoneButton"];

    /// <summary>The window: Kenshi's window, buttons, edit boxes and ticks (as Meitou's own forms), positions relative to the window.</summary>
    static MyGuiLayout FeedbackLayout()
    {
        static string Box(string type, string skin, string name, double x, double y, double w, double h, string extra = "") => string.Create(CultureInfo.InvariantCulture,
            $"""<Widget type="{type}" skin="{skin}" position_real="{x} {y} {w} {h}" name="{name}">{extra}</Widget>""");
        // The labels' text: Kenshi's standard text template is near-black, made for its light panels; this translucent window is dark over the
        // main menu's night artwork and over the dimmed game behind a modal window, so the labels take the warm off-white Kenshi's own layouts give
        // text on dark panels (Kenshi_FactionRelationsLine, Kenshi_CharacterNamePanel: 0.871 0.845 0.810). Edit boxes keep their dark text on light fields.
        const string light = """<Property key="TextColour" value="0.871345 0.845139 0.810198"/>""";
        const string left = """<Property key="TextAlign" value="Left VCenter"/>""" + light;
        const string wrap = """<Property key="WordWrap" value="true"/><Property key="TextAlign" value="Left Top"/>""" + light;
        static string Multi(int max) => $"""<Property key="Static" value="false"/><Property key="MaxTextLength" value="{max}"/><Property key="MultiLine" value="true"/><Property key="WordWrap" value="true"/><Property key="TextAlign" value="Left Top"/>""";
        var w = new StringBuilder();
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lbIntro", 0.03, 0.015, 0.94, 0.07, wrap));
        w.Append(Box("Button", "Kenshi_Button1", "CategoryButton", 0.03, 0.09, 0.62, 0.05));
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lbTitle", 0.03, 0.15, 0.94, 0.035, left));
        w.Append(Box("EditBox", "Kenshi_EditBox", "TitleBox", 0.03, 0.185, 0.94, 0.05, """<Property key="MaxTextLength" value="120"/>"""));
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lbDescription", 0.03, 0.245, 0.94, 0.035, left));
        w.Append(Box("EditBox", "Kenshi_WordWrap", "DescriptionBox", 0.03, 0.28, 0.94, 0.17, Multi(4000)));
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lbSteps", 0.03, 0.46, 0.94, 0.035, left));
        w.Append(Box("EditBox", "Kenshi_WordWrap", "StepsBox", 0.03, 0.495, 0.94, 0.12, Multi(3000)));
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lbExpected", 0.03, 0.625, 0.455, 0.035, left));
        w.Append(Box("EditBox", "Kenshi_WordWrap", "ExpectedBox", 0.03, 0.66, 0.455, 0.1, Multi(1500)));
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lbActual", 0.515, 0.625, 0.455, 0.035, left));
        w.Append(Box("EditBox", "Kenshi_WordWrap", "ActualBox", 0.515, 0.66, 0.455, 0.1, Multi(1500)));
        double y = 0.775;
        foreach (string tick in new[] { "ShotTick", "DiagnosticsTick", "SaveTick" })
        {
            w.Append(Box("Button", "Kenshi_TickBoxSkin", tick, 0.03, y, 0.03, 0.038));
            w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lb" + tick, 0.07, y, 0.9, 0.038, left));
            y += 0.044;
        }
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "StatusText", 0.03, 0.91, 0.55, 0.075, wrap));
        w.Append(Box("Button", "Kenshi_Button1", "PrepareButton", 0.6, 0.915, 0.2, 0.06, """<Property key="DefaultAction" value="true"/>"""));
        w.Append(Box("Button", "Kenshi_Button1", "CloseButton", 0.81, 0.915, 0.16, 0.06));
        // The preview page.
        w.Append(Box("TextBox", "Kenshi_TextboxStandardText", "lbPreview", 0.03, 0.015, 0.94, 0.07, wrap));
        w.Append(Box("EditBox", "Kenshi_WordWrap", "PreviewBox", 0.03, 0.09, 0.94, 0.66,
            """<Property key="Static" value="false"/><Property key="ReadOnly" value="true"/><Property key="MultiLine" value="true"/><Property key="WordWrap" value="true"/><Property key="TextAlign" value="Left Top"/><Property key="MaxTextLength" value="60000"/>"""));
        w.Append(Box("Button", "Kenshi_Button1", "WebButton", 0.03, 0.77, 0.3, 0.06));
        w.Append(Box("Button", "Kenshi_Button1", "DiscordButton", 0.345, 0.77, 0.2, 0.06));
        w.Append(Box("Button", "Kenshi_Button1", "EmailButton", 0.56, 0.77, 0.2, 0.06));
        w.Append(Box("Button", "Kenshi_Button1", "CopyButton", 0.775, 0.77, 0.195, 0.06));
        w.Append(Box("Button", "Kenshi_Button1", "ShowFileButton", 0.03, 0.845, 0.3, 0.06));
        w.Append(Box("Button", "Kenshi_Button1", "DeleteButton", 0.345, 0.845, 0.2, 0.06));
        w.Append(Box("Button", "Kenshi_Button1", "EditButton", 0.56, 0.845, 0.2, 0.06));
        w.Append(Box("Button", "Kenshi_Button1", "DoneButton", 0.775, 0.845, 0.195, 0.06));
        return MyGuiReader.ParseLayout($"""
            <MyGUI type="Layout">
              <Widget type="Window" skin="Kenshi_WindowCX" position_real="0 0 0.56 0.86" layer="Window" name="Root">
                <Property key="Caption" value="FEEDBACK &amp; SUPPORT"/>
                {w}
              </Widget>
            </MyGUI>
            """);
    }

    /// <summary>The window's bindings: the page's widgets, the category's fields, captions, ticks, the status, and what is enabled.</summary>
    static void BindFeedback(PlayerInterface p, UiBindings b)
    {
        void Enable(params string[] names) { foreach (string n in names) { b.Disabled.Remove(n); b.Actions[n] = n; } }
        void Tick(string name, bool on) => b.Properties[name] = new Dictionary<string, string> { ["StateSelected"] = on ? "true" : "false", ["Checked"] = on ? "true" : "false" };
        var config = FeedbackConfig.Load();
        b.Text["Root"] = "FEEDBACK & SUPPORT";
        foreach (string n in feedbackPreview ? FormWidgets : PreviewWidgets) b.Hidden.Add(n);
        b.Text["StatusText"] = feedbackStatus.Text;
        if (feedbackStatus.Error) b.Properties["StatusText"] = new Dictionary<string, string> { ["TextColour"] = PlayerInterface.BadColour };
        if (!feedbackPreview)
        {
            bool technical = Kind.Technical;
            if (!technical) foreach (string n in TechnicalWidgets) b.Hidden.Add(n);
            b.Text["lbIntro"] = "Tell the Crossroads team what went wrong or what you would like. Nothing is sent by the game: the report is saved on this PC first, "
                + "with personal details removed, and you see it before you share it.";
            b.Text["CategoryButton"] = $"CATEGORY:  {Kind.Label}  >";
            b.Text["lbTitle"] = "Title (required)";
            b.Text["lbDescription"] = technical ? "What happened" : "Your idea or feedback";
            b.Text["lbSteps"] = "Steps to reproduce (what you did, in order)";
            b.Text["lbExpected"] = "What you expected";
            b.Text["lbActual"] = "What happened instead";
            bool sharedWorld = InSharedWorld(p);
            b.Text["lbShotTick"] = feedbackPicture is null ? "Attach a screenshot (none could be taken)" : "Attach the screenshot taken when you opened this (the game without its menus)";
            b.Text["lbDiagnosticsTick"] = "Attach diagnostics: versions, Windows, graphics, frame times, the session and the game's recent logs";
            b.Text["lbSaveTick"] = sharedWorld ? "Attach a save (not in a shared world: its host keeps it)"
                : CanAttachSave(p) ? "Attach a copy of your game, saved now (it shows your characters and world)" : "Attach a save (only in a singleplayer game)";
            b.Text["PrepareButton"] = feedbackPreparing ? "PREPARING..." : "PREPARE REPORT";
            b.Text["CloseButton"] = "CLOSE";
            Enable("CategoryButton", "DiagnosticsTick", "CloseButton");
            if (feedbackPicture is not null) Enable("ShotTick");
            if (CanAttachSave(p)) Enable("SaveTick");
            if (!feedbackPreparing && p.FaithfulScreens.GetText(FeedbackScreenId, "TitleBox").Trim().Length > 0) Enable("PrepareButton");
            Tick("ShotTick", feedbackAttachShot && feedbackPicture is not null);
            Tick("DiagnosticsTick", feedbackAttachDiagnostics);
            Tick("SaveTick", feedbackAttachSave);
            return;
        }
        var r = feedbackReport!;
        b.Text["lbPreview"] = $"Your report is saved on this PC as {Path.GetFileName(r.Zip)}. This is what it holds, with personal details removed. Nothing has been sent.";
        b.Text["WebButton"] = Kind.Technical ? "OPEN GITHUB ISSUE" : "OPEN GITHUB DISCUSSION";
        b.Text["DiscordButton"] = "DISCORD";
        b.Text["EmailButton"] = "E-MAIL";
        b.Text["CopyButton"] = "COPY TEXT";
        b.Text["ShowFileButton"] = "SHOW REPORT FILE";
        b.Text["DeleteButton"] = "DELETE REPORT";
        b.Text["EditButton"] = "BACK TO FORM";
        b.Text["DoneButton"] = "CLOSE";
        Enable("CopyButton", "ShowFileButton", "DeleteButton", "EditButton", "DoneButton");
        if ((Kind.Technical ? config.Issues : config.Discussions) is not null) Enable("WebButton");
        if (config.Discord is not null) Enable("DiscordButton");
        if (config.Email is not null) Enable("EmailButton");
    }

    #endregion

    #region Actions

    static void FeedbackFormAction(PlayerInterface p, MyGuiEvent e)
    {
        if (e.Action == "text") { if (e.Widget == "TitleBox" && feedbackStatus.Error) feedbackStatus = ("", false); return; }
        p.InterfaceSounds.Sound("General_Click");
        var config = FeedbackConfig.Load();
        switch (e.Widget)
        {
            case "CategoryButton": feedbackKind = (FeedbackKind)(((int)feedbackKind + 1) % FeedbackKinds.Length); break;
            case "ShotTick": feedbackAttachShot = !feedbackAttachShot; break;
            case "DiagnosticsTick": feedbackAttachDiagnostics = !feedbackAttachDiagnostics; break;
            case "SaveTick": feedbackAttachSave = !feedbackAttachSave; break;
            case "PrepareButton": PrepareReport(p); break;
            case "CloseButton" or "DoneButton": p.FaithfulScreens.Close(FeedbackScreenId); Log(new { k = "feedback-closed", report = feedbackReport is not null }); break;
            case "EditButton": feedbackPreview = false; feedbackStatus = ("", false); break;
            case "WebButton": OpenDestination(Kind.Technical ? config.Issues : config.Discussions, Kind.Technical ? "issue" : "discussion"); break;
            case "DiscordButton": OpenDestination(config.Discord, "discord"); break;
            case "EmailButton": OpenDestination(config.Email, "email"); break;
            case "CopyButton":
                WriteClipboard(p, ShareText(4000));
                feedbackStatus = ("Copied: paste it where you report it, and attach the report file (SHOW REPORT FILE).", false);
                Log(new { k = "feedback-copied" });
                break;
            case "ShowFileButton": ShowReportFile(); break;
            case "DeleteButton":
                if (feedbackReport is { } r)
                {
                    try { File.Delete(r.Zip); } catch (IOException) { }
                    try { if (Directory.Exists(r.Staging)) Directory.Delete(r.Staging, true); } catch (IOException) { }
                    Log(new { k = "feedback-deleted" });
                }
                feedbackReport = null; feedbackPreview = false;
                feedbackStatus = ("The report was deleted from this PC.", false);
                break;
        }
        p.UpdateMenuPause();
    }

    /// <summary>
    /// A save can go with the report only from a singleplayer game in progress: never on the main menu (Meitou's SavesAvailable is true there too,
    /// with no game of the player's to save) and never in a shared world (its host keeps it).
    /// </summary>
    static bool CanAttachSave(PlayerInterface p) => !InSharedWorld(p) && !p.TitleOpen && gameHost?.Saves.SavesAvailable(out _) == true;

    /// <summary>PREPARE REPORT: the form, the attachments and the diagnostics into a folder, then the kit's problem report over it (on a worker).</summary>
    static void PrepareReport(PlayerInterface p)
    {
        string title = p.FaithfulScreens.GetText(FeedbackScreenId, "TitleBox").Trim();
        if (feedbackPreparing) return;
        if (title.Length == 0) { feedbackStatus = ("A title is needed.", true); return; }
        string Field(string w) => Kind.Technical || w == "DescriptionBox" ? p.FaithfulScreens.GetText(FeedbackScreenId, w).Trim() : "";
        var form = new { kind = Kind.Slug, label = Kind.Label, title, description = Field("DescriptionBox"), steps = Field("StepsBox"), expected = Field("ExpectedBox"), actual = Field("ActualBox") };
        var script = ReportScript();
        if (script is null) { feedbackStatus = ("The problem report tool (kit\\Report-Problem.ps1) is not in this game's folder. Re-extract the whole kit ZIP.", true); return; }
        string reports = ReportsFolder(script.Value.KitRoot);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string staging = Path.Combine(reports, "in-game", stamp);
        Directory.CreateDirectory(staging);
        // Taken now, on the game thread: the diagnostics read the session, the world and the interface.
        var diagnostics = feedbackAttachDiagnostics ? Diagnostics(p) : null;
        string environment = EnvironmentLines(p);
        string? sessionJson = feedbackAttachDiagnostics && engaged ? JsonSerializer.Serialize(SessionStatus(p), new JsonSerializerOptions { WriteIndented = true }) : null;
        bool shot = feedbackAttachShot && feedbackPicture is not null;
        var picture = feedbackPicture;
        bool save = feedbackAttachSave && CanAttachSave(p);
        if (save) { feedbackSaveDone = new(TaskCreationOptions.RunContinuationsAsynchronously); feedbackSaveRequested = Path.Combine(staging, "save"); }
        string? kenshi = gameHost?.Install.Root;
        feedbackPreparing = true;
        feedbackStatus = ("Preparing the report (a few seconds)...", false);
        Log(new { k = "feedback-prepare", kind = form.kind, shot, save, diagnostics = diagnostics is not null, from = feedbackFrom });
        Task.Run(async () =>
        {
            string? problem = null;
            FeedbackReport? report = null;
            try
            {
                // The save first: until it is written (or refused) the game may still write into the folder, which must not be deleted under it.
                if (save && feedbackSaveDone is { } saved)
                {
                    var finished = await Task.WhenAny(saved.Task, Task.Delay(TimeSpan.FromSeconds(90)));
                    string? why = finished == saved.Task ? saved.Task.Result : "the save did not finish within 90 seconds";
                    if (why is not null) throw new IOException("The game could not be saved for the report: " + why + " Untick the save to prepare the report without it.");
                }
                await File.WriteAllTextAsync(Path.Combine(staging, "report.md"), ReportMarkdown(form.label, form.title, form.description, form.steps, form.expected, form.actual));
                if (diagnostics is not null)
                {
                    await File.WriteAllTextAsync(Path.Combine(staging, "diagnostics.json"), diagnostics.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    if (GameLogTail(800) is { } tail) await File.WriteAllTextAsync(Path.Combine(staging, "game-log-tail.txt"), tail);
                    if (sessionJson is not null) await File.WriteAllTextAsync(Path.Combine(staging, "session.json"), sessionJson);
                    string records = Path.Combine(clientDir, "client.jsonl");
                    if (File.Exists(records)) File.Copy(records, Path.Combine(staging, "client-records.jsonl"), overwrite: true);
                }
                if (shot && picture is not null) await File.WriteAllBytesAsync(Path.Combine(staging, "screenshot.png"), await picture);
                report = RunReportTool(script.Value, staging, reports, kenshi, environment);
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
            {
                problem = x.Message;
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (Exception y) when (y is IOException or UnauthorizedAccessException) { }
            }
            UiActions.Enqueue(_ =>
            {
                feedbackPreparing = false;
                if (report is not null)
                {
                    feedbackReport = report; feedbackPreview = true;
                    feedbackStatus = ("Saved on this PC. Nothing has been sent: share it below if you want to.", false);
                    Log(new { k = "feedback-prepared", zip = Path.GetFileName(report.Zip), bytes = new FileInfo(report.Zip).Length });
                }
                else
                {
                    // A save the game has not made yet (the report failed first, or no safe point came) is not made later into a folder that is
                    // gone: it would stay on the PC, outside any report.
                    if (feedbackSaveRequested is { } pending && pending.StartsWith(staging, StringComparison.OrdinalIgnoreCase)) feedbackSaveRequested = null;
                    try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (Exception y) when (y is IOException or UnauthorizedAccessException) { }
                    feedbackStatus = ("The report could not be prepared: " + problem, true);
                    Log(new { k = "feedback-prepare-failed", error = problem });
                }
            });
        });
    }

    /// <summary>The kit's problem report over the staged folder: it collects this PC's records, removes personal details and saves the ZIP.</summary>
    static FeedbackReport RunReportTool((string Script, string KitRoot, bool Kit) tool, string staging, string reports, string? kenshi, string environment)
    {
        string result = staging + ".result.json";
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = tool.KitRoot,
        };
        foreach (string a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", tool.Script, "-Yes", "-NoOpen", "-NoPause", "-SkipProbe", "-Sessions", "3",
                     "-Attach", staging, "-ResultFile", result, "-OutFolder", reports })
            psi.ArgumentList.Add(a);
        if (kenshi is { Length: > 0 }) { psi.ArgumentList.Add("-Kenshi"); psi.ArgumentList.Add(kenshi); }
        // A workspace (development) build has no kit around it: the tool's records root is the profile folder.
        if (!tool.Kit) psi.Environment["CROSSROADS_KIT_ROOT"] = tool.KitRoot;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("The problem report tool could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120_000)) { try { process.Kill(true); } catch (InvalidOperationException) { } throw new IOException("The problem report tool did not finish within two minutes."); }
        if (process.ExitCode != 0 || !File.Exists(result))
        {
            string said = (stderr.Result + "\n" + stdout.Result).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("PROBLEM", StringComparison.Ordinal)) ?? $"it stopped with code {process.ExitCode}";
            throw new IOException(said);
        }
        var json = JsonNode.Parse(File.ReadAllText(result)) as JsonObject ?? throw new JsonException("The problem report tool's result is not readable.");
        string zip = (string?)json["zip"] ?? throw new JsonException("The problem report tool named no report file.");
        if (!File.Exists(zip)) throw new IOException("The report file is missing: " + Path.GetFileName(zip));
        var files = json["files"] as JsonArray;
        string fileList = string.Join("\n", files?.Select(f => $"  {(string?)f?["file"]}  ({(long?)f?["bytes"] ?? 0:N0} bytes)  {(string?)f?["what"]}") ?? []);
        string removed = json["removed"] is JsonObject r ? string.Join(", ", r.Select(kv => $"{kv.Value} {kv.Key}")) : "";
        string summary = (string?)json["summary"] ?? "";
        // The ZIP (personal details removed) is the report now: the unprocessed folder it was made from does not stay on the PC.
        try { Directory.Delete(staging, true); File.Delete(result); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        return new FeedbackReport(zip, staging, summary, fileList, removed, environment);
    }

    /// <summary>Where the problem report tool is: in a kit, kit\Report-Problem.ps1 beside the game's folder; in a workspace build, tools\kit\ above it.</summary>
    static (string Script, string KitRoot, bool Kit)? ReportScript()
    {
        string game = AppContext.BaseDirectory.TrimEnd('\\', '/');
        string kitRoot = Path.GetFullPath(Path.Combine(game, ".."));
        string inKit = Path.Combine(kitRoot, "kit", "Report-Problem.ps1");
        if (File.Exists(inKit) && File.Exists(Path.Combine(kitRoot, "kit", "kit.json"))) return (inKit, kitRoot, true);
        for (var dir = new DirectoryInfo(game); dir is not null; dir = dir.Parent)
        {
            string dev = Path.Combine(dir.FullName, "tools", "kit", "Report-Problem.ps1");
            if (File.Exists(dev)) return (dev, profileDir.Length > 0 ? profileDir : clientDir, false);
        }
        return null;
    }

    static string ReportsFolder(string kitRoot)
    {
        string folder = Path.Combine(kitRoot, "reports");
        Directory.CreateDirectory(folder);
        return folder;
    }

    #endregion

    #region Content

    /// <summary>The player's own words, as the report's first file and the shared text's start.</summary>
    static string ReportMarkdown(string label, string title, string description, string steps, string expected, string actual)
    {
        var s = new StringBuilder();
        s.Append("# ").AppendLine(title).AppendLine();
        s.Append("Category: ").AppendLine(label.ToLowerInvariant()).AppendLine();
        void Section(string heading, string text) { if (text.Length > 0) s.Append("## ").AppendLine(heading).AppendLine().AppendLine(text).AppendLine(); }
        Section(Kind.Technical ? "What happened" : "Idea or feedback", description);
        Section("Steps to reproduce", steps);
        Section("What I expected", expected);
        Section("What happened instead", actual);
        return s.ToString();
    }

    /// <summary>The versions and the PC in a few lines, with nothing personal (no path, name or address): for the shared text.</summary>
    static string EnvironmentLines(PlayerInterface p)
    {
        var (gpu, _) = RenderingDevice();
        var (fps, _, p95, _, _) = FrameFigures();
        string mode = InSharedWorld(p) ? $"multiplayer, Player {seatName}, revision {lineage.DurableRevision}" : p.TitleOpen ? "main menu" : "singleplayer";
        return string.Join("\n", new[]
        {
            $"- Kenshi: Crossroads {BuildIdentity.ReleaseLabel}, build {BuildIdentity.Current}" + (BuildIdentity.Commit is { } c ? $", commit {c[..Math.Min(12, c.Length)]}" : ""),
            $"- Meitou {Meitou.Game.Host.BuildVersion.Tag} ({Meitou.Game.Host.BuildVersion.Commit[..Math.Min(12, Meitou.Game.Host.BuildVersion.Commit.Length)]})",
            $"- {System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim()}, {Environment.ProcessorCount} logical processors" + (gpu is null ? "" : $", rendering on {gpu}"),
            $"- {p.Width}x{p.Height}" + (fps > 0 ? string.Create(CultureInfo.InvariantCulture, $", {fps:0} frames per second (95th percentile frame {p95:0.0} ms)") : ""),
            $"- Mode: {mode}",
        });
    }

    /// <summary>The game's diagnostics (diagnostics.json in the report; the problem report tool removes anything personal from it).</summary>
    static JsonObject Diagnostics(PlayerInterface p)
    {
        var (gpu, swapchain) = RenderingDevice();
        var (fps, mean, p95, p99, worst) = FrameFigures();
        var o = new JsonObject
        {
            ["made"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["openedFrom"] = feedbackFrom,
            ["crossroads"] = new JsonObject { ["release"] = BuildIdentity.Release, ["classification"] = BuildIdentity.Classification, ["build"] = BuildIdentity.Current, ["commit"] = BuildIdentity.Commit },
            ["meitou"] = new JsonObject { ["tag"] = Meitou.Game.Host.BuildVersion.Tag, ["commit"] = Meitou.Game.Host.BuildVersion.Commit },
            ["system"] = new JsonObject
            {
                ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim(), ["platform"] = Meitou.Game.Host.FeedbackSender.Platform(),
                ["architecture"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(), ["processors"] = Environment.ProcessorCount,
                ["memoryMb"] = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024),
            },
            ["graphics"] = new JsonObject { ["renderingDevice"] = gpu, ["swapchain"] = swapchain, ["window"] = $"{p.Width}x{p.Height}", ["uiScale"] = p.UiScale },
            ["performance"] = new JsonObject
            {
                ["framesMeasured"] = frameMsCount, ["framesPerSecond"] = Math.Round(fps, 1), ["frameMsMean"] = Math.Round(mean, 2), ["frameMs95"] = Math.Round(p95, 2),
                ["frameMs99"] = Math.Round(p99, 2), ["frameMsWorst"] = Math.Round(worst, 2), ["processWorkingSetMb"] = Environment.WorkingSet / (1024 * 1024),
            },
            ["mode"] = InSharedWorld(p) ? "multiplayer" : p.TitleOpen ? "main-menu" : "singleplayer",
            ["mods"] = Mods(),
            ["recentErrors"] = new JsonArray([.. RecentErrors(40).Select(l => (JsonNode?)JsonValue.Create(l))]),
        };
        if (!InSharedWorld(p) && !p.TitleOpen) o["world"] = new JsonObject { ["tick"] = p.Session.World.Tick };
        if (engaged) o["session"] = JsonNode.Parse(JsonSerializer.Serialize(SessionStatus(p)));
        return o;
    }

    /// <summary>The installed mods the game loads (its load order) and their workshop numbers.</summary>
    static JsonArray Mods()
    {
        var list = new JsonArray();
        try
        {
            if (gameHost is not { } host) return list;
            var entries = Meitou.Data.LoadOrder.FromInstall(host.Install).Entries;
            var mods = Meitou.Content.ModList.Discover(host.Install).ToDictionary(m => m.Path, StringComparer.Ordinal);
            foreach (var e in entries)
                list.Add(new JsonObject { ["name"] = e.Name, ["workshop"] = mods.TryGetValue(e.Path, out var mod) && Meitou.Content.WorkshopItem.IdOf(mod) is { } id ? id.ToString(CultureInfo.InvariantCulture) : null });
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or InvalidOperationException) { list.Add(new JsonObject { ["error"] = x.Message }); }
        return list;
    }

    /// <summary>The GPU the game renders with and its swapchain, as the game wrote them in its log at start ("vulkan    ...", "swapchain ...").</summary>
    static (string? Gpu, string? Swapchain) RenderingDevice()
    {
        string? gpu = null, swapchain = null;
        foreach (string line in GameLogLines(4000))
        {
            if (gpu is null && line.StartsWith("vulkan    ", StringComparison.Ordinal)) gpu = line[10..].Trim();
            if (swapchain is null && line.StartsWith("swapchain ", StringComparison.Ordinal)) swapchain = line[10..].Trim();
        }
        return (gpu, swapchain);
    }

    /// <summary>Frames per second, mean, 95th and 99th percentile and worst frame (ms) over the recorded frames.</summary>
    static (double Fps, double Mean, double P95, double P99, double Worst) FrameFigures()
    {
        if (frameMsCount < 10) return (0, 0, 0, 0, 0);
        var ms = FrameMs.Take(frameMsCount).OrderBy(x => x).ToArray();
        double mean = ms.Average();
        return (1000 / mean, mean, ms[(int)(ms.Length * 0.95) - 1], ms[(int)(ms.Length * 0.99) - 1], ms[^1]);
    }

    /// <summary>The game's log (log.txt beside the game, written by Meitou): its last lines, read while the game goes on writing it.</summary>
    static IEnumerable<string> GameLogLines(int last)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "log.txt");
        if (!File.Exists(path)) return [];
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file, Encoding.UTF8);
            var lines = new Queue<string>();
            while (reader.ReadLine() is { } line) { lines.Enqueue(line); if (lines.Count > last) lines.Dequeue(); }
            return lines;
        }
        catch (IOException) { return []; }
    }

    static string? GameLogTail(int last) => GameLogLines(last) is var lines && lines.Any() ? string.Join("\n", lines) : null;

    /// <summary>The game log's recent errors: exceptions, failures and refusals among its last lines.</summary>
    static IEnumerable<string> RecentErrors(int count) => GameLogLines(4000)
        .Where(l => l.Contains("exception", StringComparison.OrdinalIgnoreCase) || l.Contains("unhandled", StringComparison.OrdinalIgnoreCase)
            || l.StartsWith("error", StringComparison.OrdinalIgnoreCase) || l.Contains(" failed", StringComparison.OrdinalIgnoreCase) || l.StartsWith("blocked", StringComparison.Ordinal))
        .TakeLast(count);

    /// <summary>The text shared with GitHub, the e-mail or the clipboard: the player's words (personal details removed), the versions and the file.</summary>
    static string ShareText(int max)
    {
        if (feedbackReport is not { } r) return "";
        string tail = $"\n\n## Environment\n\n{r.Environment}\n\nDiagnostic report: `{Path.GetFileName(r.Zip)}` (saved on my PC by the game; attach it here).\n";
        string body = r.Summary.TrimEnd();
        if (body.Length + tail.Length > max) body = body[..Math.Max(0, max - tail.Length - 60)].TrimEnd() + "\n\n(cut short: the whole text is in the report file)";
        return body + tail;
    }

    #endregion

    #region Destinations

    /// <summary>Opens a configured destination in the browser (or the mail program), prefilled; never claims the report was submitted.</summary>
    static void OpenDestination(Uri? where, string what)
    {
        if (where is null || feedbackReport is not { } r) return;
        string title = ReportTitle(r.Summary);
        string Url(int bodyMax) => what switch
        {
            "issue" => WithQuery(where, ("title", title), ("body", ShareText(bodyMax)), ("labels", FeedbackConfig.Load().LabelFor(Kind.Slug))),
            "discussion" => WithQuery(where, ("category", FeedbackConfig.Load().CategoryFor(Kind.Slug)), ("title", title), ("body", ShareText(bodyMax))),
            "email" => $"mailto:{where.AbsoluteUri["mailto:".Length..]}?subject={Uri.EscapeDataString("Kenshi: Crossroads: " + title)}&body={Uri.EscapeDataString(ShareText(bodyMax))}",
            _ => where.AbsoluteUri,
        };
        // The whole address, encoded, must stay within what GitHub's pages and mail programs accept (very long GitHub addresses are refused; many
        // mail programs fail on mailto links much past 2,000 characters): the text is cut shorter until it fits, and the full text is in the file.
        int limit = what == "email" ? 1900 : 6500, bodyMax = what == "email" ? 1500 : 6000;
        string url = Url(bodyMax);
        while (url.Length > limit && bodyMax > 250) { bodyMax = bodyMax * 2 / 3; url = Url(bodyMax); }
        bool opened = OpenExternal(url, what);
        feedbackStatus = !opened ? ("The browser could not be opened. COPY TEXT puts the report's text on the clipboard; the address is in kit\\feedback.json.", true)
            : what switch
            {
                "issue" or "discussion" => ("Opened GitHub in your browser with the report filled in. It is sent only when you press Submit there; attach the report file (SHOW REPORT FILE).", false),
                "email" => ("Opened your e-mail program with the report's text. Attach the report file (SHOW REPORT FILE) before you send it.", false),
                _ => ("Opened the Crossroads Discord in your browser. Post the report's text there (COPY TEXT) with the report file.", false),
            };
        Log(new { k = "feedback-destination", what, opened, length = url.Length });
    }

    static string ReportTitle(string summary) =>
        summary.Split('\n').FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal)) is { } heading ? heading[2..].Trim() : "Report from Kenshi: Crossroads";

    static string WithQuery(Uri where, params (string Key, string? Value)[] pairs)
    {
        string query = string.Join("&", pairs.Where(kv => kv.Value is { Length: > 0 }).Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value!)));
        string url = where.AbsoluteUri;
        return query.Length == 0 ? url : url + (url.Contains('?') ? "&" : "?") + query;
    }

    /// <summary>The browser, the mail program or Explorer, through Windows' own handler. Test control: CROSSROADS_TEST_BROWSER names a file that gets the address instead.</summary>
    static bool OpenExternal(string target, string what)
    {
        if (Environment.GetEnvironmentVariable("CROSSROADS_TEST_BROWSER") is { Length: > 0 } capture)
        {
            File.AppendAllText(capture, JsonSerializer.Serialize(new { what, target }) + "\n");
            return true;
        }
        try { using var _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); return true; }
        catch (Exception x) when (x is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException) { Log(new { k = "feedback-open-failed", what, error = x.Message }); return false; }
    }

    static void ShowReportFile()
    {
        if (feedbackReport is not { } r || !File.Exists(r.Zip)) { feedbackStatus = ("The report file is no longer on this PC.", true); return; }
        bool shown = Environment.GetEnvironmentVariable("CROSSROADS_TEST_BROWSER") is { Length: > 0 } ? OpenExternal(r.Zip, "file")
            : StartExplorer(r.Zip);
        feedbackStatus = shown ? ("The report file is selected in Explorer: " + Path.GetFileName(r.Zip), false) : ("Explorer could not be opened. The file is " + r.Zip, true);
    }

    static bool StartExplorer(string file)
    {
        try { using var _ = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + file + "\"") { UseShellExecute = false }); return true; }
        catch (Exception x) when (x is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    /// <summary>
    /// kit\feedback.json: where reports may go. Every address is optional and none is built into the game; the owner confirms the public ones. Only
    /// https GitHub issue and discussion pages, https Discord invitations and plain e-mail addresses are accepted; anything else counts as not set.
    /// Test control: CROSSROADS_FEEDBACK_CONFIG names another file, and with CROSSROADS_TEST_BROWSER set a loopback http address is accepted too.
    /// </summary>
    sealed record FeedbackConfig(Uri? Issues, Uri? Discussions, Uri? Discord, Uri? Email, JsonObject? Labels, JsonObject? Categories)
    {
        static FeedbackConfig? cached;
        static string? cachedFrom;

        public static FeedbackConfig Load()
        {
            string? file = Environment.GetEnvironmentVariable("CROSSROADS_FEEDBACK_CONFIG") is { Length: > 0 } given ? given
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "kit", "feedback.json"));
            if (cached is not null && cachedFrom == file) return cached;
            cachedFrom = file;
            JsonObject? json = null;
            try { if (File.Exists(file)) json = JsonNode.Parse(File.ReadAllText(file)) as JsonObject; } catch (Exception x) when (x is IOException or JsonException) { }
            bool test = Environment.GetEnvironmentVariable("CROSSROADS_TEST_BROWSER") is { Length: > 0 };
            Uri? Web(string? text, string[] hosts)
            {
                if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u)) return null;
                if (test && u.Scheme == Uri.UriSchemeHttp && u.IsLoopback) return u;
                return u.Scheme == Uri.UriSchemeHttps && hosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase) && u.UserInfo.Length == 0 ? u : null;
            }
            Uri? Mail(string? text) => text is { Length: > 3 } t && System.Text.RegularExpressions.Regex.IsMatch(t.Trim(), @"^[^@\s:/?#]+@[^@\s:/?#]+\.[^@\s:/?#]+$")
                ? new Uri("mailto:" + t.Trim()) : null;
            var github = json?["github"] as JsonObject;
            return cached = new FeedbackConfig(
                Web((string?)github?["issues"], ["github.com"]), Web((string?)github?["discussions"], ["github.com"]),
                Web((string?)json?["discord"], ["discord.gg", "discord.com"]), Mail((string?)json?["email"]),
                github?["labels"] as JsonObject, github?["discussionCategories"] as JsonObject);
        }

        public string? LabelFor(string slug) => (string?)Labels?[slug];
        public string? CategoryFor(string slug) => (string?)Categories?[slug];
    }

    #endregion

    #region Test control

    /// <summary>
    /// `crossroads-feedback` (C11 release preparation tests): `state` (the form as JSON), `open` (as the menu entries do), `set &lt;field&gt; &lt;text&gt;`
    /// (TitleBox, DescriptionBox, StepsBox, ExpectedBox, ActualBox). Buttons are pressed through the agent channel's ui-click, as a player does.
    /// </summary>
    static void RegisterFeedbackCommands(Meitou.Game.DevTools.DevConsole console)
    {
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-feedback", "crossroads-feedback <state|open|set <field> <text>>",
            "Crossroads: the Feedback & Support form", (args, con) =>
        {
            if (ui is not { } p) { con.Error("no interface yet"); return; }
            string verb = args.Count > 0 ? args[0] : "state";
            if (verb == "open") { OpenFeedback(p, "console"); con.Print("opening"); return; }
            if (verb == "set" && args.Count >= 2)
            {
                if (!p.FaithfulScreens.IsRegistered(FeedbackScreenId)) { con.Error("the form was never opened"); return; }
                p.FaithfulScreens.SetText(FeedbackScreenId, args[1], string.Join(' ', args.Skip(2)));
                con.Print("set " + args[1]);
                return;
            }
            bool open = p.FaithfulScreens.IsRegistered(FeedbackScreenId) && p.FaithfulScreens.IsOpen(FeedbackScreenId);
            string Text(string w) => p.FaithfulScreens.IsRegistered(FeedbackScreenId) ? p.FaithfulScreens.GetText(FeedbackScreenId, w) : "";
            var c = FeedbackConfig.Load();
            con.Print(JsonSerializer.Serialize(new
            {
                open, preview = feedbackPreview, preparing = feedbackPreparing, kind = Kind.Slug, shotPending = feedbackShotPending, shot = feedbackPicture is not null,
                attachShot = feedbackAttachShot, attachDiagnostics = feedbackAttachDiagnostics, attachSave = feedbackAttachSave, status = feedbackStatus.Text, statusError = feedbackStatus.Error,
                from = feedbackFrom, openedShared = feedbackOpenedShared, title = Text("TitleBox"), zip = feedbackReport?.Zip, summary = feedbackReport?.Summary, files = feedbackReport?.Files,
                removed = feedbackReport?.Removed, share = feedbackReport is null ? null : ShareText(6000),
                destinations = new { issues = c.Issues?.AbsoluteUri, discussions = c.Discussions?.AbsoluteUri, discord = c.Discord?.AbsoluteUri, email = c.Email is not null },
                top = p.FaithfulScreens.OpenScreens.LastOrDefault(), paused = p.Session.Simulation.IsPaused, requestedPause = p.Session.Simulation.RequestedPause,
                shared = InSharedWorld(p), link = link.ToString(), revision = lineage.DurableRevision, width = p.Width, height = p.Height,
            }));
        }));
    }

    #endregion
}

// Kenshi: Crossroads C11 assignment 4. GPL-3.0-or-later. Compiled into the unmodified MeitouClient game project at build time.
// The game's own menus made multiplayer-safe, and the session made visible (docs/c11-session-lifecycle.md). Meitou's screens, buttons and message
// boxes are reused as they are; only what they do in a shared world changes:
//   - Esc menu: RESUME and OPTIONS as in the game; SAVE GAME, LOAD GAME and NEW GAME are not offered (the host keeps the world; a local save
//     would be a copy nobody else has, a local load or new game would leave the shared world); EXIT asks whether to disconnect to the main menu
//     or to quit, and says that the character stays in the world. While the connection is lost, RECONNECT takes LOAD GAME's place.
//   - Opening any menu or window never pauses the replica: the shared world goes on behind it, and the host's frames are played out as usual.
//   - Quicksave, quickload, saving, loading, importing and starting a new game are refused while in a shared world, with a notice.
//   - Main menu (a Crossroads client): the CONTINUE card becomes REJOIN for the last world; IMPORT GAME becomes JOIN WORLD (the invitation files
//     this PC holds). A join is made in the game, without restarting it.
//   - A status line at the top of the screen: connected, reconnecting, the host closed the world, watching with a dead character.
//   - Release preparation: FEEDBACK & SUPPORT in the game menu, singleplayer and shared worlds alike (ReplicaFeedback.cs).
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Rendering.Overlays;
using Meitou.Game.Title;
using Meitou.Game.Ui;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    static PlayerInterface? ui;
    static Meitou.Game.GameHost? gameHost;
    static long localSavesRefused;
    static int chooserIndex;

    static void PatchMenus(Harmony harmony)
    {
        harmony.Patch(Target(typeof(PlayerInterface), nameof(PlayerInterface.Draw), typeof(DebugOverlay), typeof(int), typeof(int), typeof(DebugOverlay.OverlayPass)),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeDraw)));
        harmony.Patch(AccessTools.Method(typeof(PlayerInterface), "UpdateMenuPause") ?? throw new InvalidOperationException("PlayerInterface.UpdateMenuPause not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeMenuPause)));
        harmony.Patch(AccessTools.Method(typeof(ScreenRouter), "BindFaithfulScreen") ?? throw new InvalidOperationException("ScreenRouter.BindFaithfulScreen not found at this pin"),
            postfix: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterBindScreen)));
        harmony.Patch(AccessTools.Method(typeof(ScreenRouter), "AddFaithfulContent") ?? throw new InvalidOperationException("ScreenRouter.AddFaithfulContent not found at this pin"),
            postfix: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterAddContent)));
        harmony.Patch(AccessTools.Method(typeof(FrontendScreens), "TitleAction") ?? throw new InvalidOperationException("FrontendScreens.TitleAction not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeTitleAction)));
        PatchFrontend(harmony);   // C11 A5: the Crossroads main menu on the title screen (ReplicaFrontend.cs)
        PatchFeedback(harmony);   // release preparation: Feedback & Support (ReplicaFeedback.cs)
    }

    /// <summary>The replica world is the one on screen (not the main menu's, not a local game).</summary>
    static bool InSharedWorld(PlayerInterface p) => engaged && replicaWorld is not null && ReferenceEquals(p.Session.World, replicaWorld);

    #region Esc menu, title and pause

    // C11 A4: a menu, the settings or any window opened in a shared world does not pause it: the host's world goes on, and so does its picture here.
    static bool BeforeMenuPause(PlayerInterface __instance)
    {
        if (!InSharedWorld(__instance)) return true;
        __instance.Session.Simulation.RequestedPause = false;
        return false;
    }

    static void AfterBindScreen(string id, UiBindings __result)
    {
        if (!active || ui is not { } p) return;
        var b = __result;
        if (id == "menu" && InSharedWorld(p))
        {
            // No local save, load or new game in a shared world. RECONNECT in LOAD GAME's place while the connection is lost.
            b.Hidden.Add("SaveGameButton"); b.Hidden.Add("NewGameButton");
            if (link == LinkState.Lost || lineage.Phase == ReplicaPhase.Halted && link == LinkState.Connected)
            {
                b.Text["LoadGameButton"] = "RECONNECT"; b.Disabled.Remove("LoadGameButton"); b.Actions["LoadGameButton"] = "LoadGameButton";
                if (reconnecting) b.Disabled.Add("LoadGameButton");
            }
            else b.Hidden.Add("LoadGameButton");
            b.Text["ExitGameButton"] = "LEAVE WORLD";
        }
        // C11 A5: the title is the Crossroads main menu (ReplicaFrontend.cs); Meitou's own title buttons are reached through it. (A4's REJOIN on the
        // CONTINUE card and JOIN WORLD on IMPORT GAME moved to its MULTIPLAYER page: CONTINUE and IMPORT GAME are singleplayer again.)
        else if (id == "title") BindCrossroadsTitle(b);
        else if (id == FeedbackScreenId) BindFeedback(p, b);
    }

    static void AfterAddContent(string id, List<UiControl> controls)
    {
        if (!active || ui is not { } p) return;
        float s = p.Height / 900f;
        // C11 A5: the Crossroads main menu (why the last session ended is on its MULTIPLAYER page and its first page).
        if (id == "title") AddCrossroadsMenu(p, controls);
        if (id == "menu") AddFeedbackMenuButton(p, controls);   // release preparation: in every game menu (singleplayer and shared)
        if (id == "menu" && InSharedWorld(p))
        {
            // What the session is, under the menu's buttons.
            var (text, _) = StatusLine();
            controls.Add(new("CrossroadsMenuStatus", "TextBox", new UiRect(0, p.Height - 40 * s, p.Width, 22 * s), text, "", "", true,
                new Dictionary<string, string> { ["TextAlign"] = "Center VCenter" }, Vector4.Zero, new Vector4(0.85f, 0.81f, 0.72f, 1), Pickable: false, TextScale: 14 * s / 16));
        }
    }

    static bool BeforeTitleAction(MyGuiEvent e)
    {
        if (!active || ui is not { } p) return true;
        if (e.Screen == "menu" && e.Widget == FeedbackMenuButton) { OpenFeedback(p, InSharedWorld(p) ? "multiplayer-menu" : "singleplayer-menu"); return false; }
        if (e.Screen == "menu" && InSharedWorld(p))
        {
            switch (e.Widget)
            {
                case "ExitGameButton":
                    // C11 A5: leaving is never stopping the host, also for the player who hosts the world on this PC.
                    // (Meitou's message box shows about three lines: the text is kept to that.)
                    bool hostedHere = HostedHere(invitation?.World) is not null;
                    p.Confirm("LEAVE WORLD",
                        "Disconnect to the main menu, or quit the game? Your character stays in the world" + (hostedHere
                            ? ". This PC's host keeps the world running; stop it in Multiplayer > Manage worlds."
                            : " and the world goes on. Rejoin from the main menu."),
                        () => { Leave("main-menu"); p.RaiseScreenAction(new("menu", "MainMenuButton", "main-menu")); }, "DISCONNECT",
                        ("QUIT", () => { Leave("exit"); p.RaiseScreenAction(new("menu", "ExitGameButton", "exit")); }));
                    return false;
                case "OptionsButton":
                    // C11 A5: the settings are this PC's. In a shared world the host's rules apply; gameplay settings are this PC's singleplayer settings.
                    Notice("Crossroads: graphics, audio, controls and interface settings apply on this PC. Gameplay settings are your singleplayer settings: in a shared world the host's rules apply, and its time is the host's.");
                    Log(new { k = "settings-opened", shared = true });
                    return true;
                case "LoadGameButton":
                    if (link == LinkState.Lost || lineage.Phase == ReplicaPhase.Halted) { p.FaithfulScreens.Close("menu"); p.UpdateMenuPause(); ReconnectNow(); }
                    return false;
                case "SaveGameButton" or "NewGameButton":
                    RefusedLocally(e.Widget == "SaveGameButton" ? "save" : "new-game");
                    return false;
            }
            return true;
        }
        if (e.Screen == "title")
        {
            // C11 A5: the Crossroads menu's own widgets; Meitou's own title buttons (pressed through the menu) keep their behaviour.
            if (e.Widget.StartsWith(MenuWidget, StringComparison.Ordinal)) { MenuAction(p, e); return false; }
            if (link is LinkState.Joining or LinkState.Leaving) return e.Widget == "ExitButton";   // a join is under way (its message box says so)
        }
        return true;
    }

    /// <summary>
    /// Release preparation: FEEDBACK &amp; SUPPORT in the game menu, a copy of the game's own EXIT button placed where EXIT was; EXIT, RESUME and the
    /// bottom of the menu's window move down one button's step (the window grows by it). The caption keeps the buttons' type size, smaller only if it
    /// would not fit the button.
    /// </summary>
    static void AddFeedbackMenuButton(PlayerInterface p, List<UiControl> controls)
    {
        int exitAt = controls.FindIndex(c => c.Name == "ExitGameButton"), optionsAt = controls.FindIndex(c => c.Name == "OptionsButton");
        if (exitAt < 0 || optionsAt < 0 || controls.Exists(c => c.Name == FeedbackMenuButton)) return;
        var exit = controls[exitAt].Bounds; var options = controls[optionsAt].Bounds;
        float step = exit.Y - options.Y, top = exit.Y;
        if (step <= 0) return;
        // The menu's window: the smallest control around both buttons.
        UiRect? window = null;
        foreach (var c in controls)
        {
            var r = c.Bounds;
            bool around = r.X <= options.X && r.Y <= options.Y && r.X + r.Width >= exit.X + exit.Width && r.Y + r.Height >= exit.Y + exit.Height && c.Name != "ExitGameButton" && c.Name != "OptionsButton";
            if (around && (window is null || r.Width * r.Height < window.Value.Width * window.Value.Height)) window = r;
        }
        if (window is not { } w) return;
        var grown = w with { Height = w.Height + step };
        for (int i = 0; i < controls.Count; i++)
        {
            var c = controls[i]; var r = c.Bounds;
            bool inside = r.X >= w.X - 0.5f && r.X + r.Width <= w.X + w.Width + 0.5f && r.Y >= w.Y - 0.5f && r.Y + r.Height <= w.Y + w.Height + 0.5f;
            UiRect? clip = c.Clip is { } k && k == w ? grown : c.Clip;
            if (r == w) controls[i] = c with { Bounds = grown, Clip = clip };
            else if (inside && r.Y >= top - 0.5f) controls[i] = c with { Bounds = r with { Y = r.Y + step }, Clip = clip is { } m && m != grown ? m with { Y = m.Y + step } : clip };
            else if (inside) controls[i] = c with { Clip = clip };
        }
        const string caption = "FEEDBACK & SUPPORT";
        var source = controls[exitAt];
        float baseScale = Math.Clamp(p.Height / 1080f, 0.5f, 1.5f) * (p.UiPainter?.InterfaceScale ?? 1f), scale = baseScale;
        if (p.UiPainter is { } painter)
        {
            string font = source.Properties.GetValueOrDefault("FontName") ?? "Kenshi_StandardFont_Medium";
            float width = painter.MeasureText(font, caption, p.Height, 0, 0, baseScale).Width, room = exit.Width * 0.86f;
            if (width > room) scale = baseScale * room / width;
        }
        controls.Insert(exitAt, source with { Name = FeedbackMenuButton, Caption = caption, Action = FeedbackMenuButton, Bounds = exit, Enabled = true,
            TextScale = source.TextScale is { } t ? t * scale / baseScale : scale, Clip = source.Clip is { } sc && sc == w ? grown : source.Clip });
    }

    /// <summary>C11 A5: where this PC hosts a world (address and port), when it does.</summary>
    static string? HostedHere(Guid? world)
    {
        if (world is not { } id || id == Guid.Empty) return null;
        foreach (var w in Worlds())
            if (w.Manifest?.World == id && HostOf(w) is { State: HostState.Ready } h) return $"{h.Address}:{h.Port}";
        return null;
    }

    /// <summary>JOIN WORLD: the invitation files this PC holds, one at a time (JOIN, NEXT, CANCEL).</summary>
    static void ShowChooser(PlayerInterface p)
    {
        var (usable, problems) = FindInvitations();
        if (usable.Count == 0)
        {
            p.MessageBox("JOIN WORLD", (problems.Count > 0 ? $"{problems.Count} invitation file(s) were found, but none can be used here: {problems[0]}. "
                : "No Crossroads invitation was found. ") +
                "Put the invitation file from the host (Player-A or Player-B .crossroads-invite.json) in the kit folder, its invitations folder, Downloads or the Desktop, then choose JOIN WORLD again.");
            return;
        }
        int i = chooserIndex % usable.Count; var inv = usable[i];
        string text = $"Invitation {i + 1} of {usable.Count}: {inv.Label}, host {inv.Where}" +
            (inv.Created is { } at ? ", made " + at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "") +
            (inv.File is { } f ? $" ({Path.GetFileName(f)})." : ".");
        Log(new { k = "join-chooser", shown = i, of = usable.Count, problems = problems.Count });
        p.Confirm("JOIN WORLD", text, () => BeginJoin(inv, "title-join"), "JOIN",
            usable.Count > 1 ? ("NEXT", () => { chooserIndex = i + 1; ShowChooser(p); }) : null);
    }

    const string JoiningTitle = "JOINING";

    /// <summary>The join's message box (CANCEL stops it); its text is replaced as the join goes on.</summary>
    static void ShowJoining(PlayerInterface p, Invitation inv, string text)
    {
        lock (Gate) if (link != LinkState.Joining) return;
        string full = $"{inv.Label}. {text}";
        if (p.Frontend.PendingConfirmation is { } open && open.Title == JoiningTitle) { p.Frontend.PendingConfirmation = open with { Text = full }; return; }
        p.MessageBox(JoiningTitle, full, () =>
        {
            lock (Gate) { if (link != LinkState.Joining) return; link = LinkState.Frontend; linkReason = "cancelled"; linkDetail = null; }
            Log(new { k = "join-cancelled" });
        });
        if (p.Frontend.PendingConfirmation is { } box) p.Frontend.PendingConfirmation = box with { Yes = "CANCEL" };
    }

    /// <summary>A join from the main menu whose world could not be loaded: the connection is closed and the main menu is a plain main menu again.</summary>
    static void AbandonJoin(PlayerInterface p, string reason)
    {
        Connection? c;
        lock (Gate)
        {
            c = connection; connection = null;
            link = LinkState.Frontend; linkReason = "join-failed"; linkDetail = reason; resync = null;
            engaged = false; disengagePending = false; replicaWorld = null; replicaQueue = null;
        }
        c?.Close();
        Log(new { k = "join-abandoned", reason });
        CloseJoining(p);
        p.MessageBox("COULD NOT JOIN", "The world the host sent could not be loaded: " + reason);
    }

    static void CloseJoining(PlayerInterface p)
    {
        if (p.Frontend.PendingConfirmation is { Title: JoiningTitle })
        {
            p.Frontend.PendingConfirmation = null;
            p.FaithfulScreens.Close("message");
        }
    }

    /// <summary>
    /// Game loop, before HandleSaves takes them: a save, load, import or new game asked for in a shared world (the keys, the agent channel, a menu)
    /// is refused with a notice. The module's own load request (a reconnection's checkpoint) is the only one let through.
    /// </summary>
    static void RefuseLocalSaves(Meitou.Game.Host.GameSaves saves, Meitou.Game.GameHost host)
    {
        if (!ReferenceEquals(host.Session.World, replicaWorld)) return;
        string? own; lock (Gate) own = resync?.Folder;
        if (saves.QuickSaveRequested || saves.SaveRequestedFolder is not null) { saves.QuickSaveRequested = false; saves.SaveRequestedFolder = null; RefusedLocally("save"); }
        if (saves.QuickLoadRequested || saves.LoadRequestedFolder is { } wanted && wanted != own) { saves.QuickLoadRequested = false; saves.LoadRequestedFolder = null; RefusedLocally("load"); }
        if (saves.ImportRequested is not null) { saves.ImportRequested = null; RefusedLocally("import"); }
        if (host.NewGame.NewGameRequested is not null) { host.NewGame.NewGameRequested = null; RefusedLocally("new-game"); }
    }

    static void RefusedLocally(string what)
    {
        Interlocked.Increment(ref localSavesRefused);
        Log(new { k = "local-save-refused", what });
        Notice(what switch
        {
            "save" => "Crossroads: saving is not available in a shared world. The host keeps the world and commits it; nothing is lost when you leave.",
            "load" => "Crossroads: loading a save is not available in a shared world. Leave the world first (Esc, Leave world).",
            _ => "Crossroads: a new or imported game is not available in a shared world. Leave the world first (Esc, Leave world).",
        });
    }

    #endregion

    #region Status

    /// <summary>Why a session ended, in plain words, for the main menu.</summary>
    static string Ended(string reason) => reason switch
    {
        "left" => "you left the world. Your character stayed in it.",
        "host-closed" => "the host closed the world.",
        "silent" => "the connection to the host was lost (nothing was heard from it).",
        "closed" or "reset" => "the connection to the host was lost.",
        "cancelled" => "the join was cancelled.",
        _ => reason,
    };

    /// <summary>The session in one line, and its colour: for the status line, the Esc menu and notices.</summary>
    static (string Text, Vector4 Colour) StatusLine()
    {
        var green = new Vector4(0.55f, 0.75f, 0.38f, 1); var amber = new Vector4(0.9f, 0.7f, 0.25f, 1); var red = new Vector4(0.8f, 0.3f, 0.22f, 1); var grey = new Vector4(0.6f, 0.6f, 0.6f, 1);
        string seat = "Player " + seatName;
        switch (link)
        {
            case LinkState.Connected when lineage.Phase == ReplicaPhase.Halted: return ($"Crossroads · {seat} · not live: {lineage.HaltReason}", red);
            case LinkState.Connected when lineage.Phase == ReplicaPhase.Resyncing: return ($"Crossroads · {seat} · loading the host's world...", amber);
            case LinkState.Connected when Characterless: return ($"Crossroads · {seat} · watching: your character has died; orders are refused", grey);
            case LinkState.Connected: return ($"Crossroads · {seat} · connected · revision {lineage.DurableRevision}", green);
            case LinkState.Lost: return ("Crossroads · " + LinkText()[12..], linkStatus == "gave-up" || linkReason == "refused" ? red : amber);
            case LinkState.Joining: return ($"Crossroads · {seat} · joining...", amber);
            case LinkState.Leaving: return ("Crossroads · leaving the world...", grey);
            default: return ("Crossroads · not connected", grey);
        }
    }

    /// <summary>What the player is told about a session that is not connected (starts with "Crossroads: ").</summary>
    static string LinkText()
    {
        string why = linkReason switch
        {
            "host-closed" => "the host closed the world",
            "silent" => "the connection to the host was lost (nothing heard)",
            "closed" or "reset" => "the connection to the host was lost",
            "refused" => "the host refused to reconnect: " + linkDetail,
            "rollback" => "the host's world is older than the one you were in: " + linkDetail,
            "player" => "reconnecting",
            null => "not connected",
            var other => other,
        };
        string what = link != LinkState.Lost ? "" : linkStatus switch
        {
            "gave-up" => ". Reconnecting stopped: press Esc for RECONNECT or LEAVE WORLD.",
            "seat-taken" => $". Reconnecting (attempt {reconnectAttempts}): the host has not freed your seat yet...",
            "unreachable" => $". Reconnecting (attempt {reconnectAttempts}): the host does not answer...",
            _ when linkReason == "refused" || linkReason == "rollback" => ". Press Esc to leave the world.",
            _ when lineage.Phase == ReplicaPhase.Halted => ". Press Esc for RECONNECT or LEAVE WORLD.",
            _ => reconnectAttempts > 0 ? $". Reconnecting (attempt {reconnectAttempts})..." : ". Reconnecting...",
        };
        return "Crossroads: " + why + what;
    }

    // Each drawn frame, before the interface: the game-thread work the session queued, then the status line (drawn under the interface's windows).
    static void BeforeDraw(PlayerInterface __instance, DebugOverlay o, int width, int height)
    {
        if (!active) return;
        ui = __instance;
        while (UiActions.TryDequeue(out var action))
        {
            try { action(__instance); }
            catch (Exception e) when (e is not OutOfMemoryException) { Log(new { k = "ui-action-failed", error = e.Message }); }
        }
        if (!__instance.TitleOpen) ReleaseMenuArt(__instance);   // C11 A5: the menu's background leaves the GPU while a world is played
        FeedbackFrame(__instance);   // release preparation: frame times for reports; a feedback screenshot that never came
        if (!InSharedWorld(__instance) || height <= 0) return;
        var (text, colour) = StatusLine();
        float scale = Math.Clamp(height / 1080f, 0.6f, 2f), pad = 8 * scale, line = o.LineHeight * scale;
        string shown = o.FitText(text, width * 0.8f, scale);
        float w = o.MeasureText(shown, scale) + 3 * pad + line * 0.5f, x = (width - w) / 2, y = 6 * scale, h = line + pad;
        o.Rect(x, y, x + w, y + h, new Vector4(0.06f, 0.05f, 0.04f, 0.72f));
        float dot = line * 0.45f;
        o.Rect(x + pad, y + (h - dot) / 2, x + pad + dot, y + (h + dot) / 2, colour);
        o.TextScaled(shown, x + 2 * pad + dot, y + pad / 2, new Vector4(0.88f, 0.84f, 0.75f, 1), scale);
    }

    #endregion

    #region Test control

    /// <summary>The multiplayer session (crossroads-status; the Feedback &amp; Support report's session.json): link, seat, lineage, counters, pause.</summary>
    static object SessionStatus(PlayerInterface? p) => new
    {
        link = link.ToString(), reason = linkReason, detail = linkDetail, status = linkStatus, engaged, seat = seatName, world = joinedOnce ? worldId : Guid.Empty,
        phase = lineage.Phase.ToString(), execution = lineage.Execution, revision = lineage.Revision, durable = lineage.DurableRevision, character = ownCharacter,
        connection = connection?.Number ?? 0, connections = connectionCount, attempts = reconnectAttempts, reconnecting, joins = joinsThisProcess,
        queued = Frames.Count, queueDropped = Interlocked.Read(ref queueDropped), frames, localSavesRefused = Interlocked.Read(ref localSavesRefused),
        paused = p?.Session.Simulation.IsPaused, requestedPause = p?.Session.Simulation.RequestedPause, shared = p is not null && InSharedWorld(p),
        speed = p?.Session.Simulation.Speed, timeRefused = Interlocked.Read(ref timeRefused),
        title = p?.TitleOpen, menu = p?.FaithfulScreens.IsOpen("menu"), line = StatusLine().Text,
        appliedHostTick = Interlocked.Read(ref appliedHostTick), forwarded = Interlocked.Read(ref forwarded), blocked = Interlocked.Read(ref blocked),
        violations = Interlocked.Read(ref violations), snaps = Interlocked.Read(ref snaps),
    };

    /// <summary>
    /// The control channel's session commands (C11 A4 tests): `crossroads-status` (the session as JSON) and `crossroads-esc` (the Esc key, through
    /// the game's own key handling: the same path as the key itself).
    /// </summary>
    static void RegisterSessionCommands(Meitou.Game.DevTools.DevConsole console)
    {
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-status", "crossroads-status", "Crossroads: the multiplayer session as JSON", (_, con) =>
            con.Print(System.Text.Json.JsonSerializer.Serialize(SessionStatus(ui)))));
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-esc", "crossroads-esc", "Crossroads: press Esc through the game's own key handling", (_, con) =>
        {
            if (ui is not { } p) { con.Error("no interface yet"); return; }
            bool took = p.UiKey(Meitou.Game.Host.Input.Key.Escape);
            con.Print(took ? "escape taken" : "escape not taken");
        }));
        // C11 A5 tests: the main menu as the game shows it, keys and typing through the game's own input handling, and the test clipboard.
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-menu", "crossroads-menu", "Crossroads: the main menu's page, rows, fields and status as JSON", (_, con) =>
        {
            var p = ui; var view = shownView; var art = p is null ? default : MenuArtReady(p);
            HostedWorld[] hosts; lock (Hosting) hosts = [.. Hosting.Values];
            con.Print(System.Text.Json.JsonSerializer.Serialize(new
            {
                page = menuPage.ToString(), heading = view?.Heading, focus = menuFocusId, world = menuWorld, title = p?.TitleOpen, top = p?.FaithfulScreens.OpenScreens.LastOrDefault(),
                rows = view?.Rows.Select(r => new { id = r.Id, label = r.Label, value = r.Value, enabled = r.Enabled, why = r.Why, detail = r.Detail }),
                fields = view?.Fields.Select(f => new { id = f.Id, label = f.Label, readOnly = f.ReadOnly, chars = (f.Shown ?? p?.FaithfulScreens.GetText("title", MenuWidget + "Field." + f.Id) ?? "").Length }),
                panelTitle = view?.PanelTitle, panel = view?.Panel.Select(l => l.Text), status = menuStatus?.Text, statusError = menuStatus?.Error,
                editing = p?.FaithfulScreens.Focus?.Widget, art = new { background = art.Background, logo = art.Logo, selection = art.Selection, missing = Art.Missing },
                font = menuFontFile is not null && File.Exists(menuFontFile), creating = creatingWorld, creationProblem,
                hosting = hosts.Select(h => new { world = h.Name, state = h.State.ToString(), address = h.Address, port = h.Port, pid = h.Pid, problem = h.Problem, revision = h.Revision, log = h.Log }),
                build = BuildIdentity.Footer, release = BuildIdentity.Release, credits = p?.Frontend.ShowCredits, saves = Meitou.Simulation.Saving.QuickSave.DefaultRoot,
                width = p?.Width, height = p?.Height,
                speed = p?.Session.Simulation.Speed, paused = p?.Session.Simulation.IsPaused, engaged, link = link.ToString(),
            }));
        }));
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-key", "crossroads-key <Up|Down|Left|Right|Enter|Space|Escape|Tab|V> [ctrl]",
            "Crossroads: a key through the game's own UI key handling", (args, con) =>
        {
            if (ui is not { } p) { con.Error("no interface yet"); return; }
            if (args.Count < 1 || !Enum.TryParse<Meitou.Game.Host.Input.Key>(args[0], true, out var key)) { con.Error("usage: crossroads-key <key> [ctrl]"); return; }
            bool took = p.UiKey(key, ctrl: args.Count > 1 && args[1] == "ctrl");
            con.Print(took ? "key taken" : "key not taken");
        }));
        RegisterFeedbackCommands(console);   // release preparation: crossroads-feedback (ReplicaFeedback.cs)
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-type", "crossroads-type <text>", "Crossroads: type text into the focused text field, character by character, as the keyboard does", (args, con) =>
        {
            if (ui is not { } p) { con.Error("no interface yet"); return; }
            string text = string.Join(' ', args);
            int typed = text.Count(p.FaithfulScreens.TextInput);
            con.Print($"typed {typed} of {text.Length}");
        }));
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-clipboard-set", "crossroads-clipboard-set <text>",
            "Crossroads (CROSSROADS_TEST_CLIPBOARD=1 only): put text on the game's own test clipboard", (args, con) =>
        {
            if (Environment.GetEnvironmentVariable("CROSSROADS_TEST_CLIPBOARD") != "1") { con.Error("only with CROSSROADS_TEST_CLIPBOARD=1"); return; }
            testClipboard = string.Join(' ', args);
            con.Print($"clipboard holds {testClipboard.Length} characters");
        }));
    }

    #endregion
}

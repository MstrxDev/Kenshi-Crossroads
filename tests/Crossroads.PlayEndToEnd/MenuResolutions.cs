// Kenshi: Crossroads C11 assignment 6: the main menu at higher window sizes (1440p, 3440x1440 ultrawide, 4K). GPL-3.0-or-later.
// One main-menu client per size. Each records the size the game's frame actually got: the window is asked for with --size, and Windows keeps a
// game window within the display (on this desktop's 1920x1080 display it got 1924x1061 for every size asked, run 20261126-070804). So on a smaller
// display this checks that an oversize request is handled (the menu laid out for the frame it got); a frame larger than the display, where one is
// granted, is simulated, never a verification on a real monitor of that size. No display setting is changed.
// Release preparation: the FEEDBACK & SUPPORT form at each size too (GHR<n>f).
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Crossroads.Play.Tests;

static class MenuResolutions
{
    static double D(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
    static string S(JsonElement? e, string name) => e is { } x ? MenuDriver.Str(x, name) : "";

    sealed record Widget(string Id, double X, double Y, double W, double H);

    /// <summary>The top screen's clickable widgets (the agent channel's ui-tree) with their rectangles in frame pixels.</summary>
    static Widget[] Widgets(GameClient g)
    {
        if (g.Send("ui-tree", 10) is not { } reply || !reply.TryGetProperty("data", out var d)) return [];
        JsonElement list = d;
        string? text = d.ValueKind == JsonValueKind.String ? d.GetString() : d.ValueKind == JsonValueKind.Object && d.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (text is not null)
        {
            try { list = JsonDocument.Parse(text).RootElement.Clone(); }
            catch (JsonException)
            {
                // The console form: "<index> <label> <x> <y> <w> <h> [<id>]" per line.
                return [.. text.Split('\n').Select(l => Regex.Match(l.TrimEnd('\r'), @"^\d+ .* (-?\d+) (-?\d+) (-?\d+) (-?\d+) \[([^\]]+)\]")).Where(m => m.Success)
                    .Select(m => new Widget(m.Groups[5].Value, double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                        double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture)))];
            }
        }
        if (list.ValueKind != JsonValueKind.Array) return [];
        return [.. list.EnumerateArray().Where(w => w.TryGetProperty("rect", out var r) && r.GetArrayLength() == 4).Select(w =>
        {
            var r = w.GetProperty("rect");
            return new Widget(MenuDriver.Str(w, "id"), r[0].GetDouble(), r[1].GetDouble(), r[2].GetDouble(), r[3].GetDouble());
        })];
    }

    public static void Run(Suite s)
    {
        // Release preparation: 1440p and 4K once more with Meitou's --headless: no window, the frame drawn offscreen at exactly that size on the
        // GPU (real pictures of that size; not presented to a monitor of that size).
        (int W, int H, string Name, bool Offscreen)[] sizes = [(2560, 1440, "1440p", false), (3440, 1440, "ultrawide 3440x1440", false), (3840, 2160, "4K", false),
            (2560, 1440, "1440p offscreen", true), (3840, 2160, "4K offscreen", true)];
        var shots = new List<string>();
        int n = 0;
        foreach (var (rw, rh, label, offscreen) in sizes)
        {
            n++;
            string tag = $"{rw}x{rh}" + (offscreen ? "-offscreen" : "");
            string dir = Path.Combine(s.OutDir, $"ghr-{tag}"), none = Path.Combine(dir, "no-invitations");
            Directory.CreateDirectory(none);
            (string, string)[] env = [("CROSSROADS_PROFILE", dir), ("CROSSROADS_SAVES", Path.Combine(dir, "saves")), ("CROSSROADS_DATA", Path.Combine(dir, "data")),
                ("CROSSROADS_INVITATIONS", none), ("CROSSROADS_TEST_CLIPBOARD", "1")];
            GameClient? g = null;
            try
            {
                g = GameClient.OnMainMenu(s.Paths, dir, offscreen ? ["--size", $"{rw}x{rh}", "--headless"] : ["--size", $"{rw}x{rh}"], env);
                var boot = g.Boot(300, "title");
                if (boot is null) { s.Check($"GHR{n} the main menu at {label}", false, "the client did not reach the main menu"); continue; }
                Thread.Sleep(2500);
                var menu = g.WaitMenu(m => m.TryGetProperty("art", out var a) && a.GetProperty("background").GetBoolean(), 30);
                double fw = D(menu, "width"), fh = D(menu, "height");
                bool granted = fw == rw && fh == rh;
                var art = g.Log("menu-art").LastOrDefault();
                string background = art.ValueKind == JsonValueKind.Object ? S(art, "background") : "?";

                // Every page with rows, a panel and a text field: the main page, MULTIPLAYER, CREATE WORLD (a field), JOIN WORLD (a field).
                var pages = new List<(string Page, Widget[] Widgets)>();
                pages.Add(("Main", Widgets(g))); g.Shot(s.OutDir, $"ghr-{tag}-main", shots);
                g.Open("Multiplayer"); Thread.Sleep(400); pages.Add(("Multiplayer", Widgets(g))); g.Shot(s.OutDir, $"ghr-{tag}-multiplayer", shots);
                // Text fields are not in the clickable list: the page's own state names them.
                static bool HasField(JsonElement? m, string id) => m is { } x && x.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Array && f.EnumerateArray().Any(e => MenuDriver.Str(e, "id") == id);
                g.Open("Multiplayer", "Create"); Thread.Sleep(400); pages.Add(("Create", Widgets(g))); bool nameField = HasField(g.Menu(), "WorldName"); g.Shot(s.OutDir, $"ghr-{tag}-create", shots);
                g.Open("Multiplayer", "Join"); Thread.Sleep(400); pages.Add(("Join", Widgets(g))); bool inviteField = HasField(g.Menu(), "Invite"); g.Shot(s.OutDir, $"ghr-{tag}-join", shots);

                var ours = pages.SelectMany(p => p.Widgets.Where(w => w.Id.Contains("Crossroads.", StringComparison.Ordinal)).Select(w => (p.Page, w))).ToArray();
                var outside = ours.Where(x => x.w.X < 0 || x.w.Y < 0 || x.w.X + x.w.W > fw + 1 || x.w.Y + x.w.H > fh + 1).Select(x => $"{x.Page}:{x.w.Id}").ToArray();
                bool fields = nameField && inviteField;
                // Windows keeps a game window within the display: on a smaller display the frame is the largest it allows (no display setting is changed).
                bool limited = !offscreen && !granted && fw <= rw && fh <= rh && fw >= 1280 && fh >= 720;
                // The layout scales with the frame's height (art direction at 1080 lines): the first row's band starts at 344/1080 of the height,
                // 62/1080 high, from 96/1080 of the height from the left edge (left-aligned whatever the width).
                var first = pages[0].Widgets.FirstOrDefault(w => w.Id.EndsWith("Crossroads.Row.Singleplayer", StringComparison.Ordinal));
                double sc = fh / 1080;
                bool scaled = first is not null && Math.Abs(first.Y - 344 * sc) <= 2 + 0.01 * fh && Math.Abs(first.H - 62 * sc) <= 2 && Math.Abs(first.X - 96 * sc) <= 2;
                bool artRight = background == (fh <= 941 ? "native" : "4k");
                s.Check($"GHR{n} asked for a {label} window ({rw}x{rh}): the game opens at that size or at the largest this display allows, and the menu is laid out for the frame it got "
                        + "(every row and button of the main, MULTIPLAYER, CREATE WORLD and JOIN WORLD pages inside it, the two pages' fields shown, scaled with the height, the background image for that height)",
                    (granted || limited) && ours.Length > 10 && outside.Length == 0 && fields && scaled && artRight && g.Log("halted").Length == 0,
                    $"frame {fw}x{fh}: {(offscreen && granted ? "drawn offscreen at the size asked (--headless: a real frame of that size, no window, not presented to a monitor)" : granted ? "the size asked (rendered larger than this desktop's 1920x1080 display: simulated, not a real monitor of that size)" : $"Windows kept the window within this desktop's 1920x1080 display, so no {label} frame was rendered (not feasible on this PC)")}; "
                        + $"{ours.Length} Crossroads widgets over 4 pages, outside the frame: "
                        + $"{(outside.Length == 0 ? "none" : string.Join(", ", outside.Take(6)))}; fields WORLD NAME {nameField}, INVITATION {inviteField}; first row at ({first?.X},{first?.Y}) {first?.W}x{first?.H}, expected ({96 * sc:0},{344 * sc:0}) h {62 * sc:0}; "
                        + $"background from the {background} image");

                // Release preparation: the FEEDBACK & SUPPORT form at this size (a window of the frame's proportions, scaled with it, text fitted).
                g.Open("Main"); g.Click("Feedback");
                var form = g.WaitFeedback(f => FeedbackDriver.Bool(f, "open") && !FeedbackDriver.Bool(f, "shotPending"), 15);
                g.Fill("TitleBox", "Layout check at " + label); Thread.Sleep(500);
                var parts = Widgets(g).Where(w => w.Id.StartsWith(FeedbackDriver.Screen + "/", StringComparison.Ordinal)).ToArray();
                g.Shot(s.OutDir, $"ghr-{tag}-feedback", shots);
                var outsideForm = parts.Where(w => w.X < 0 || w.Y < 0 || w.X + w.W > fw + 1 || w.Y + w.H > fh + 1).Select(w => w.Id).ToArray();
                var close = parts.FirstOrDefault(w => w.Id.EndsWith("/CloseButton", StringComparison.Ordinal));
                double closeShare = close is null ? 0 : close.H / fh;
                string[] wanted = ["CategoryButton", "DiagnosticsTick", "PrepareButton", "CloseButton"];
                bool allThere = wanted.All(n => parts.Any(w => w.Id.EndsWith("/" + n, StringComparison.Ordinal)));
                g.Press("CloseButton"); Thread.Sleep(500);
                bool closedForm = !FeedbackDriver.Bool(g.Feedback(), "open");
                // Its buttons are 6% of the window's height and the window 86% of the frame's: about 5% of the frame at any size (never a fixed size).
                s.Check($"GHR{n}f the FEEDBACK & SUPPORT form at the {label} request: opened from the main menu, its buttons inside the frame and scaled with it; CLOSE closes it",
                    form is not null && allThere && outsideForm.Length == 0 && closeShare is > 0.035 and < 0.065 && closedForm,
                    $"frame {fw}x{fh}; {parts.Length} form buttons ({string.Join(", ", parts.Select(w => w.Id[(FeedbackDriver.Screen.Length + 1)..]))}), outside the frame: {(outsideForm.Length == 0 ? "none" : string.Join(", ", outsideForm))}; "
                        + $"CLOSE {close?.W:0}x{close?.H:0} px = {closeShare:P1} of the frame's height; closed: {closedForm}");
                g.Quit();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or KeyNotFoundException) { s.Check($"GHR{n} harness", false, e.ToString()); }
            finally { g?.Dispose(); }
        }
        s.Measures["c11a6.ghr.screenshots"] = shots.Select(Path.GetFileName).ToArray();
    }
}

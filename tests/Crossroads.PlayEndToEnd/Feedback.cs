// Kenshi: Crossroads release preparation: driving the game's FEEDBACK & SUPPORT form (src/Crossroads.Replica/Client/ReplicaFeedback.cs) in a real
// client through the agent channel: the form's buttons are pressed with ui-click as a player presses them; the text fields are filled with the
// crossroads-feedback test command. Destinations are never real: a test configuration with loopback addresses (CROSSROADS_FEEDBACK_CONFIG) and a
// capture file instead of the browser (CROSSROADS_TEST_BROWSER), or no destination at all. GPL-3.0-or-later.
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Crossroads.Play.Tests;

static class FeedbackDriver
{
    public const string Screen = "crossroads-feedback";

    /// <summary>The form's state (crossroads-feedback state): open, page, category, ticks, status, the prepared report, destinations, pause, link.</summary>
    public static JsonElement? Feedback(this GameClient g)
    {
        if (g.Send("crossroads-feedback state", 8) is not { } reply || !reply.TryGetProperty("data", out var d) || !d.TryGetProperty("text", out var t) || t.GetString() is not { } json) return null;
        try { return JsonDocument.Parse(json).RootElement.Clone(); } catch (JsonException) { return null; }
    }

    public static JsonElement? WaitFeedback(this GameClient g, Func<JsonElement, bool> what, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds && !g.Exited) { if (g.Feedback() is { } f && what(f)) return f; Thread.Sleep(300); }
        return null;
    }

    /// <summary>The form's clickable (shown and enabled) widgets, from the agent's ui-tree: a disabled or hidden button is not among them.</summary>
    public static string[] FeedbackButtons(this GameClient g)
    {
        string tree = g.Send("ui-tree", 10) is { } r && r.TryGetProperty("data", out var d) ? d.ToString() : "";
        return [.. Regex.Matches(tree, Regex.Escape(Screen) + @"/([A-Za-z]+)").Select(m => m.Groups[1].Value).Distinct()];
    }

    public static bool Press(this GameClient g, string widget) =>
        g.Send($"ui-click --id {Screen}/{widget}", 10) is { } r && r.TryGetProperty("ok", out var ok) && ok.GetBoolean();

    public static void Fill(this GameClient g, string field, string text) => g.Send($"crossroads-feedback set {field} {text}", 10);

    public static string Str(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    public static bool Bool(JsonElement? e, string name) => e is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>A report ZIP's entries and the text of every entry that is not the attached picture or save (those are included as they are).</summary>
    public static (string[] Entries, Dictionary<string, string> Texts) ReadReport(string? zip)
    {
        if (zip is null || !File.Exists(zip)) return ([], []);
        using var z = ZipFile.OpenRead(zip);
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in z.Entries)
        {
            if (e.FullName.EndsWith('/') || e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || e.FullName.StartsWith("player/save/", StringComparison.Ordinal)) continue;
            using var r = new StreamReader(e.Open());
            texts[e.FullName] = r.ReadToEnd();
        }
        return ([.. z.Entries.Select(e => e.FullName)], texts);
    }

    /// <summary>Where any of <paramref name="markers"/> or this PC's user name (as a whole word) is found among <paramref name="texts"/>.</summary>
    public static string[] Leaks(IEnumerable<KeyValuePair<string, string>> texts, params string[] markers)
    {
        var found = new List<string>();
        string user = Environment.UserName;
        foreach (var (name, text) in texts)
        {
            foreach (string m in markers.Where(m => m.Length > 0))
                if (text.Contains(m, StringComparison.OrdinalIgnoreCase)) found.Add($"'{(m.Length > 24 ? m[..24] + "..." : m)}' in {name}");
            if (user.Length >= 3 && Regex.IsMatch(text, @"(?i)(?<![A-Za-z0-9])" + Regex.Escape(user) + @"(?![A-Za-z0-9])")) found.Add("the user name in " + name);
        }
        return [.. found];
    }

    /// <summary>The addresses the game handed to "the browser" (the capture file of CROSSROADS_TEST_BROWSER) since line <paramref name="from"/>.</summary>
    public static (string What, string Target)[] Opened(string capture, int from = 0) => !File.Exists(capture) ? []
        : [.. File.ReadAllLines(capture).Skip(from).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement).Select(e => (Str(e, "what"), Str(e, "target")))];

    /// <summary>A test destinations file: loopback addresses only (accepted only with CROSSROADS_TEST_BROWSER set), a reserved e-mail domain.</summary>
    public static string WriteTestDestinations(string dir)
    {
        string file = Path.Combine(dir, "feedback-test-destinations.json");
        File.WriteAllText(file, """
            {
              "github": {
                "issues": "http://127.0.0.1:9/test-owner/test-repo/issues/new",
                "discussions": "http://127.0.0.1:9/test-owner/test-repo/discussions/new",
                "labels": { "bug": "bug", "crash-or-performance": "crash", "multiplayer-or-connection": "multiplayer" },
                "discussionCategories": { "feature-request": "ideas", "general-feedback": "general" }
              },
              "discord": "http://127.0.0.1:9/test-discord-invite",
              "email": "reports@example.invalid"
            }
            """);
        return file;
    }

    /// <summary>A status that claims more than the game did: nothing is ever submitted or sent by it.</summary>
    public static bool ClaimsSent(string status) => Regex.IsMatch(status, @"(?i)\b(submitted|was sent|been sent to|sent to the team|report sent)\b");
}

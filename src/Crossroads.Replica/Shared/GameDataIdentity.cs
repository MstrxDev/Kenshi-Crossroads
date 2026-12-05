// Kenshi: Crossroads C11 assignment 6: the game data a shared world depends on, as one comparable text. GPL-3.0-or-later.
// Host and every client must load the same authoritative data: the four base game files (size and SHA-256) in the same load order, and nothing
// else (a Crossroads host and a Crossroads game load the base game only: an empty mods.cfg). The host computes its own when it starts; a client
// sends its own in its hello (Request.Data) and the host refuses a different one ("DataMismatch") before a seat is taken. This replaces nothing
// in the invitation's own check (the kit's launcher and the game's menu still compare the invitation's fingerprint first, in plain words); it is
// the authority's check, which no invitation can leave out.
using System.Security.Cryptography;
using System.Text;

namespace Crossroads.Play;

public static class GameDataIdentity
{
    /// <summary>The base game files every Crossroads world is made from (the kit's own fingerprint names the same four).</summary>
    public static readonly string[] BaseFiles = ["gamedata.base", "Newwworld.mod", "Dialogue.mod", "rebirth.mod"];

    /// <summary>The refusal a host sends to a hello whose data differs (PlayWire); the detail names what differs.</summary>
    public const string MismatchStatus = "DataMismatch";

    /// <summary>The refusal a host sends to a hello of another Crossroads build; the detail names the host's build.</summary>
    public const string BuildMismatchStatus = "BuildMismatch";

    static readonly Dictionary<string, (long Bytes, DateTime Written, string Sha256)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The identity text: one entry per base file ("name:bytes:sha256", missing files as "name:missing") then the load order ("load:" and the
    /// loaded data files joined by "|"). Hashes are read once per file version (size and modified time). Names and hashes only, never a path.
    /// </summary>
    public static string Of(string kenshiRoot, IEnumerable<string> loadOrder)
    {
        var parts = new List<string>();
        foreach (string name in BaseFiles)
        {
            string path = Path.Combine(kenshiRoot, "data", name);
            var info = new FileInfo(path);
            if (!info.Exists) { parts.Add(name + ":missing"); continue; }
            (long Bytes, DateTime Written, string Sha256) known;
            lock (Cache)
                if (!Cache.TryGetValue(path, out known) || known.Bytes != info.Length || known.Written != info.LastWriteTimeUtc)
                {
                    using var file = File.OpenRead(path);
                    known = Cache[path] = (info.Length, info.LastWriteTimeUtc, Convert.ToHexString(SHA256.HashData(file)));
                }
            parts.Add($"{name}:{known.Bytes}:{known.Sha256}");
        }
        // The data files only (.base, .mod): a translation the game adds for its language is text, not authoritative data, and may differ.
        parts.Add("load:" + string.Join("|", loadOrder.Select(f => Path.GetFileName(f))
            .Where(f => f.EndsWith(".base", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mod", StringComparison.OrdinalIgnoreCase))));
        return string.Join(";", parts);
    }

    /// <summary>The differences between the host's identity and a client's, in plain words (empty when they are the same).</summary>
    public static string[] Differences(string host, string? client)
    {
        if (client is null || client.Length == 0) return ["this game did not say which game data it has (another Crossroads build?)"];
        if (client.Length > 4096) return ["this game's game data description is not valid"];
        var h = Parse(host);
        var c = Parse(client);
        var differences = new List<string>();
        foreach (string name in BaseFiles)
        {
            h.TryGetValue(name, out string? hv);
            c.TryGetValue(name, out string? cv);
            if (string.Equals(hv, cv, StringComparison.OrdinalIgnoreCase)) continue;
            if (cv is null or "missing") differences.Add($"{name} is missing on the joining PC");
            else if (hv is null or "missing") differences.Add($"{name} is missing on the host PC");
            else differences.Add($"{name} differs (host: {Bytes(hv)} bytes, joining PC: {Bytes(cv)} bytes)");
        }
        h.TryGetValue("load", out string? hl);
        c.TryGetValue("load", out string? cl);
        if (!string.Equals(hl, cl, StringComparison.OrdinalIgnoreCase))
            differences.Add($"the loaded game data differs (host: {Shown(hl)}; joining PC: {Shown(cl)}): Crossroads worlds use the base game only, without mods");
        return [.. differences];
    }

    static Dictionary<string, string> Parse(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in text.Split(';'))
        {
            int colon = part.IndexOf(':');
            if (colon <= 0) continue;
            map[part[..colon]] = part[(colon + 1)..];
        }
        return map;
    }

    static string Bytes(string value) => value.Split(':')[0];
    static string Shown(string? load) => string.IsNullOrEmpty(load) ? "none" : load.Replace("|", ", ");

    /// <summary>A short digest of an identity, for logs (the full text names files and hashes only, never paths).</summary>
    public static string Digest(string identity) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
}

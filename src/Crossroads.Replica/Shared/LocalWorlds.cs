// Kenshi: Crossroads C11 assignment 5. GPL-3.0-or-later.
// The persistent multiplayer worlds kept on this PC, as the game's main menu sees them, shared by the host and the client (docs/c11-main-menu.md):
//   - HostLock: one host per world. A running host holds instances/<name>.host open (write access, readers allowed, deleted when it closes, a
//     killed host included) and writes in it where it listens; a second host for the same world cannot take it and refuses to start. The game
//     reads it to show whether a world is hosted, and where.
//   - LocalWorlds: the worlds of a data folder (the host's own instance manifests), their display names (a small record beside the manifest that
//     the game writes when it creates a world), the committed revision read from the committed checkpoint itself, and what makes a world unusable.
//   - InvitationCode: an invitation file's content as one line of text a player can copy and paste. It is only a transport: the text decoded is
//     checked by exactly the rules of an invitation file.
// Nothing here changes a world: the host alone writes its worlds.
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

/// <summary>What a running host writes in its world's lock file.</summary>
public sealed record HostRecord(string Format, int Pid, string Name, string Listen, int Port, DateTime Started, string? Log, string Build);

public static class HostLock
{
    public const string Format = "crossroads-host-1";
    /// <summary>How long a starting host waits for the lock of a host that is still closing.</summary>
    public const double WaitSeconds = 10;

    public static string PathOf(string instances, string name) => Path.Combine(instances, name + ".host");

    /// <summary>
    /// Takes the world's host lock for this process (kept until the stream is closed or the process ends), or throws when another host holds it.
    /// </summary>
    public static FileStream Acquire(string instances, string name, IPAddress listen, int port, string? log, double waitSeconds = WaitSeconds)
    {
        Directory.CreateDirectory(instances);
        string path = PathOf(instances, name);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var lockFile = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.DeleteOnClose);
                var record = new HostRecord(Format, Environment.ProcessId, name, listen.ToString(), port, DateTime.UtcNow, log, BuildIdentity.Current);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record);
                lockFile.Write(bytes); lockFile.Flush(true);
                return lockFile;
            }
            catch (IOException e) when (SharingViolation(e))
            {
                if (waited.Elapsed.TotalSeconds < waitSeconds) { Thread.Sleep(250); continue; }
                var holder = Read(path);
                throw new IOException($"Another Crossroads host is already running world {name}" +
                    (holder is null ? "" : $" (process {holder.Pid}, {holder.Listen}:{holder.Port}, since {holder.Started:u})") +
                    ". Stop that host first: in the game, Multiplayer > Manage worlds > Stop host; or Ctrl+C in its window.");
            }
        }
    }

    /// <summary>The host serving the world now, or null when none holds its lock.</summary>
    public static HostRecord? Probe(string instances, string name)
    {
        string path = PathOf(instances, name);
        if (!File.Exists(path)) return null;
        // Held by a host only when a writer has it open: an open that refuses writers succeeds on a lock nobody holds.
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) { }
            return null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (IOException e) when (SharingViolation(e)) { }
        catch (UnauthorizedAccessException) { }
        var record = Read(path);
        if (record is null) return new HostRecord(Format, 0, name, "", 0, DateTime.MinValue, null, "");   // held, not yet written
        try { using var p = Process.GetProcessById(record.Pid); if (p.HasExited) return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        return record;
    }

    static HostRecord? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is 0 or > 64 * 1024) return null;
            var record = JsonSerializer.Deserialize<HostRecord>(file);
            return record is { Format: Format } ? record : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    static bool SharingViolation(IOException e) => (e.HResult & 0xFFFF) is 32 or 33;
}

/// <summary>A seat of a world's instance manifest (the host's own file).</summary>
public sealed record WorldSeat(string Player, string Invite, ulong Person);

/// <summary>The host's instance manifest, as it writes it (instances/&lt;name&gt;.json).</summary>
public sealed record WorldManifest(int Version, Guid World, Guid Witness, string Invite, WorldSeat[]? Seats);

/// <summary>What the game wrote when it created a world (instances/&lt;name&gt;.world.json): the name the player gave it.</summary>
public sealed record WorldLabel(string Format, string DisplayName, DateTime Created, string Kit, int Seats, string Start);

/// <summary>One world of the data folder as the main menu lists it.</summary>
public sealed record LocalWorld(string Name, string DisplayName, WorldManifest? Manifest, WorldLabel? Label, DateTime? LastCommitted, long? Revision,
    string? Digest, bool Witness, string? Problem, HostRecord? Host)
{
    public bool Usable => Problem is null && Manifest is not null;
    public int SeatCount => Manifest?.Seats?.Length ?? (Manifest is null ? 0 : 1);
}

public static class LocalWorlds
{
    public const string LabelFormat = "crossroads-world-1";
    public const int MaxDisplayName = 40;
    static readonly JsonSerializerOptions Lenient = new() { PropertyNameCaseInsensitive = true };

    public static string Instances(string data) => Path.Combine(data, "instances");
    public static string ManifestOf(string data, string name) => Path.Combine(Instances(data), name + ".json");
    public static string LabelOf(string data, string name) => Path.Combine(Instances(data), name + ".world.json");
    public static string RootOf(string data, string name) => Path.Combine(data, "worlds", name);
    public static string WitnessOf(string data, string name) => Path.Combine(data, "witnesses", name);
    public static string StopFileOf(string data, string name) => Path.Combine(Instances(data), name + ".stop");

    /// <summary>A world name as the host takes it (1-48 ASCII letters, digits, hyphens or underscores).</summary>
    public static bool ValidName(string name) => name.Length is >= 1 and <= 48 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Why a display name cannot be used (null: it can): 1-40 visible characters, no control characters, not the name of another world.</summary>
    public static string? CheckDisplayName(string text, IEnumerable<LocalWorld> existing)
    {
        string name = text.Trim();
        if (name.Length == 0) return "Give the world a name.";
        if (name.Length > MaxDisplayName) return $"A world name has at most {MaxDisplayName} characters.";
        if (name.Any(c => char.IsControl(c) || char.IsSurrogate(c))) return "A world name cannot hold control characters or symbols outside the basic set.";
        if (existing.Any(w => string.Equals(w.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
            return $"There is already a world called \"{name}\" on this PC. Choose another name.";
        return null;
    }

    /// <summary>A new world name for the host: "w" and twelve random hexadecimal digits, not used in the data folder yet.</summary>
    public static string NewName(string data)
    {
        while (true)
        {
            string name = "w" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            if (!File.Exists(ManifestOf(data, name)) && !Directory.Exists(RootOf(data, name)) && !Directory.Exists(WitnessOf(data, name))) return name;
        }
    }

    /// <summary>Records the display name of a world the game has just created (written beside the host's manifest, never over another).</summary>
    public static void WriteLabel(string data, string name, WorldLabel label)
    {
        string file = LabelOf(data, name), temp = file + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(label));
        File.Move(temp, file, overwrite: false);
    }

    // The committed checkpoint is decoded once per file version (its size and time written): a list refresh reads only what changed.
    static readonly Dictionary<string, (long Bytes, DateTime Written, long Revision, string Digest, string? Problem)> Checked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The worlds of <paramref name="data"/>, newest first. Each is read on its own: one damaged world does not hide the others.</summary>
    public static List<LocalWorld> List(string data)
    {
        var worlds = new List<LocalWorld>();
        string instances = Instances(data);
        if (!Directory.Exists(instances)) return worlds;
        foreach (string manifestFile in Directory.EnumerateFiles(instances, "*.json"))
        {
            string file = Path.GetFileName(manifestFile);
            if (file.EndsWith(".world.json", StringComparison.OrdinalIgnoreCase)) continue;
            string name = file[..^5];
            if (!ValidName(name)) continue;
            worlds.Add(Read(data, name));
        }
        return [.. worlds.OrderByDescending(w => w.LastCommitted ?? w.Label?.Created ?? DateTime.MinValue)];
    }

    public static LocalWorld Read(string data, string name)
    {
        WorldManifest? manifest = null; WorldLabel? label = null; string? problem = null;
        try { manifest = JsonSerializer.Deserialize<WorldManifest>(File.ReadAllBytes(ManifestOf(data, name)), Lenient); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { problem = "its configuration cannot be read: " + PlainError.Of(e); }
        try { if (File.Exists(LabelOf(data, name))) label = JsonSerializer.Deserialize<WorldLabel>(File.ReadAllBytes(LabelOf(data, name)), Lenient) is { Format: LabelFormat } l ? l : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        if (manifest is not null && problem is null)
        {
            if (manifest.World == Guid.Empty || manifest.Invite is not { Length: 32 }) problem = "its configuration is not a Crossroads world";
            else if (manifest.Version == 2 && manifest.Seats is not { Length: 1 or 2 }) problem = "its configuration lists no usable seats";
            else if (manifest.Version is not (1 or 2)) problem = $"its configuration version {manifest.Version} is not supported by this build";
        }
        string checkpoint = Path.Combine(RootOf(data, name), "committed.q3");
        bool witness = Directory.Exists(WitnessOf(data, name)) && Directory.EnumerateFileSystemEntries(WitnessOf(data, name)).Any();
        DateTime? committed = null; long? revision = null; string? digest = null;
        if (!File.Exists(checkpoint)) problem ??= "its committed checkpoint is missing (the world was not made completely)";
        else
        {
            var info = new FileInfo(checkpoint);
            committed = info.LastWriteTimeUtc;
            if (manifest is not null && problem is null)
            {
                (long Bytes, DateTime Written, long Revision, string Digest, string? Problem) known;
                lock (Checked)
                    if (!Checked.TryGetValue(checkpoint, out known) || known.Bytes != info.Length || known.Written != info.LastWriteTimeUtc)
                    {
                        try
                        {
                            var decoded = QualificationContainer.Decode(File.ReadAllBytes(checkpoint), manifest.World);
                            known = (info.Length, info.LastWriteTimeUtc, decoded.Checkpoint.Revision, decoded.Digest, null);
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        { known = (info.Length, info.LastWriteTimeUtc, -1, "", "its committed checkpoint did not pass verification: the file is damaged, or was changed outside Crossroads"); }
                        Checked[checkpoint] = known;
                    }
                if (known.Problem is { } bad) problem = bad;
                else { revision = known.Revision; digest = known.Digest; }
            }
            if (!witness) problem ??= "its witness (rollback protection) is missing";
        }
        string display = label?.DisplayName is { Length: > 0 } given ? given : name == "lan" ? "LAN world (Host-World.cmd)" : name;
        return new LocalWorld(name, display, manifest, label, committed, revision, digest, witness, problem, HostLock.Probe(Instances(data), name));
    }
}

/// <summary>
/// An invitation as one line of text: <c>CRX1.</c> and the invitation file's JSON in base64url. Decoding checks only the transport (prefix, alphabet,
/// size, UTF-8); what the JSON says is checked by the invitation file rules afterwards. A pasted text is untrusted: nothing in it is run or followed.
/// </summary>
public static class InvitationCode
{
    public const string Prefix = "CRX1.";
    public const int MaxChars = 8192;

    public static string Encode(string json) =>
        Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The JSON a pasted code carries, or null with why it is not a Crossroads invitation code.</summary>
    public static string? Decode(string text, out string? problem)
    {
        problem = null;
        string code = string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c)));   // line breaks a chat program may have added
        if (code.Length == 0) { problem = "Paste the invitation the host gave you first."; return null; }
        if (code.Length > MaxChars) { problem = "That text is too long to be a Crossroads invitation."; return null; }
        if (!code.StartsWith(Prefix, StringComparison.Ordinal)) { problem = $"That is not a Crossroads invitation: an invitation starts with {Prefix}"; return null; }
        string body = code[Prefix.Length..];
        if (body.Length == 0 || !body.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) { problem = "That invitation is damaged (it holds characters an invitation never has). Copy it again."; return null; }
        string b64 = body.Replace('-', '+').Replace('_', '/');
        b64 += (b64.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => "!" };
        try { return new UTF8Encoding(false, true).GetString(Convert.FromBase64String(b64)); }
        catch (Exception e) when (e is FormatException or DecoderFallbackException) { problem = "That invitation is damaged or incomplete. Copy all of it again."; return null; }
    }
}

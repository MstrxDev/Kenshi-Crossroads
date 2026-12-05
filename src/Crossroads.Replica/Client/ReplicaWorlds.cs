// Kenshi: Crossroads C11 assignment 5. GPL-3.0-or-later. Compiled into the unmodified MeitouClient game project at build time.
// The persistent multiplayer worlds of this PC, from the game's main menu (docs/c11-main-menu.md):
//   - creating a world runs the host's own genesis (`Crossroads.World genesis`), the same world format, checkpoint and witness as every world;
//   - hosting starts the established host (`Crossroads.World host`) as a process of its own: it is not part of this game, it keeps running when the
//     player leaves the world, returns to the menu or closes the game, and it stops only when asked (its stop file, confirmed in the menu) or its
//     window is closed. One host per world: the host's own lock refuses a second one (LocalWorlds.cs);
//   - the hosting player joins their own world with their seat's invitation as the host's manifest holds it, through the same join as any player;
//   - an invitation for the other seat is made in the kit's invitation format, as a file or as one line of text to copy.
// The game never writes a world itself: only the host does.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    /// <summary>The base game files a host and its players must share (the kit's list; Crossroads.Kit.psm1 $DataFiles).</summary>
    static readonly string[] KenshiDataFiles = ["gamedata.base", "Newwworld.mod", "Dialogue.mod", "rebirth.mod"];
    const int DefaultPort = 27861;
    const double HostStartMinutes = 4, GenesisMinutes = 5;

    enum HostState { None, Starting, Ready, Stopping, Stopped, Failed }

    /// <summary>A host this game started, or found running, for one world.</summary>
    sealed class HostedWorld(string name)
    {
        public readonly string Name = name;
        public volatile HostState State;
        public Process? Process;
        public int Pid;
        public string? Log, Address, Problem;
        public int Port;
        public DateTime StartedUtc;
        public bool JoinWhenReady, StopRequested;
        public long Revision = -1;
        public readonly Stopwatch Since = Stopwatch.StartNew();
    }

    static readonly Dictionary<string, HostedWorld> Hosting = new(StringComparer.OrdinalIgnoreCase);   // under Hosting
    static volatile bool creatingWorld;
    static string? creationProblem;

    #region Where things are

    /// <summary>The folder of this PC's worlds: CROSSROADS_DATA, else the kit's data folder; null when neither is known.</summary>
    static string? WorldsFolder()
    {
        if (Environment.GetEnvironmentVariable("CROSSROADS_DATA") is { Length: > 0 } data) return Path.GetFullPath(data);
        string kit = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        return File.Exists(Path.Combine(kit, "kit", "kit.json")) ? Path.Combine(kit, "data") : null;
    }

    /// <summary>The host program: CROSSROADS_HOST_EXE, else the kit's host folder, else the workspace build's.</summary>
    static string? HostProgram()
    {
        if (Environment.GetEnvironmentVariable("CROSSROADS_HOST_EXE") is { Length: > 0 } exe) return File.Exists(exe) ? Path.GetFullPath(exe) : null;
        foreach (string candidate in new[] { Path.Combine(AppContext.BaseDirectory, "..", "host", "Crossroads.World.exe"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "Crossroads.World", "release", "Crossroads.World.exe") })
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        return null;
    }

    static string? KenshiFolder() => Environment.GetEnvironmentVariable("KENSHI_PATH") is { Length: > 0 } k ? k : gameHost?.Install.Root;

    /// <summary>Where an invitation file the host saves goes: CROSSROADS_INVITATION_DIR, else beside the worlds folder.</summary>
    static string InvitationFolder(string data) =>
        Environment.GetEnvironmentVariable("CROSSROADS_INVITATION_DIR") is { Length: > 0 } dir ? dir : Path.Combine(Path.GetDirectoryName(data) ?? data, "invitations");

    /// <summary>Why multiplayer worlds cannot be managed from this game (null: they can).</summary>
    static string? WorldsUnavailable()
    {
        if (WorldsFolder() is null) return "This game was not started from a Crossroads kit, so it has no folder for worlds.";
        if (HostProgram() is null) return "The Crossroads host program is missing from this kit (host\\Crossroads.World.exe).";
        if (KenshiFolder() is null) return "The Kenshi installation is not known to this game.";
        return null;
    }

    #endregion

    #region Listing

    static List<LocalWorld> worldList = [];
    static long worldListAt;
    static volatile bool worldListBusy;

    /// <summary>The worlds as last read; read again on a worker at most once a second while a world page is shown.</summary>
    static List<LocalWorld> Worlds(bool refresh = false)
    {
        if (WorldsFolder() is not { } data) return [];
        if ((refresh || Stopwatch.GetElapsedTime(worldListAt).TotalSeconds > 1) && !worldListBusy)
        {
            worldListBusy = true; worldListAt = Stopwatch.GetTimestamp();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { var read = LocalWorlds.List(data); lock (Hosting) worldList = read; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(new { k = "worlds-unreadable", error = e.Message }); }
                finally { worldListBusy = false; }
            });
        }
        lock (Hosting) return worldList;
    }

    static LocalWorld? WorldNamed(string? name) => name is null ? null : Worlds().FirstOrDefault(w => w.Name == name);

    /// <summary>The host of a world as this game knows it: started here, or found holding the world's lock.</summary>
    static HostedWorld? HostOf(LocalWorld w)
    {
        lock (Hosting)
        {
            Hosting.TryGetValue(w.Name, out var known);
            if (known is { State: HostState.Starting or HostState.Ready or HostState.Stopping }) return known;
            // A host started by an earlier game, by the kit's own launcher or by another game on this PC: watched from here on as well. (Not the one
            // just seen ending: the list may still name it for a moment.)
            if (w.Host is { Pid: > 0 } record && record.Pid != known?.Pid && HostLock.Probe(LocalWorlds.Instances(WorldsFolder()!), w.Name) is { Pid: > 0 } live)
            {
                var found = Hosting[w.Name] = new HostedWorld(w.Name) { State = HostState.Ready, Pid = live.Pid, Address = live.Listen, Port = live.Port, Log = live.Log, StartedUtc = live.Started };
                Watch(found);
                return found;
            }
            return known;
        }
    }

    #endregion

    #region Creating a world

    /// <summary>Makes a world with the host's own genesis, on a worker; the menu shows it as busy until it ends.</summary>
    static void CreateWorld(string displayName, int seats, Action<string> created)
    {
        if (WorldsUnavailable() is { } why) { creationProblem = why; return; }
        string data = WorldsFolder()!;
        // The names as the folder holds them now (read here, not the list a worker last read): a name is never given twice.
        List<LocalWorld> now;
        try { now = LocalWorlds.List(data); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { creationProblem = "The worlds folder cannot be read: " + PlainError.Of(e); Log(new { k = "worlds-unreadable", error = e.Message }); return; }
        if (LocalWorlds.CheckDisplayName(displayName, now) is { } bad) { creationProblem = bad; return; }
        creatingWorld = true; creationProblem = null;
        string shown = displayName.Trim();
        new Thread(() =>
        {
            string name = LocalWorlds.NewName(data);
            string log = Path.Combine(data, "logs", $"genesis-{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
            var watch = Stopwatch.StartNew();
            Log(new { k = "world-create", utc = DateTime.UtcNow, name, seats });
            try
            {
                using var p = StartHostProgram(["genesis", "--name", name, "--data", data, "--seats", seats.ToString(CultureInfo.InvariantCulture), "--log", log], ProcessWindowStyle.Hidden);
                if (!p.WaitForExit(TimeSpan.FromMinutes(GenesisMinutes))) { try { p.Kill(); } catch (InvalidOperationException) { } throw new MakerProblem("making the world took too long"); }
                var made = LastLine(log, "initialized");
                if (p.ExitCode != 0 || made is null) throw new MakerProblem(FirstError(log) ?? $"the world maker ended with code {p.ExitCode}");
                LocalWorlds.WriteLabel(data, name, new WorldLabel(LocalWorlds.LabelFormat, shown, DateTime.UtcNow, BuildIdentity.Current, seats, "The Hub (stock start)"));
                Log(new { k = "world-created", utc = DateTime.UtcNow, name, seats, seconds = Math.Round(watch.Elapsed.TotalSeconds, 1) });
                Worlds(true);
                UiActions.Enqueue(_ => created(name));
            }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException)
            {
                creationProblem = "The world could not be made: " + (e is MakerProblem ? e.Message : PlainError.Of(e));
                Log(new { k = "world-create-failed", name, error = e.Message });
            }
            finally { creatingWorld = false; }
        }) { IsBackground = true, Name = "crossroads-genesis" }.Start();
    }

    #endregion

    #region Hosting

    /// <summary>This PC's addresses a host may listen on: loopback (this PC only), then its private network addresses.</summary>
    static List<(string Address, string Label)> ListenChoices()
    {
        lock (Hosting) if (listenChoices is { } known && Stopwatch.GetElapsedTime(listenChoicesAt).TotalSeconds < 10) return known;
        var choices = ReadListenChoices();
        lock (Hosting) { listenChoices = choices; listenChoicesAt = Stopwatch.GetTimestamp(); }
        return choices;
    }
    static List<(string Address, string Label)>? listenChoices;
    static long listenChoicesAt;

    static List<(string Address, string Label)> ReadListenChoices()
    {
        var choices = new List<(string, string)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                foreach (var a in nic.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                    if (PrivateIPv4(a.Address.ToString()) && !choices.Any(c => c.Item1 == a.Address.ToString())) choices.Add((a.Address.ToString(), $"HOME NETWORK {a.Address}"));
        }
        catch (NetworkInformationException) { }
        choices.Insert(Environment.GetEnvironmentVariable("CROSSROADS_DEFAULT_LISTEN") == "127.0.0.1" || choices.Count == 0 ? 0 : choices.Count, ("127.0.0.1", "THIS PC ONLY"));
        return choices;
    }

    /// <summary>Whether the host's two ports are free on that address now.</summary>
    static string? PortsBusy(string address, int port)
    {
        foreach (int p in new[] { port, port + 1 })
        {
            try { var l = new TcpListener(IPAddress.Parse(address), p); l.Start(); l.Stop(); }
            catch (SocketException) { return $"Port {p} on {address} is already in use (another program, or another Crossroads host). Choose another port, or stop that program."; }
        }
        return null;
    }

    /// <summary>Starts the world's host as its own process. False with the reason shown when it cannot be started.</summary>
    static bool StartHost(LocalWorld world, string address, int port, bool join)
    {
        string? why = WorldsUnavailable();
        if (why is null && !world.Usable) why = $"{world.DisplayName} cannot be hosted: {world.Problem}.";
        var running = HostLock.Probe(LocalWorlds.Instances(WorldsFolder()!), world.Name);
        if (why is null && running is not null) why = $"{world.DisplayName} is already hosted on this PC" + (running.Port > 0 ? $" at {running.Listen}:{running.Port}" : "") + ". A world has one host at a time.";
        if (why is null) why = PortsBusy(address, port);
        if (why is not null)
        {
            Log(new { k = "host-refused", world = world.Name, address, port, why });
            lock (Hosting) Hosting[world.Name] = new HostedWorld(world.Name) { State = HostState.Failed, Problem = why, Address = address, Port = port };
            return false;
        }
        string data = WorldsFolder()!;
        var hosted = new HostedWorld(world.Name) { State = HostState.Starting, Address = address, Port = port, JoinWhenReady = join, StartedUtc = DateTime.UtcNow,
            Log = Path.Combine(data, "logs", $"host-{world.Name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log") };
        try
        {
            Environment.SetEnvironmentVariable("KENSHI_PATH", KenshiFolder());
            hosted.Process = StartHostProgram(["host", "--name", world.Name, "--data", data, "--listen", address, "--port", port.ToString(CultureInfo.InvariantCulture), "--log", hosted.Log],
                ProcessWindowStyle.Minimized);
            hosted.Pid = hosted.Process.Id;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            hosted.State = HostState.Failed; hosted.Problem = "The host could not be started: " + PlainError.Of(e);
            lock (Hosting) Hosting[world.Name] = hosted;
            Log(new { k = "host-start-failed", world = world.Name, error = e.Message });
            return false;
        }
        lock (Hosting) Hosting[world.Name] = hosted;
        Log(new { k = "host-starting", utc = DateTime.UtcNow, world = world.Name, address, port, pid = hosted.Pid, join, log = hosted.Log });
        Watch(hosted);
        return true;
    }

    /// <summary>Asks a world's host to stop (its stop file: committed progress is kept). The host is not part of this game: it ends by itself.</summary>
    static void StopHost(HostedWorld h)
    {
        if (WorldsFolder() is not { } data) return;
        h.StopRequested = true;
        if (h.State is HostState.Ready or HostState.Starting) h.State = HostState.Stopping;
        try { File.WriteAllText(LocalWorlds.StopFileOf(data, h.Name), ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { h.Problem = "The stop request could not be written: " + PlainError.Of(e); Log(new { k = "host-stop-failed", world = h.Name, error = e.Message }); }
        Log(new { k = "host-stop-requested", utc = DateTime.UtcNow, world = h.Name, pid = h.Pid });
    }

    /// <summary>Follows one host on a worker: listening (ready), its committed revision, its end and why.</summary>
    static void Watch(HostedWorld h) => new Thread(() =>
    {
        Process? p = h.Process;
        if (p is null && h.Pid > 0) try { p = Process.GetProcessById(h.Pid); } catch (ArgumentException) { }
        long offset = 0;
        while (true)
        {
            bool exited = p is null || HasExited(p);
            if (h.Log is { } log && File.Exists(log))
                foreach (var line in ReadNew(log, ref offset))
                {
                    if (line.Contains("\"kind\":\"listening\"", StringComparison.Ordinal) && h.State == HostState.Starting)
                    {
                        h.State = HostState.Ready;
                        Log(new { k = "host-ready", utc = DateTime.UtcNow, world = h.Name, seconds = Math.Round(h.Since.Elapsed.TotalSeconds, 1) });
                        if (h.StopRequested) StopHost(h);
                        else if (h.JoinWhenReady) UiActions.Enqueue(_ => JoinOwnWorld(h.Name, "host-play"));
                    }
                    if (TryRevision(line) is { } revision) h.Revision = revision;
                }
            if (exited)
            {
                int code = p is not null && TryExitCode(p) is { } c ? c : int.MinValue;
                bool asked = h.StopRequested;
                // A clean end (exit code 0) is a stop, whoever asked for it (this game, another game, the host's own window). An unknown end (a host
                // this game did not start, so no exit code) is a stop too, unless the host's error file says why it failed. Any other code: failed.
                string? err = h.Log is { } l ? FirstError(l) : null;
                bool failed = code is not (0 or int.MinValue) || code == int.MinValue && err is not null && !asked;
                h.State = failed ? HostState.Failed : HostState.Stopped;
                if (failed) h.Problem ??= err is not null ? "The host stopped: " + err : $"The host stopped with code {code}.";
                else if (!asked) h.Problem = code == 0 ? "The host was stopped outside this game (its window, or another game)." : "The host is no longer running.";
                Log(new { k = "host-ended", utc = DateTime.UtcNow, world = h.Name, code, asked, state = h.State.ToString(), problem = h.Problem });
                Worlds(true);
                return;
            }
            if (h.State == HostState.Starting && h.Since.Elapsed.TotalMinutes > HostStartMinutes) { h.Problem = "The host did not start in time."; StopHost(h); }
            Thread.Sleep(250);
        }
    }) { IsBackground = true, Name = "crossroads-host-" + h.Name }.Start();

    static bool HasExited(Process p) { try { return p.HasExited; } catch (InvalidOperationException) { return true; } catch (System.ComponentModel.Win32Exception) { return false; } }
    static int? TryExitCode(Process p) { try { return p.ExitCode; } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; } }

    /// <summary>The host program with these arguments, in a window of its own (never this game's console, pipes or handles).</summary>
    static Process StartHostProgram(string[] args, ProcessWindowStyle window)
    {
        string exe = HostProgram() ?? throw new IOException("the host program is missing");
        var info = new ProcessStartInfo(exe, string.Join(' ', args.Select(Quote))) { UseShellExecute = true, WindowStyle = window, WorkingDirectory = Path.GetDirectoryName(exe)! };
        return Process.Start(info) ?? throw new IOException("the host program did not start");
    }

    static string Quote(string a) => a.Length > 0 && !a.Any(c => char.IsWhiteSpace(c) || c == '"') ? a : "\"" + a.Replace("\"", "\\\"") + "\"";

    static IEnumerable<string> ReadNew(string file, ref long offset)
    {
        var lines = new List<string>();
        try
        {
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (s.Length < offset) offset = 0;
            s.Seek(offset, SeekOrigin.Begin);
            using var r = new StreamReader(s);
            string text = r.ReadToEnd();
            int end = text.LastIndexOf('\n');
            if (end < 0) return lines;
            offset += System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, end + 1));
            lines.AddRange(text[..end].Split('\n').Select(l => l.TrimEnd('\r')));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return lines;
    }

    static long? TryRevision(string line)
    {
        if (!line.Contains("\"kind\":\"committed\"", StringComparison.Ordinal) && !line.Contains("\"kind\":\"listening\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.TryGetProperty("revision", out var v) && v.TryGetInt64(out long a)) return a;
            if (r.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.Object && st.TryGetProperty("revision", out var sv) && sv.TryGetInt64(out long b)) return b;
        }
        catch (JsonException) { }
        return null;
    }

    static JsonElement? LastLine(string file, string kind)
    {
        long offset = 0; JsonElement? found = null;
        foreach (var line in ReadNew(file, ref offset).Where(l => l.Contains($"\"kind\":\"{kind}\"", StringComparison.Ordinal)))
            try { found = JsonDocument.Parse(line).RootElement.Clone(); } catch (JsonException) { }
        return found;
    }

    /// <summary>A world-making failure already in plain words (the maker's own reason), shown as it is.</summary>
    sealed class MakerProblem(string message) : IOException(message);

    /// <summary>The first line of the host's error file that says what went wrong (not a stack frame), in plain words.</summary>
    static string? FirstError(string log)
    {
        string err = Path.ChangeExtension(log, ".err");
        try
        {
            if (!File.Exists(err)) return null;
            using var s = new FileStream(err, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(s);
            while (r.ReadLine() is { } line)
            {
                string t = line.Trim();
                if (t.Length == 0 || t.StartsWith("at ", StringComparison.Ordinal) || t.StartsWith("---", StringComparison.Ordinal)) continue;
                // C11 A6: in plain words (no exception type, no path; the .err keeps the technical text for a problem report).
                return PlainError.OfHostError(t);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    #endregion

    #region Joining one's own world, invitations

    /// <summary>The invitation of a seat of a world hosted here, as the host's manifest holds it (never shown: the host's own seat).</summary>
    static Invitation? SeatInvitation(LocalWorld w, string seat, HostedWorld h, bool fingerprint = true)
    {
        if (w.Manifest is not { } m || h.Address is null || h.Port == 0) return null;
        string? code = m.Seats is { Length: > 0 } seats ? seats.FirstOrDefault(s => s.Player == seat)?.Invite : seat == "A" ? m.Invite : null;
        if (code is null) return null;
        // The other PC compares its base game files with these (this PC's own join needs no comparison with itself).
        return new Invitation([h.Address], h.Port, seat, code, m.World, BuildIdentity.Current, null, fingerprint ? Fingerprint() : [], h.StartedUtc);
    }

    /// <summary>The hosting player joins their own world as Player A, through the same join as any player.</summary>
    static void JoinOwnWorld(string name, string via)
    {
        var w = WorldNamed(name) ?? (WorldsFolder() is { } data ? LocalWorlds.Read(data, name) : null);
        HostedWorld? h; lock (Hosting) Hosting.TryGetValue(name, out h);
        if (w is null || h is null || h.State != HostState.Ready || SeatInvitation(w, "A", h, fingerprint: false) is not { } inv)
        {
            menuStatus = ("Your world is not running yet: host it first.", true);
            return;
        }
        Log(new { k = "own-world-join", world = name, via, address = h.Address, port = h.Port });
        BeginJoin(inv, via);
    }

    /// <summary>This PC's base game files as the kit fingerprints them (size and SHA-256), read once per game.</summary>
    static (string File, long Bytes, string Sha256)[] Fingerprint()
    {
        if (KenshiFolder() is not { } kenshi) return [];
        var result = new List<(string, long, string)>();
        foreach (string name in KenshiDataFiles)
        {
            string path = Path.Combine(kenshi, "data", name);
            if (!File.Exists(path)) continue;
            (long Bytes, string Sha256) mine;
            lock (Fingerprints)
                if (!Fingerprints.TryGetValue(path, out mine))
                {
                    using var file = File.OpenRead(path);
                    mine = Fingerprints[path] = (file.Length, Convert.ToHexString(SHA256.HashData(file)));
                }
            result.Add((name, mine.Bytes, mine.Sha256));
        }
        return [.. result];
    }

    /// <summary>An invitation in the kit's file format (New-InvitationFile in Crossroads.Kit.psm1); a file indented, the text to copy compact.</summary>
    static string InvitationJson(Invitation inv, bool indented = true) => JsonSerializer.Serialize(new
    {
        format = InvitationFormat, kit = inv.Kit, world = inv.World, seat = inv.Seat, code = inv.Code, hosts = inv.Hosts, port = inv.Port,
        kenshiData = inv.KenshiData.Select(d => new { file = d.File, bytes = d.Bytes, sha256 = d.Sha256 }), created = (inv.Created ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture),
    }, new JsonSerializerOptions { WriteIndented = indented });

    /// <summary>Writes the invitation file of a seat where the host keeps invitations; the file's path, or null with the reason shown.</summary>
    static string? SaveInvitationFile(LocalWorld w, Invitation inv)
    {
        try
        {
            string folder = InvitationFolder(WorldsFolder()!);
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, $"Player-{inv.Seat}-{SafeFileName(w.DisplayName)}.crossroads-invite.json");
            File.WriteAllText(file, InvitationJson(inv));
            Log(new { k = "invitation-saved", world = w.Name, seat = inv.Seat, file });
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { menuStatus = ("The invitation file could not be written: " + PlainError.Of(e), true); Log(new { k = "invitation-write-failed", error = e.Message }); return null; }
    }

    static string SafeFileName(string text)
    {
        var chars = text.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        string s = new string(chars).Trim('-');
        while (s.Contains("--", StringComparison.Ordinal)) s = s.Replace("--", "-", StringComparison.Ordinal);
        return s.Length == 0 ? "world" : s.Length > 32 ? s[..32] : s;
    }

    /// <summary>A pasted invitation: the code decoded, then checked by the invitation file rules. Null with the reason shown when it is refused.</summary>
    static Invitation? PastedInvitation(string text)
    {
        if (InvitationCode.Decode(text, out var problem) is not { } json)
        {
            Log(new { k = "invite-refused", reason = "code", chars = text.Length });
            menuStatus = (problem!, true);
            return null;
        }
        try { return ParseInvitation(json, "The pasted invitation", null); }
        catch (JoinRefused r)
        {
            Log(new { k = "invite-refused", reason = r.Reason, chars = text.Length });
            menuStatus = (r.Reason == "version" ? r.Message + ". Both players need the same Crossroads kit." : "The pasted text is a damaged or edited invitation. Ask the host to copy it again.", true);
            return null;
        }
    }

    #endregion
}

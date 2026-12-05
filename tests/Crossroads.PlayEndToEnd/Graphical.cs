// Kenshi: Crossroads FG1/FG2 slice. GPL-3.0-or-later.
// The real Meitou game client (unmodified GameHost.Run with the injected replica module), driven through Meitou's own agent channel.
// FG2: what the client's own world and the game's own animation system held, tick by tick, against the host's record of the same ticks;
// a rollback with a verified reload; a reload that must be refused; and a control run with the simulation gate off.
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;

namespace Crossroads.Play.Tests;

sealed class GameClient : IDisposable
{
    readonly Process process;
    readonly string control;
    long next = 1000;
    public string Dir { get; }
    public string LogFile => Path.Combine(Dir, "client.jsonl");

    public GameClient(Paths paths, string dir, int port, string invite, bool forward, params (string Name, string Value)[] environment)
        : this(paths, dir, port, invite, forward, frontend: false, environment) { }

    /// <summary>C11 A4: a Crossroads client that starts on the main menu (no invitation to join at once, no save to load).</summary>
    public static GameClient OnMainMenu(Paths paths, string dir, params (string Name, string Value)[] environment) => new(paths, dir, 0, "", true, frontend: true, environment);

    /// <summary>C11 A5: a main-menu client with extra game arguments (the window's size: --size WxH).</summary>
    public static GameClient OnMainMenu(Paths paths, string dir, string[] extra, params (string Name, string Value)[] environment) => new(paths, dir, 0, "", true, frontend: true, environment, extra);

    GameClient(Paths paths, string dir, int port, string invite, bool forward, bool frontend, (string Name, string Value)[] environment, string[]? extra = null)
    {
        Dir = dir; control = Path.Combine(dir, "control");
        Directory.CreateDirectory(control);
        foreach (var f in new[] { "cmd", "out" }) File.Delete(Path.Combine(control, f));
        string exe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Meitou.Game", "release", "MeitouClient.exe"));
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        string[] load = frontend ? [] : ["--load", Path.Combine(dir, "save")];
        string[] arguments = ["--windowed", .. load, "--mods-cfg", Path.Combine(paths.Data, "mods.cfg"), "--control-dir", control, .. extra ?? []];
        foreach (var a in arguments) info.ArgumentList.Add(a);
        if (frontend) { info.Environment.Remove("CROSSROADS_HOST"); info.Environment.Remove("CROSSROADS_INVITE"); info.Environment["CROSSROADS_FRONTEND"] = "1"; }
        else { info.Environment["CROSSROADS_HOST"] = "127.0.0.1:" + port; info.Environment["CROSSROADS_INVITE"] = invite; }
        info.Environment["CROSSROADS_CLIENT_DIR"] = dir;
        info.Environment["CROSSROADS_FORWARD"] = forward ? "1" : "0";
        info.Environment["CROSSROADS_TRACE"] = "1";
        foreach (string name in new[] { "CROSSROADS_TEST_CORRUPT_RESYNC", "CROSSROADS_TEST_LOCAL_SIMULATION" }) info.Environment.Remove(name);
        foreach (var (name, value) in environment) info.Environment[name] = value;
        process = Process.Start(info)!;
        var output = new StreamWriter(Path.Combine(dir, "game-output.log"), append: true) { AutoFlush = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.WriteLine("ERR " + e.Data); };
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
    }

    GameClient(Process process, string control, string dir) { this.process = process; this.control = control; Dir = dir; }

    /// <summary>
    /// C11 A6: a game started the way a tester starts it: the kit's own Play-Crossroads.cmd (its preflight, then the game on the main menu with the
    /// kit's folders), plus the agent channel (-ControlDir) for the test. The process is the launcher, which ends when the game ends. The game's
    /// records are in the kit's runs\&lt;time&gt;-game folder (Dir). <paramref name="environment"/>: test-only controls the game and the host it starts
    /// inherit (the game's own clipboard, loopback hosting, the host's test commands).
    /// </summary>
    public static GameClient ThroughKit(string kit, string controlDir, string kenshi, double seconds, params (string Name, string Value)[] environment)
    {
        Directory.CreateDirectory(controlDir);
        foreach (var f in new[] { "cmd", "out" }) File.Delete(Path.Combine(controlDir, f));
        string runs = Path.Combine(kit, "runs");
        var before = Directory.Exists(runs) ? Directory.GetDirectories(runs).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, WorkingDirectory = kit, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in new[] { "/d", "/c", Path.Combine(kit, "Play-Crossroads.cmd"), "-ControlDir", controlDir, "-NoPause", "-Kenshi", kenshi }) info.ArgumentList.Add(a);
        foreach (string name in info.Environment.Keys.Where(k => k.StartsWith("CROSSROADS_", StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(name);
        foreach (var (name, value) in environment) info.Environment[name] = value;
        var launcher = Process.Start(info)!;
        var output = new StreamWriter(Path.Combine(Path.GetDirectoryName(controlDir)!, Path.GetFileName(controlDir) + "-launcher.log"), append: true) { AutoFlush = true };
        launcher.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.WriteLine(e.Data); };
        launcher.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.WriteLine("ERR " + e.Data); };
        launcher.BeginOutputReadLine(); launcher.BeginErrorReadLine();
        launcher.StandardInput.Close();
        var wait = Stopwatch.StartNew();
        string? run = null;
        while (wait.Elapsed.TotalSeconds < seconds && run is null && !launcher.HasExited)
        {
            if (Directory.Exists(runs)) run = Directory.GetDirectories(runs).Where(d => !before.Contains(d) && d.EndsWith("-game", StringComparison.Ordinal)).OrderBy(d => d).LastOrDefault();
            if (run is null) Thread.Sleep(250);
        }
        return new GameClient(launcher, controlDir, run ?? Path.Combine(runs, "none"));
    }

    public bool Exited => process.HasExited;
    /// <summary>The game process's id (the launcher's for a game started through the kit).</summary>
    public int ProcessId => process.Id;

    /// <summary>One agent-channel command, by the documented protocol: write "id command" beside cmd, rename, wait for the reply line in out.</summary>
    public JsonElement? Send(string command, double seconds = 10)
    {
        long id = next++;
        string cmd = Path.Combine(control, "cmd"), temp = Path.Combine(control, ".t" + id), reply = Path.Combine(control, "out");
        var until = Stopwatch.StartNew();
        while (File.Exists(cmd) && until.Elapsed.TotalSeconds < seconds) Thread.Sleep(50);
        File.WriteAllText(temp, $"{id} {command}\n");
        try { File.Move(temp, cmd); } catch (IOException) { return null; }
        string prefix = "{\"id\":" + id + ",";
        while (until.Elapsed.TotalSeconds < seconds && !process.HasExited)
        {
            if (File.Exists(reply))
            {
                try
                {
                    using var file = new FileStream(reply, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(file);
                    while (reader.ReadLine() is { } line)
                        if (line.StartsWith(prefix, StringComparison.Ordinal)) return JsonDocument.Parse(line).RootElement.Clone();
                }
                catch (Exception e) when (e is IOException or JsonException) { }
            }
            Thread.Sleep(100);
        }
        return null;
    }

    public JsonElement[] Log(string kind)
    {
        if (!File.Exists(LogFile)) return [];
        using var file = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        var found = new List<JsonElement>();
        string needle = "\"k\":\"" + kind + "\"";
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains(needle, StringComparison.Ordinal)) continue;
            try { var json = JsonDocument.Parse(line).RootElement; if (json.GetProperty("k").GetString() == kind) found.Add(json.Clone()); }
            catch (JsonException) { }
        }
        return [.. found];
    }

    public JsonElement? WaitLog(string kind, double seconds, Func<JsonElement, bool>? where = null)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds)
        {
            if (Log(kind).Where(l => where is null || where(l)).Cast<JsonElement?>().FirstOrDefault() is { } hit) return hit;
            if (process.HasExited) return null;
            Thread.Sleep(100);
        }
        return null;
    }

    public (float X, float Z)? Position()
    {
        if (Send("observe --brief") is not { } reply || !reply.TryGetProperty("data", out var data) || !data.TryGetProperty("pos", out var pos)) return null;
        return (pos[0].GetSingle(), pos[1].GetSingle());
    }

    /// <summary>Waits for the world screen. Returns the seconds it took, or null.</summary>
    public double? Boot(double seconds = 300, string screen = "world")
    {
        var boot = Stopwatch.StartNew();
        while (boot.Elapsed.TotalSeconds < seconds && !Exited)
        {
            if (Screen() == screen) return boot.Elapsed.TotalSeconds;
            Thread.Sleep(1000);
        }
        return null;
    }

    /// <summary>The top screen the game reports (world, title, menu, message, ...); null when it does not answer.</summary>
    public string? Screen() => Send("state", 5) is { } s && s.TryGetProperty("data", out var d) && d.TryGetProperty("screen", out var sc) ? sc.GetString() : null;

    /// <summary>Waits until the game reports the screen; the seconds it took, or null.</summary>
    public double? WaitScreen(string screen, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds && !Exited) { if (Screen() == screen) return until.Elapsed.TotalSeconds; Thread.Sleep(250); }
        return null;
    }

    /// <summary>C11 A4: the module's own account of the session (crossroads-status).</summary>
    public JsonElement? Session()
    {
        if (Send("crossroads-status", 5) is not { } reply || !reply.TryGetProperty("data", out var data) || !data.TryGetProperty("text", out var text) || text.GetString() is not { } json) return null;
        try { return JsonDocument.Parse(json).RootElement.Clone(); } catch (JsonException) { return null; }
    }

    public int ExitCode => process.HasExited ? process.ExitCode : int.MinValue;
    public bool WaitExit(double seconds) => process.WaitForExit(TimeSpan.FromSeconds(seconds));

    public JsonElement? Authority() => Log("authority").Cast<JsonElement?>().LastOrDefault();
    public void Quit() { Send("quit", 5); if (!process.WaitForExit(15000)) Dispose(); }
    public void Dispose() { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } process.WaitForExit(5000); process.Dispose(); }
}

static class Graphical
{
    static string I(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    static float F(JsonElement e, string name) => e.GetProperty(name).GetSingle();
    static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();
    static bool Has(JsonElement? e) => e is { ValueKind: JsonValueKind.Object };

    /// <summary>The share of the body the game's animation system gives to locomotion clips (walk, jog, run, sprint), from the client's own layers.</summary>
    internal static float Locomotion(JsonElement applied)
    {
        if (!applied.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array) return 0;
        float lower = 0, upper = 0;
        foreach (var layer in layers.EnumerateArray())
        {
            string name = layer[0].GetString()!.ToLowerInvariant();
            if (!(name.Contains("walk") || name.Contains("jog") || name.Contains("run") || name.Contains("sprint"))) continue;
            if (name.Contains("upper")) upper += layer[1].GetSingle(); else lower += layer[1].GetSingle();
        }
        return MathF.Max(lower, upper);
    }

    internal sealed record Walk(Dictionary<long, float[]> Path, JsonElement[] Applied, int Fresh, bool Ordered, float WorstPosition, float WorstYaw, float WorstSpeed, float MaxClientStep, float MaxHostStep,
        int MovingTicks, int HeldTicks, long FirstTick, long LastTick);

    /// <summary>The client's own record of each applied host tick of a walk against the host's record of that tick.</summary>
    /// <remarks>Host ticks start again from the checkpoint's tick after a rollback, so a walk is looked up within one world instance of the client.</remarks>
    internal static Walk Compare(JsonElement arrived, GameClient game, int epoch = 1, string kind = "applied", ulong? person = null)
    {
        var path = arrived.GetProperty("path").EnumerateArray().ToDictionary(p => (long)p[0].GetSingle(), p => p.EnumerateArray().Select(v => v.GetSingle()).ToArray());
        long first = path.Keys.Min(), last = path.Keys.Max();
        // FG3: `kind` is "applied" (the client's own character) or "peer" (the other seat's character as this client holds it).
        var all = game.Log(kind).Where(a => a.GetProperty("epoch").GetInt32() == epoch && (person is null || a.GetProperty("n").GetUInt64() == person)).ToArray();
        var window = all.Where(a => L(a, "ht") >= first && L(a, "ht") <= last).ToArray();
        var fresh = window.Where(a => a.GetProperty("fresh").GetBoolean() && path.ContainsKey(L(a, "ht"))).ToArray();
        bool ordered = fresh.Zip(fresh.Skip(1)).All(p => L(p.Second, "ht") > L(p.First, "ht"));
        float worstP = 0, worstY = 0, worstS = 0, clientStep = 0, hostStep = 0;
        foreach (var a in fresh)
        {
            var h = path[L(a, "ht")];
            worstP = MathF.Max(worstP, Vector3.Distance(new(h[1], h[2], h[3]), new(F(a, "x"), F(a, "y"), F(a, "z"))));
            worstY = MathF.Max(worstY, MathF.Abs(h[4] - F(a, "yaw"))); worstS = MathF.Max(worstS, MathF.Abs(h[5] - F(a, "speed")));
        }
        foreach (var (p, q) in window.Zip(window.Skip(1))) clientStep = MathF.Max(clientStep, Vector2.Distance(new(F(p, "x"), F(p, "z")), new(F(q, "x"), F(q, "z"))));
        var ticks = path.Keys.Order().ToArray();
        foreach (var (p, q) in ticks.Zip(ticks.Skip(1))) if (q == p + 1) hostStep = MathF.Max(hostStep, Vector2.Distance(new(path[p][1], path[p][3]), new(path[q][1], path[q][3])));
        int moving = fresh.Select(a => (F(a, "x"), F(a, "z"))).Distinct().Count();
        return new(path, window, fresh.Length, ordered, fresh.Length == 0 ? float.NaN : worstP, worstY, worstS, clientStep, hostStep, moving, window.Count(a => !a.GetProperty("fresh").GetBoolean()), first, last);
    }

    public static void Run(Paths paths, string baseName, string run, string outDir, InstanceFile instance, Position offset, Func<int> nextPort,
        Action<string, bool, string> check, Dictionary<string, object?> measures)
    {
        string meitouSaves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou", "save");
        string savesBefore = Directory.Exists(meitouSaves) ? Directory.GetLastWriteTimeUtc(meitouSaves).Ticks.ToString() : "absent";
        string Shot(string name) => Path.Combine(outDir, name + ".png");
        var shots = new List<string>();
        void Screenshot(GameClient game, string name) { shots.Add(Shot(name)); game.Send("screenshot " + Shot(name), 20); }

        // =============== A. ordinary play: identity, idle authority, a host-executed walk, commitment ===============
        string name = "gfx-" + run; paths.Clone(baseName, name);
        int port = nextPort();
        Guid operation = default; Position? orderTarget = null; float[]? committedSeat = null;
        using (var host = new HostProcess(paths, name, port, Path.Combine(outDir, name + "-host.log")))
        {
            if (host.Wait("listening", 180) is null) { check("GFX.0 host", false, host.Errors); return; }
            using var game = new GameClient(paths, Path.Combine(outDir, "client"), port, instance.Invite, forward: true);
            double? boot = game.Boot();
            var joined = game.Log("joined").FirstOrDefault(); var self = game.Log("self-check").FirstOrDefault(); var gate = game.Log("gate").FirstOrDefault();
            check("GFX.1 real Meitou client joined from the verified checkpoint", boot is not null && Has(joined) && Has(self) && self.GetProperty("ok").GetBoolean()
                && L(joined, "revision") == 0 && host.Logged("state-subscribed").Length == 1,
                boot is { } b ? $"world screen after {b:0} s; checkpoint verified at revision 0 ({joined.GetProperty("characters")} characters, verify {joined.GetProperty("verifyMs")} ms, write {joined.GetProperty("writeMs")} ms) and loaded by the game's own loader; order interception self-check passed"
                    : $"exited {game.Exited}; see {game.Dir}");
            if (boot is null) return;
            measures["client.bootSeconds"] = Math.Round(boot.Value, 1);
            measures["client.checkpointVerifyMs"] = joined.GetProperty("verifyMs").GetDouble(); measures["client.checkpointWriteMs"] = joined.GetProperty("writeMs").GetDouble();
            string[] denied = Has(gate) ? [.. gate.GetProperty("denied").EnumerateArray().Select(x => x.GetString()!)] : [];
            string[] allowed = Has(gate) ? [.. gate.GetProperty("allowed").EnumerateArray().Select(x => x.GetString()!)] : [];
            check("GFX.2 simulation gate installed", Has(gate) && gate.GetProperty("installed").GetBoolean() && denied.Length >= 60
                && new[] { "AiSystem.Think", "MovementSystem.Move", "CombatSystem.Move", "BodySystem.Act", "World.RunDecisions", "PopulationSystem.SpawnSquad(members)" }.All(denied.Contains)
                && allowed.All(a => a.Split('.')[0] is "AnimationSystem" or "RagdollSystem" or "WeatherSystem" or "PopulationSystem" or "PlayerSystem"),
                $"{denied.Length} simulation entry points gated on the replica world; still running: {string.Join(", ", allowed)}");
            measures["client.gatedEntryPoints"] = denied.Length; measures["client.allowedPhases"] = allowed;

            // Identity and position of everyone near, at one host tick, from both sides.
            game.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
            Thread.Sleep(12000);
            var hostSamples = host.Logged("frame-sample").ToDictionary(s => L(s, "tick"));
            var sample = game.Log("people").LastOrDefault(p => hostSamples.ContainsKey(L(p, "ht")));
            if (Has(sample))
            {
                var hs = hostSamples[L(sample, "ht")].GetProperty("people").EnumerateArray().ToDictionary(p => p[0].GetUInt64(), p => (Name: p[1].GetString()!, X: p[2].GetSingle(), Z: p[3].GetSingle()));
                var cs = sample.GetProperty("people").EnumerateArray().ToDictionary(p => p[0].GetUInt64(), p => (Name: p[1].GetString()!, X: p[2].GetSingle(), Z: p[3].GetSingle()));
                ulong own = hs.Keys.Min(); var me = hs[own];
                float Far((string Name, float X, float Z) p) => Vector2.Distance(new(p.X, p.Z), new(me.X, me.Z));
                var near = hs.Where(p => Far(p.Value) <= 3000).ToArray();
                int nearMatched = near.Count(p => cs.ContainsKey(p.Key)), names = cs.Count(p => hs.TryGetValue(p.Key, out var h) && h.Name == p.Value.Name);
                int foreign = cs.Keys.Count(k => !hs.ContainsKey(k)), unkeyed = sample.GetProperty("unkeyed").GetInt32();
                float worst = cs.Where(p => hs.ContainsKey(p.Key)).Max(p => Vector2.Distance(new(p.Value.X, p.Value.Z), new(hs[p.Key].X, hs[p.Key].Z)));
                float nearestMissing = hs.Where(p => !cs.ContainsKey(p.Key)).Select(p => Far(p.Value)).DefaultIfEmpty(float.NaN).Min();
                var cam = game.Send("state", 5); var camera = game.Log("camera").FirstOrDefault();
            float camOff = cam is { } cs0 && cs0.TryGetProperty("data", out var cd) && cd.TryGetProperty("camera", out var cc) && cd.TryGetProperty("player", out var cp)
                ? Vector2.Distance(new(cc.GetProperty("x").GetSingle(), cc.GetProperty("z").GetSingle()), new(cp.GetProperty("x").GetSingle(), cp.GetProperty("z").GetSingle())) : float.NaN;
            check("GFX.20 the client's camera opens on the seat's character", Has(camera) && camOff <= 50, $"the game's own state: camera pivot {camOff:0.0} units from the character (the checkpoint's own view points at the world origin)");
            check("GFX.3 character identity and nearby NPC agreement", nearMatched == near.Length && near.Length >= 10 && names == cs.Count - foreign && foreign == 0 && unkeyed == 0 && worst <= 0.05f,
                    $"host tick {L(sample, "ht")}: {nearMatched} of {near.Length} host characters within 3000 units are on the client under the same person number and name; {cs.Count} of {hs.Count} streamed characters matched in all, "
                    + $"worst position difference {worst:0.0000}; client characters unknown to the host: {foreign}, without a person key: {unkeyed}; nearest host character not materialised on the client: {nearestMissing:0} units away");
                measures["client.matched"] = cs.Count; measures["client.hostPeople"] = hs.Count; measures["client.nearMatched"] = nearMatched; measures["client.near"] = near.Length;
                measures["client.foreignCharacters"] = foreign; measures["client.nearestUnmaterialised"] = float.IsNaN(nearestMissing) ? null : MathF.Round(nearestMissing);
            }
            else check("GFX.3 character identity and nearby NPC agreement", false, "no client sample at a sampled host tick");

            // Idle: the client sends nothing. Whatever moves on it must be the host's doing, tick for tick.
            var idle0 = game.Authority(); var people0 = game.Log("people").LastOrDefault();
            Thread.Sleep(9000);
            var idle1 = game.Authority(); var people1 = game.Log("people").LastOrDefault();
            int movedOnClient = 0, movedOnHost = 0;
            if (Has(people0) && Has(people1))
            {
                hostSamples = host.Logged("frame-sample").ToDictionary(s => L(s, "tick"));
                Dictionary<ulong, Vector2> At(JsonElement s) => s.GetProperty("people").EnumerateArray().ToDictionary(p => p[0].GetUInt64(), p => new Vector2(p[2].GetSingle(), p[3].GetSingle()));
                var c0 = At(people0); var c1 = At(people1);
                movedOnClient = c0.Count(p => c1.TryGetValue(p.Key, out var q) && Vector2.Distance(p.Value, q) > 1);
                if (hostSamples.TryGetValue(L(people0, "ht"), out var h0s) && hostSamples.TryGetValue(L(people1, "ht"), out var h1s))
                { var h0 = At(h0s); var h1 = At(h1s); movedOnHost = c0.Keys.Count(k => h0.ContainsKey(k) && h1.ContainsKey(k) && Vector2.Distance(h0[k], h1[k]) > 1); }
            }
            check("GFX.4 an idle client advances nothing on its own", Has(idle0) && Has(idle1) && L(idle1!.Value, "violations") == 0 && L(idle1.Value, "checkedTicks") - L(idle0!.Value, "checkedTicks") >= 150
                && L(idle1.Value, "deniedCalls") > L(idle0.Value, "deniedCalls") && L(idle1.Value, "snaps") == 0 && movedOnClient == movedOnHost && movedOnHost > 0 && game.Log("forwarded").Length == 0,
                Has(idle1) ? $"{L(idle1!.Value, "checkedTicks")} client ticks checked: {L(idle1.Value, "violations")} characters ever found away from their last host-authorized position (largest drift {F(idle1.Value, "maxDrift"):0.###}); "
                    + $"{L(idle1.Value, "deniedCalls")} simulation calls refused; in 9 idle seconds {movedOnHost} NPCs moved on the host and the same {movedOnClient} moved on the client; "
                    + $"{L(idle1.Value, "membersRefused")} characters the client's own population would have created were not" : "no authority line");

            // The order.
            game.Send("select --squad");
            var before = game.Position();
            if (before is null) { check("GFX.5 order", false, "observe gave no position"); return; }
            float tx = before.Value.X + offset.X, tz = before.Value.Z + offset.Z;
            // The camera on the middle of the way, close enough to see the body.
            game.Send($"camera set --pos {I(before.Value.X + offset.X / 2)} {I(before.Value.Z + offset.Z / 2)} --zoom 160", 5);
            Thread.Sleep(1500);
            Screenshot(game, "client-at-rest-before");
            var rest = game.Log("applied").LastOrDefault();
            var order = game.Send($"order move {I(tx)} {I(tz)}", 10);
            var forwarded = game.WaitLog("forwarded", 10);
            // No screenshots during this walk: a screenshot stalls the client for several ticks, and this walk is the measured one.
            var done = game.WaitLog("host", 120, l => l.GetProperty("kind").GetString() == "result");
            var admitted = game.Log("host").FirstOrDefault(l => l.GetProperty("kind").GetString() == PlayWire.AdmittedKind);
            Thread.Sleep(2500);
            Screenshot(game, "client-at-rest-after");
            var after = game.Position();
            var disk = paths.Evidence(name);
            if (forwarded is { } fw) { operation = fw.GetProperty("operation").GetGuid(); orderTarget = new(F(fw, "x"), F(fw, "y"), F(fw, "z")); }
            check("GFX.5 the click was forwarded, executed by the host and committed", forwarded is not null && Has(admitted) && done is { } r && r.GetProperty("status").GetString() == "Accepted"
                && disk is { Revision: 1, Receipts: 1, Head: 1, Pending: null } && host.Logged("admitted").Any(a => a.GetProperty("operation").GetGuid() == operation),
                $"agent order reply ok={order?.GetProperty("ok")}; client forwarded, host admitted the same operation (provisional), result {done?.GetProperty("status")}; on disk revision {disk.Revision}, witness head {disk.Head}");

            var arrived = host.Logged("arrived").LastOrDefault(); var committed = host.Logged("committed").LastOrDefault();
            if (Has(arrived) && Has(committed))
            {
                committedSeat = [.. committed.GetProperty("seat").EnumerateArray().Select(v => v.GetSingle())];
                var walk = Compare(arrived, game);
                check("GFX.6 client state equals host state for every applied walk tick", walk.Fresh >= walk.Path.Count * 0.9 && walk.Ordered && walk.WorstPosition <= 0.05f && walk.WorstYaw <= 0.001f && walk.WorstSpeed <= 0.01f && walk.MovingTicks >= 20,
                    $"{walk.Fresh} of {walk.Path.Count} host walk ticks applied on the client, in host order; worst difference: position {walk.WorstPosition:0.0000}, facing {walk.WorstYaw:0.0000} rad, speed {walk.WorstSpeed:0.000}");
                measures["client.appliedWalkTicks"] = walk.Fresh; measures["host.walkTicks"] = walk.Path.Count; measures["client.worstPositionError"] = float.IsNaN(walk.WorstPosition) ? null : walk.WorstPosition;
                measures["client.heldTicksInWalk"] = walk.HeldTicks; measures["client.maxStepInWalk"] = walk.MaxClientStep; measures["host.maxStepInWalk"] = walk.MaxHostStep;

                // What the game's own animation system did with it, from the client's layers: beginning, continuing, arriving, stopping.
                var all = game.Log("applied");
                // The host's record runs three ticks past the stop (arrival is "at rest for three ticks"): the walk ends at its last moving tick.
                long lastMoving = walk.Path.Where(p => p.Value[5] > 0).Max(p => p.Key);
                int end = Array.FindLastIndex(all, a => L(a, "ht") <= lastMoving);
                var inWalk = all.Take(end + 1).Where(a => L(a, "ht") >= walk.FirstTick).ToArray();
                var afterWalk = all.Skip(end + 1).ToArray();
                float restShare = Has(rest) ? Locomotion(rest) : float.NaN;
                int started = Array.FindIndex(inWalk, a => Locomotion(a) >= 0.5f);
                JsonElement[] steady = started < 0 ? [] : [.. inWalk.Skip(started).Where(a => F(a, "speed") > 1)];
                int dips = steady.Count(a => Locomotion(a) < 0.3f);
                int phaseStalls = steady.Zip(steady.Skip(1)).Count(p => p.First.GetProperty("fresh").GetBoolean() && p.Second.GetProperty("fresh").GetBoolean() && F(p.First, "phase") == F(p.Second, "phase"));
                var mid = inWalk.Skip(inWalk.Length / 4).Take(inWalk.Length / 2).ToArray();
                float heading = MathF.Atan2(offset.X, offset.Z);
                float facing = mid.Length == 0 ? float.NaN : mid.Max(a => MathF.Abs(MathF.IEEERemainder(F(a, "yaw") - heading, MathF.Tau)));
                int settled = Array.FindIndex(afterWalk, a => Locomotion(a) < 0.05f);
                bool stays = settled >= 0 && afterWalk.Skip(settled).All(a => Locomotion(a) < 0.05f && F(a, "speed") == 0 && a.GetProperty("task").GetInt32() == 0);
                bool tasks = inWalk.All(a => a.GetProperty("task").GetInt32() == 2);
                string during = steady.Length == 0 ? "" : string.Join(" + ", steady[steady.Length / 2].GetProperty("layers").EnumerateArray().Select(l => $"{l[0].GetString()} {l[1].GetSingle():0.00}"));
                check("GFX.7 the game's animation follows the walk: begins, continues, arrives, stops", restShare == 0 && started is >= 0 and <= 20 && steady.Length >= 20 && dips == 0 && phaseStalls == 0 && facing <= 0.2f
                    && settled is >= 0 and <= 60 && stays && tasks,
                    $"at rest: locomotion share {restShare:0.00}; walking clips lead after {started} ticks and hold for {steady.Length} ticks with {dips} drop-outs and {phaseStalls} stalled step cycles (e.g. {during}); "
                    + $"facing within {facing:0.000} rad of the direction of travel; task GoTo throughout: {tasks}; {settled} ticks after the host's last moving tick the locomotion clips are gone and stay gone (speed 0, task Idle): {stays}");
                measures["animation.ticksToWalk"] = started; measures["animation.walkTicks"] = steady.Length; measures["animation.dropOuts"] = dips; measures["animation.ticksToRest"] = settled;
                var authority = game.Authority();
                check("GFX.8 no teleport, no local movement during the walk", Has(authority) && L(authority!.Value, "snaps") == 0 && L(authority.Value, "violations") == 0 && walk.MaxClientStep <= walk.MaxHostStep * 2.5f + 0.01f,
                    $"largest client step in one tick {walk.MaxClientStep:0.00} units (host {walk.MaxHostStep:0.00}); {walk.HeldTicks} client ticks without a new host frame; placements {(Has(authority) ? L(authority!.Value, "snaps") : -1)}; authority violations {(Has(authority) ? L(authority!.Value, "violations") : -1)}");
            }
            else check("GFX.6 client state equals host state for every applied walk tick", false, "the host logged no arrival");
            check("GFX.9 the game's own view moved to the host's result", after is { } a && Vector2.Distance(new(a.X, a.Z), new(tx, tz)) <= 10.5f && Vector2.Distance(new(a.X, a.Z), new(before.Value.X, before.Value.Z)) > 20,
                after is { } v ? $"Meitou's own observe: {I(before.Value.X)},{I(before.Value.Z)} -> {I(v.X)},{I(v.Z)}; {Vector2.Distance(new(v.X, v.Z), new(tx, tz)):0.0} from the target" : "no position");
            // Since the v0.22.2 nightly the game ticks its world on a thread of its own while it draws (tick ahead, default "Always"). The checks above
            // (GFX.4, GFX.6, GFX.8) then hold for ticks run on that thread; this one shows that they were, and that no replica tick ever overlapped another.
            var threads = game.Authority();
            long ahead = Has(threads) ? L(threads!.Value, "aheadTicks") : -1, other = Has(threads) ? L(threads!.Value, "otherTicks") : -1;
            check("GFX.21 the replica ticks on the game's tick-ahead thread, one tick at a time", Has(threads) && ahead > 0 && L(threads!.Value, "tickOverlaps") == 0,
                Has(threads) ? $"{ahead} replica ticks ran on the game's tick-ahead thread (Meitou.Tick) and {other} on another thread ({100.0 * ahead / Math.Max(1, ahead + other):0.0}% ahead); "
                    + $"overlapping replica ticks: {L(threads!.Value, "tickOverlaps")}; authority violations meanwhile {L(threads.Value, "violations")}" : "no authority line");
            if (Has(threads)) { measures["client.aheadTicks"] = ahead; measures["client.otherTicks"] = other; }
            var stats = game.Authority();
            if (Has(stats)) foreach (string key in new[] { "frames", "holds", "skipped", "dropped", "snaps", "clockCorrections" }) measures["client." + key] = L(stats!.Value, key);
            measures["client.blockedOrders"] = game.Log("order-blocked").Length;
            var progress = host.Logged("world-advancing").LastOrDefault();
            if (Has(progress)) foreach (string key in new[] { "tickAvgMs", "tickP99Ms", "streamed", "frameBytesPerSecond" }) measures["hostWithClient." + key] = progress.GetProperty(key).ToString();
            if (Has(committed)) measures["commitWithClient.holdMs"] = committed.GetProperty("holdMs").ToString();
            game.Quit();
            File.WriteAllText(paths.StopFile(name), ""); host.WaitExit(30);
        }

        // =============== B. a fresh host process: restoration, facing, forwarding disabled, duplicate ===============
        port = nextPort();
        using (var host = new HostProcess(paths, name, port, Path.Combine(outDir, name + "-host.log")))
        {
            if (host.Wait("listening", 180) is null) { check("GFX.10 fresh host", false, host.Errors); return; }
            var loaded = host.Logged("world-loaded").LastOrDefault();
            float[] seat = Has(loaded) ? [.. loaded.GetProperty("seat").EnumerateArray().Select(v => v.GetSingle())] : [];
            using (var game = new GameClient(paths, Path.Combine(outDir, "client-forwarding-off"), port, instance.Invite, forward: false))
            {
                if (game.Boot() is null) { check("GFX.10 fresh-process recovery", false, "the client did not reach the world screen"); return; }
                Thread.Sleep(8000);
                var joined = game.Log("joined").FirstOrDefault(); var own = game.Log("applied").LastOrDefault();
                bool same = committedSeat is not null && seat.Length == 4 && Vector3.Distance(new(seat[0], seat[1], seat[2]), new(committedSeat[0], committedSeat[1], committedSeat[2])) <= 0.001f && MathF.Abs(seat[3] - committedSeat[3]) <= 0.001f;
                bool client = Has(own) && committedSeat is not null && Vector3.Distance(new(F(own, "x"), F(own, "y"), F(own, "z")), new(committedSeat[0], committedSeat[1], committedSeat[2])) <= 0.05f && MathF.Abs(F(own, "yaw") - committedSeat[3]) <= 0.001f;
                check("GFX.10 fresh-process recovery keeps position and facing", Has(joined) && L(joined, "revision") == 1 && same && client,
                    committedSeat is null || seat.Length != 4 ? "no committed seat record" : $"committed at {I(committedSeat[0])},{I(committedSeat[2])} facing {committedSeat[3]:0.0000} rad; a fresh host process loads {I(seat[0])},{I(seat[2])} facing {seat[3]:0.0000}; "
                        + $"a fresh client joins at revision {(Has(joined) ? L(joined, "revision") : -1)} and shows {(Has(own) ? I(F(own, "x")) + "," + I(F(own, "z")) + " facing " + F(own, "yaw").ToString("0.0000") : "nothing")}");
                game.Send("select --squad");
                var before = game.Position(); int admittedBefore = host.Logged("admitted").Length;
                if (before is { } b0) game.Send($"order move {I(b0.X - offset.X)} {I(b0.Z - offset.Z)}", 10);
                Thread.Sleep(4000);
                var after = game.Position(); var authority = game.Authority();
                check("GFX.11 with forwarding disabled the same order moves nothing", before is { } p && after is { } q && Vector2.Distance(new(p.X, p.Z), new(q.X, q.Z)) <= 0.05f
                    && game.Log("order-blocked").Length >= 1 && game.Log("forwarded").Length == 0 && host.Logged("admitted").Length == admittedBefore && paths.Evidence(name).Revision == 1
                    && Has(authority) && L(authority!.Value, "violations") == 0,
                    $"order intercepted and dropped; character did not move; the host admitted nothing; revision stays 1; authority violations {(Has(authority) ? L(authority!.Value, "violations") : -1)}");
                game.Quit();
            }
            Thread.Sleep(500);
            using (var seatAgain = new Control(port))
            {
                var hello = seatAgain.Hello(instance.Invite);
                var duplicate = orderTarget is null || hello.State is null ? null : seatAgain.Ask(seatAgain.Move(hello.State, operation, orderTarget));
                check("GFX.12 the client's committed order is a Duplicate after restart", duplicate is { Status: "Duplicate", Receipt: not null } && duplicate.Receipt.Operation == operation && paths.Evidence(name) is { Revision: 1, Receipts: 1 },
                    $"{duplicate?.Status} with the original receipt; one receipt in total");
            }
            File.WriteAllText(paths.StopFile(name), ""); host.WaitExit(30);
        }

        // =============== C. a hostile stream and a rollback: refusal of stale state, then a verified reload ===============
        name = "gfxr-" + run; paths.Clone(baseName, name); port = nextPort();
        using (var host = new HostProcess(paths, name, port, Path.Combine(outDir, name + "-host.log"), fault: "throw:after-capture", stream: "skip,burst,stale"))
        {
            if (host.Wait("listening", 180) is null) { check("GFX.13 host", false, host.Errors); return; }
            using var game = new GameClient(paths, Path.Combine(outDir, "client-rollback"), port, instance.Invite, forward: true);
            if (game.Boot() is null) { check("GFX.13 hostile stream", false, "the client did not reach the world screen"); return; }
            game.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
            Thread.Sleep(10000);
            game.Send("select --squad");
            var before = game.Position();
            if (before is null) { check("GFX.13 hostile stream", false, "observe gave no position"); return; }
            float tx = before.Value.X + offset.X, tz = before.Value.Z + offset.Z;
            game.Send($"camera set --pos {I(before.Value.X + offset.X / 2)} {I(before.Value.Z + offset.Z / 2)} --zoom 160", 5);
            game.Send($"order move {I(tx)} {I(tz)}", 10);
            var result = game.WaitLog("host", 120, l => l.GetProperty("kind").GetString() == "result");
            var arrived = host.Logged("arrived").LastOrDefault();
            var complete = game.WaitLog("resync-complete", 240); var halted = game.Log("halted").FirstOrDefault();
            Thread.Sleep(6000);
            Screenshot(game, "client-after-rollback");
            var authority = game.Authority(); JsonElement refused = Has(authority) ? authority!.Value.GetProperty("refused") : default;
            var hostStats = host.Logged("world-advancing").LastOrDefault();
            if (Has(arrived) && Has(authority))
            {
                var walk = Compare(arrived, game);
                check("GFX.13 skipped, delayed and stale frames are handled safely", walk.Fresh >= 20 && walk.Ordered && walk.WorstPosition <= 0.05f && L(refused, "staleTick") > 0 && L(refused, "unknownExecution") + L(refused, "pastExecution") > 0
                    && L(refused, "wrongWorld") > 0 && L(authority!.Value, "snaps") == 0 && L(authority.Value, "violations") == 0 && walk.MaxClientStep <= 60,
                    $"host stream: one frame in four never sent, ten held and delivered together, {(Has(hostStats) ? L(hostStats, "poisonedFrames") : -1)} poisoned frames (positions displaced by 500 units). Client: refused {L(refused, "staleTick")} old or repeated ticks, "
                    + $"{L(refused, "unknownExecution") + L(refused, "pastExecution")} of another execution, {L(refused, "wrongWorld")} of another world; {walk.Fresh} of {walk.Path.Count} walk ticks applied in host order, worst position difference {walk.WorstPosition:0.0000}; "
                    + $"largest step in one client tick {walk.MaxClientStep:0.00} units (host {walk.MaxHostStep:0.00}); {walk.HeldTicks} held ticks; placements {L(authority!.Value, "snaps")}; authority violations {L(authority!.Value, "violations")}");
                measures["adverse.appliedWalkTicks"] = walk.Fresh; measures["adverse.hostWalkTicks"] = walk.Path.Count; measures["adverse.maxClientStep"] = walk.MaxClientStep; measures["adverse.heldTicks"] = walk.HeldTicks;
                measures["adverse.refused"] = refused.ToString();
            }
            else check("GFX.13 skipped, delayed and stale frames are handled safely", false, "no walk or no authority line");

            var begin = game.Log("resync-begin").FirstOrDefault(); var checkpoint = game.Log("resync-checkpoint").FirstOrDefault(); var requested = game.Log("resync-load-requested").FirstOrDefault();
            var disk = paths.Evidence(name); var now = game.Position(); var sent = host.Logged("resync-sent").FirstOrDefault();
            var worlds = game.Log("world");
            long refusedDuring = Has(authority) ? L(refused, "resyncing") + L(refused, "pastExecution") : 0;
            check("GFX.14 host rollback: the client reloads the verified checkpoint and resumes", result is { } nc && nc.GetProperty("status").GetString() == "NotCommitted" && Has(sent) && Has(begin) && Has(checkpoint) && Has(requested)
                && complete is { } done && !Has(halted) && checkpoint.GetProperty("digest").GetString() == disk.Digest && L(checkpoint, "revision") == 0 && disk is { Revision: 0, Receipts: 0, Head: 0 }
                && done.GetProperty("execution").GetGuid() == sent.GetProperty("execution").GetGuid() && F(done, "ownOff") <= 0.05f && worlds.Length == 2
                && now is { } p && Vector2.Distance(new(p.X, p.Z), new(before.Value.X, before.Value.Z)) <= 0.3f && Has(authority) && L(authority!.Value, "matched") > 0 && authority.Value.GetProperty("phase").GetString() == "Live",
                complete is { } c ? $"result {result?.GetProperty("status")}; notice for execution {sent.GetProperty("execution").GetGuid().ToString()[..8]} at revision 0; {refusedDuring} frames refused from the notice on; checkpoint digest equals the committed file "
                    + $"({disk.Digest[..12]}), receipts and revision equal the host's statement; loaded by the game's own load path between ticks (world instance {worlds.Length}); the seat's character is {F(c, "ownOff"):0.0000} units from the committed position "
                    + $"and back at its start in the game's own view; live again after {c.GetProperty("totalMs")} ms (decode {c.GetProperty("decodeMs")} ms, write {c.GetProperty("writeMs")} ms)"
                    : $"no resync-complete; halted: {(Has(halted) ? halted.GetProperty("reason").GetString() : "no")}; result {result?.GetProperty("status")}");
            if (complete is { } timing) { measures["resync.totalMs"] = timing.GetProperty("totalMs").GetDouble(); measures["resync.decodeMs"] = timing.GetProperty("decodeMs").GetDouble(); measures["resync.writeMs"] = timing.GetProperty("writeMs").GetDouble(); }
            if (game.Log("resync-loaded").FirstOrDefault() is { ValueKind: JsonValueKind.Object } rl) measures["resync.gameLoadMs"] = rl.GetProperty("loadMs").GetDouble();
            if (complete is null) return;

            // The same order again, on the recovered world.
            int results = game.Log("host").Count(l => l.GetProperty("kind").GetString() == "result");
            int arrivals = host.Logged("arrived").Length;
            game.Send("select --squad");
            game.Send($"camera set --pos {I(before.Value.X + offset.X / 2)} {I(before.Value.Z + offset.Z / 2)} --zoom 160", 5);
            Thread.Sleep(1000);
            game.Send($"order move {I(tx)} {I(tz)}", 10);
            foreach (int i in new[] { 1, 2, 3 }) { Thread.Sleep(450); Screenshot(game, "client-mid-walk-" + i); }
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed.TotalSeconds < 120 && game.Log("host").Count(l => l.GetProperty("kind").GetString() == "result") <= results) Thread.Sleep(200);
            var retry = game.Log("host").LastOrDefault(l => l.GetProperty("kind").GetString() == "result");
            Thread.Sleep(2500);
            Screenshot(game, "client-after-recovery-walk");
            JsonElement again = host.Logged("arrived").Length > arrivals ? host.Logged("arrived").Last() : default;
            var final = game.Position(); disk = paths.Evidence(name); authority = game.Authority();
            var second = Has(again) ? Compare(again, game, epoch: 2) : null;
            check("GFX.15 after recovery the same order is executed and committed once", Has(retry) && retry.GetProperty("status").GetString() == "Accepted" && disk is { Revision: 1, Receipts: 1, Head: 1, Pending: null }
                && second is { Ordered: true, WorstPosition: <= 0.05f, Fresh: >= 20 } && final is { } f && Vector2.Distance(new(f.X, f.Z), new(tx, tz)) <= 10.5f && Has(authority) && L(authority!.Value, "violations") == 0,
                $"result {(Has(retry) ? retry.GetProperty("status").GetString() : "none")}; on disk revision {disk.Revision}, {disk.Receipts} receipt; {second?.Fresh} walk ticks applied with worst position difference {second?.WorstPosition:0.0000}; authority violations {(Has(authority) ? L(authority!.Value, "violations") : -1)}");
            game.Quit();
            File.WriteAllText(paths.StopFile(name), ""); host.WaitExit(30);
        }

        // =============== D. a reload that must be refused, and the gate's control run ===============
        name = "gfxh-" + run; paths.Clone(baseName, name); port = nextPort();
        using (var host = new HostProcess(paths, name, port, Path.Combine(outDir, name + "-host.log"), fault: "throw:after-capture"))
        {
            if (host.Wait("listening", 180) is null) { check("GFX.16 host", false, host.Errors); return; }
            using (var game = new GameClient(paths, Path.Combine(outDir, "client-refused-recovery"), port, instance.Invite, forward: true, ("CROSSROADS_TEST_CORRUPT_RESYNC", "1")))
            {
                if (game.Boot() is null) { check("GFX.16 failed recovery", false, "the client did not reach the world screen"); return; }
                game.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
                Thread.Sleep(10000);
                game.Send("select --squad");
                var before = game.Position();
                if (before is { } b0) game.Send($"order move {I(b0.X + offset.X)} {I(b0.Z + offset.Z)}", 10);
                var halted = game.WaitLog("halted", 180);
                Thread.Sleep(6000);
                var a0 = game.Authority(); var p0 = game.Position(); int admitted = host.Logged("admitted").Length;
                game.Send("select --squad");
                if (p0 is { } stale) game.Send($"order move {I(stale.X - offset.X)} {I(stale.Z - offset.Z)}", 10);
                Thread.Sleep(11000);
                Screenshot(game, "client-recovery-refused");
                var a1 = game.Authority(); var p1 = game.Position();
                bool alive = game.Send("state", 5) is not null;
                var blocked = game.Log("order-blocked").LastOrDefault();
                check("GFX.16 a checkpoint that fails verification is never loaded; the client stops visibly", halted is { } h && h.GetProperty("reason").GetString()!.Contains("did not pass verification")
                    && game.Log("resync-load-requested").Length == 0 && game.Log("world").Length == 1 && Has(a0) && Has(a1) && L(a1!.Value, "frames") == L(a0!.Value, "frames") && L(a1.Value, "checkedTicks") > L(a0.Value, "checkedTicks")
                    && a1.Value.GetProperty("phase").GetString() == "Halted" && L(a1.Value, "violations") == 0 && p0 is { } s0 && p1 is { } s1 && Vector2.Distance(new(s0.X, s0.Z), new(s1.X, s1.Z)) <= 0.001f
                    && Has(blocked) && !blocked.GetProperty("live").GetBoolean() && host.Logged("admitted").Length == admitted && alive
                    && game.Log("notice").Any(n => n.GetProperty("text").GetString()!.Contains("no longer live")),
                    halted is { } hh && Has(a0) && Has(a1) ? $"halted: \"{hh.GetProperty("reason").GetString()}\"; no load was requested and the world instance is unchanged; afterwards the game kept running ({L(a1!.Value, "checkedTicks") - L(a0!.Value, "checkedTicks")} ticks) and applied {L(a1.Value, "frames") - L(a0.Value, "frames")} frames; "
                        + "nothing moved; a new order was refused locally and never reached the host; the notice stays on screen" : "the client did not halt, or logged no authority line");
                game.Quit();
            }
            // Control: the same client with the gate left off. The monitor must see the game's own simulation move characters.
            using (var game = new GameClient(paths, Path.Combine(outDir, "client-gate-off-control"), port, instance.Invite, forward: false, ("CROSSROADS_TEST_LOCAL_SIMULATION", "1")))
            {
                if (game.Boot() is null) { check("GFX.17 control", false, "the client did not reach the world screen"); return; }
                game.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
                Thread.Sleep(15000);
                var authority = game.Authority(); var gate = game.Log("gate").FirstOrDefault();
                check("GFX.17 control: without the gate the game's own simulation moves characters, and the monitor reports it", Has(gate) && !gate.GetProperty("installed").GetBoolean() && Has(authority) && L(authority!.Value, "violations") > 0,
                    Has(authority) ? $"gate off: {L(authority!.Value, "violations")} character-ticks away from the host-authorized position in {L(authority.Value, "checkedTicks")} ticks (largest drift {F(authority.Value, "maxDrift"):0.##} units); with the gate on the same count is 0" : "no authority line");
                if (Has(authority)) measures["control.gateOffViolations"] = L(authority!.Value, "violations");
                game.Quit();
            }
            File.WriteAllText(paths.StopFile(name), ""); host.WaitExit(30);
        }

        check("GFX.18 screenshots written", shots.All(f => File.Exists(f) && new FileInfo(f).Length > 100_000), string.Join(", ", shots.Select(Path.GetFileName)));
        string savesAfter = Directory.Exists(meitouSaves) ? Directory.GetLastWriteTimeUtc(meitouSaves).Ticks.ToString() : "absent";
        check("GFX.19 no Meitou save written by the replica", savesBefore == savesAfter, "%LOCALAPPDATA%\\Meitou\\save modified time unchanged");
    }
}

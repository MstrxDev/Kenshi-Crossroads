// Kenshi: Crossroads FG1 slice. GPL-3.0-or-later.
// Process-isolated harness: real host processes, real TCP, and independent reads of the container and witness files.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Simulation.Saving;

namespace Crossroads.Play.Tests;

sealed record SeatEntry(string Player, string Invite, ulong Person);
sealed record InstanceFile(int Version, Guid World, Guid Witness, string Invite, SeatEntry[]? Seats = null)
{
    public string InviteB => Seats![1].Invite;
}

/// <summary>Which person is which seat's, from the instance manifest. An FG1/FG2 world has one player character, seat A's.</summary>
static class Seating
{
    public static ulong NumberA, NumberB;
    public static void From(InstanceFile instance) { NumberA = instance.Seats?[0].Person ?? 0; NumberB = instance.Seats is { Length: 2 } s ? s[1].Person : 0; }
    static PersonState Of(WorldState state, ulong number) => state.People.Single(p => p.Person.EndsWith(":" + number, StringComparison.Ordinal));
    public static PersonState A(this WorldState state) => state.People.Length == 1 || NumberA == 0 ? state.People[0] : Of(state, NumberA);
    public static PersonState B(this WorldState state) => Of(state, NumberB);
    public static PersonState Of(this WorldState state, PlayerSession session) => state.People.Single(p => p.Person == session.Person);
}

sealed class Paths(string workspace)
{
    public string Workspace => workspace;
    public string Data => Path.Combine(workspace, "build", "play", "data");
    public string World(string name) => Path.Combine(Data, "worlds", name);
    public string Witness(string name) => Path.Combine(Data, "witnesses", name);
    public string Manifest(string name) => Path.Combine(Data, "instances", name + ".json");
    public string StopFile(string name) => Path.Combine(Data, "instances", name + ".stop");
    public string HostDll => Path.Combine(AppContext.BaseDirectory, "..", "..", "Crossroads.World", "release", "Crossroads.World.dll");
    public InstanceFile Instance(string name) => JsonSerializer.Deserialize<InstanceFile>(File.ReadAllBytes(Manifest(name)))!;

    public static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(dir.Replace(from, to));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(file, file.Replace(from, to), true);
    }

    /// <summary>A disposable copy of a stopped instance under a new name (same world and witness identity).</summary>
    public void Clone(string from, string to)
    {
        if (Directory.Exists(World(to)) || Directory.Exists(Witness(to)) || File.Exists(Manifest(to))) throw new IOException("Instance exists: " + to);
        CopyTree(World(from), World(to)); CopyTree(Witness(from), Witness(to)); File.Copy(Manifest(from), Manifest(to));
    }

    /// <summary>What is on disk, read independently of any host: committed revision and digest, witness head, pending entry.</summary>
    public (long Revision, string Digest, int Receipts, long Head, string HeadDigest, long? Pending) Evidence(string name)
    {
        var (container, witness) = Read(name);
        var head = witness.Committed[^1];
        return (container.Checkpoint.Revision, container.Digest, container.Checkpoint.Receipts.Length, head.Revision, head.Digest, witness.Pending?.Revision);
    }

    /// <summary>The decoded container and witness, read independently of any host.</summary>
    public (QualificationRecovered Container, QualificationWitness Witness) Read(string name)
    {
        var instance = Instance(name);
        return (QualificationContainer.Decode(File.ReadAllBytes(Path.Combine(World(name), "committed.q3")), instance.World),
            QualificationLineage.Decode(File.ReadAllBytes(Path.Combine(Witness(name), "witness.q4")), instance.World, instance.Witness));
    }

    /// <summary>FG3 view of the same files: container format, the receipts of the head revision in order, the pending candidate's receipts.</summary>
    public (int Format, QualificationReceipt[] All, QualificationReceipt[] HeadGroup, int PendingReceipts) Group(string name)
    {
        var (container, witness) = Read(name);
        var c = container.Checkpoint;
        int pending = witness.Pending is { } p ? QualificationContainer.Decode(p.Candidate, c.World).Checkpoint.Receipts.Length - c.Receipts.Length : 0;
        return (c.Version, c.Receipts, [.. c.Receipts.Where(r => r.AcceptedRevision == c.Revision)], pending);
    }
}

sealed class HostProcess : IDisposable
{
    readonly Process process;
    readonly ConcurrentQueue<JsonElement> lines = new();
    readonly List<JsonElement> all = [];
    readonly StreamWriter log;
    public string Errors = "";
    public int Port { get; }
    public string Name { get; }
    /// <summary>The host process's id (C11 A6 soak: its memory).</summary>
    public int ProcessId => process.Id;

    public HostProcess(Paths paths, string name, int port, string logFile, string? fault = null, string mode = "host", bool navmesh = true, string? stream = null, string[]? extra = null,
        IReadOnlyDictionary<string, string>? env = null)
    {
        Name = name; Port = port;
        var info = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { Path.GetFullPath(paths.HostDll), mode, "--name", name, "--navmesh", navmesh ? "true" : "false" }) info.ArgumentList.Add(a);
        if (mode == "host") { info.ArgumentList.Add("--port"); info.ArgumentList.Add(port.ToString()); }
        foreach (var a in extra ?? []) info.ArgumentList.Add(a);
        info.Environment.Remove("CROSSROADS_PLAY_FAULT"); info.Environment.Remove("CROSSROADS_PLAY_STREAM"); info.Environment.Remove("CROSSROADS_TEST_COVERAGE");
        foreach (var (key, value) in env ?? new Dictionary<string, string>()) info.Environment[key] = value;
        info.Environment["CROSSROADS_PLAY_TRACE"] = "1";
        if (stream is not null) info.Environment["CROSSROADS_PLAY_STREAM"] = stream;
        if (fault is not null) info.Environment["CROSSROADS_PLAY_FAULT"] = fault;
        log = new StreamWriter(logFile, append: true) { AutoFlush = true };
        log.WriteLine($"--- {DateTime.UtcNow:O} {mode} {name} fault={fault}");
        process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (log) log.WriteLine(e.Data);
            if (!e.Data.StartsWith('{')) return;
            try { var json = JsonDocument.Parse(e.Data).RootElement.Clone(); lines.Enqueue(json); lock (all) all.Add(json); } catch (JsonException) { }
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is null) return; lock (log) log.WriteLine("ERR " + e.Data); Errors += e.Data + "\n"; };
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
    }

    public bool Exited => process.HasExited;
    public int ExitCode => process.ExitCode;

    public JsonElement? Wait(string kind, double seconds, Func<JsonElement, bool>? where = null)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds)
        {
            while (lines.TryDequeue(out var line))
                if (line.TryGetProperty("kind", out var k) && k.GetString() == kind && (where is null || where(line))) return line;
            if (process.HasExited && lines.IsEmpty) { Thread.Sleep(200); if (lines.IsEmpty) return null; }
            Thread.Sleep(20);
        }
        return null;
    }

    public JsonElement[] Logged(string kind) { lock (all) return [.. all.Where(l => l.TryGetProperty("kind", out var k) && k.GetString() == kind)]; }
    public bool WaitExit(double seconds) => process.WaitForExit(TimeSpan.FromSeconds(seconds));
    public void Kill() { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } process.WaitForExit(5000); }
    public void Dispose() { Kill(); process.Dispose(); lock (log) log.Dispose(); }
}

sealed class Control : IDisposable
{
    readonly TcpClient socket;
    readonly BlockingCollection<Response> incoming = [];
    readonly List<Response> backlog = [];   // answers to other requests, kept for the call that waits for them
    public List<(string Kind, string Status, DateTime At)> Trace { get; } = [];
    public PlayerSession? Session { get; private set; }

    // C11 A4: a joined session pings the host as a client does (PlayWire.PingKind), so the host's heartbeat never takes a test's seat away. Pinging stops
    // when Silence() is called: the host must then free the seat after its heartbeat silence, as for a client whose network went away.
    readonly Timer pinger;
    volatile bool silent;
    public int Pongs;

    public Control(int port, string host = "127.0.0.1")
    {
        socket = new TcpClient(); socket.Connect(host, port); socket.NoDelay = true;
        _ = Task.Run(async () =>
        {
            try
            {
                while (await Wire.ReadLine(socket.GetStream()) is { } line)
                {
                    var response = Wire.Decode<Response>(line);
                    if (response.Kind == PlayWire.PongKind) { Interlocked.Increment(ref Pongs); continue; }
                    incoming.Add(response);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
            incoming.CompleteAdding();
        });
        pinger = new Timer(_ =>
        {
            if (silent || Session is not { } session) return;
            try { Send(new Request(Wire.Version, PlayWire.PingKind, Guid.NewGuid(), Session: session.Id)); }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        }, null, TimeSpan.FromSeconds(PlayWire.PingSeconds), TimeSpan.FromSeconds(PlayWire.PingSeconds));
    }

    /// <summary>Stops the heartbeat; the connection stays open and says nothing more.</summary>
    public void Silence() => silent = true;
    public bool Closed => incoming.IsAddingCompleted;

    public void Send(Request request) { lock (socket) { Wire.WriteLine(socket.GetStream(), Wire.Encode(request)).GetAwaiter().GetResult(); Volatile.Write(ref lastSent, Stopwatch.GetTimestamp()); } }
    long lastSent = Stopwatch.GetTimestamp();
    /// <summary>Seconds since this connection last sent the host anything (a ping included): where the host's heartbeat silence starts.</summary>
    public double SinceLastSent => Stopwatch.GetElapsedTime(Volatile.Read(ref lastSent)).TotalSeconds;

    /// <summary>The next message answering <paramref name="requestId"/>; other messages (broadcasts) are recorded in the trace and skipped.</summary>
    public Response? Next(Guid requestId, double seconds)
    {
        var until = Stopwatch.StartNew();
        int kept = backlog.FindIndex(r => r.RequestId == requestId);
        if (kept >= 0) { var found = backlog[kept]; backlog.RemoveAt(kept); return found; }
        while (until.Elapsed.TotalSeconds < seconds)
        {
            if (!incoming.TryTake(out var response, 50)) { if (incoming.IsCompleted) return null; continue; }
            lock (Trace) Trace.Add((response.Kind, response.Status, DateTime.UtcNow));
            if (response.RequestId == requestId) return response;
            if (response.RequestId != Guid.Empty) backlog.Add(response);
        }
        return null;
    }

    public Response Ask(Request request, double seconds = 20)
    {
        Send(request);
        return Next(request.RequestId, seconds) ?? throw new TimeoutException("No answer to " + request.Kind);
    }

    /// <summary>The final answer to a request: provisional messages (admitted, arrived) for it are recorded and skipped.</summary>
    public Response? Final(Guid requestId, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds)
            if (Next(requestId, Math.Max(0.1, seconds - until.Elapsed.TotalSeconds)) is not { } response) return null;
            else if (!PlayWire.Provisional(response.Kind)) return response;
        return null;
    }

    /// <summary>Everything received so far, by kind (the trace holds what Next has taken; this drains the rest first).</summary>
    public (string Kind, string Status, DateTime At)[] Seen(double drainSeconds = 0.3)
    {
        Next(Guid.NewGuid(), drainSeconds);
        lock (Trace) return [.. Trace];
    }

    public Response Hello(string code, string player = "A")
    {
        var response = Ask(HelloRequest(code, player));
        Session = response.Session;
        return response;
    }

    /// <summary>
    /// A hello as a Crossroads game of this build sends it (C11 A6): its build and the test's Kenshi base game data (every test host loads the base
    /// game only). <paramref name="build"/> and <paramref name="data"/> replace them for the refusal checks.
    /// </summary>
    public static Request HelloRequest(string code, string player, string? build = null, string? data = null) =>
        new(Wire.Version, "hello", Guid.NewGuid(), Player: player, JoinCode: code, Build: build ?? BuildIdentity.Current, Data: data ?? TestDataIdentity);

    /// <summary>The base game data of the Kenshi installation the tests read (KENSHI_PATH), as a test host loads it.</summary>
    public static string TestDataIdentity => GameDataIdentity.Of(Environment.GetEnvironmentVariable("KENSHI_PATH") ?? @"C:\GOG Games\Kenshi", GameDataIdentity.BaseFiles);

    public WorldState State() => Ask(new Request(Wire.Version, "state", Guid.NewGuid(), Session: Session!.Id)).State!;

    public Request Move(WorldState state, Guid operation, Position target, Binding? binding = null) =>
        new(Wire.Version, "move", Guid.NewGuid(), operation, binding ?? state.Of(Session!).Binding, target, Session: Session!.Id, Revision: state.Revision);

    public void Dispose() { pinger.Dispose(); socket.Dispose(); }
}

/// <summary>
/// C11 A4: a loopback relay in front of a host's two ports (control P, state P+1), listening on Q and Q+1. Black-holing a relayed connection stops
/// forwarding it in both directions while both sockets stay open: neither side is told anything, as when a network path silently goes away. New
/// connections keep being relayed (the network "comes back" for a reconnection).
/// </summary>
sealed class Relay : IDisposable
{
    readonly System.Net.Sockets.TcpListener control, state;
    readonly int target;
    readonly CancellationTokenSource stop = new();
    readonly List<Pair> pairs = [];
    public int Port { get; }

    sealed class Pair(TcpClient a, TcpClient b, string channel)
    {
        public readonly TcpClient A = a, B = b; public readonly string Channel = channel;
        public volatile bool Frozen; public long Bytes;
        public void Close() { try { A.Dispose(); } catch (Exception) { } try { B.Dispose(); } catch (Exception) { } }
    }

    public Relay(int listen, int targetPort)
    {
        Port = listen; target = targetPort;
        control = new(System.Net.IPAddress.Loopback, listen); state = new(System.Net.IPAddress.Loopback, listen + 1);
        control.Start(); state.Start();
        _ = Accept(control, target, "control"); _ = Accept(state, target + 1, "state");
    }

    async Task Accept(System.Net.Sockets.TcpListener listener, int to, string channel)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var a = await listener.AcceptTcpClientAsync(stop.Token);
                var b = new TcpClient();
                try { await b.ConnectAsync("127.0.0.1", to, stop.Token); } catch (Exception) { a.Dispose(); b.Dispose(); continue; }
                a.NoDelay = b.NoDelay = true;
                var pair = new Pair(a, b, channel);
                lock (pairs) pairs.Add(pair);
                _ = Pump(pair, a, b); _ = Pump(pair, b, a);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    async Task Pump(Pair pair, TcpClient from, TcpClient to)
    {
        var buffer = new byte[65536];
        try
        {
            while (true)
            {
                // A black-holed pair is no longer read: what the sender writes piles up unread, and nothing reaches the other side.
                while (pair.Frozen) await Task.Delay(50, stop.Token);
                int n = await from.GetStream().ReadAsync(buffer, stop.Token);
                if (n == 0) break;
                if (pair.Frozen) continue;   // read just before the freeze: dropped, as a lost packet would be
                await to.GetStream().WriteAsync(buffer.AsMemory(0, n), stop.Token);
                Interlocked.Add(ref pair.Bytes, n);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        if (!pair.Frozen) pair.Close();
    }

    /// <summary>Black-holes every connection relayed so far; returns how many.</summary>
    public int BlackHole() { lock (pairs) { foreach (var p in pairs) p.Frozen = true; return pairs.Count(p => p.Frozen); } }
    public int Open { get { lock (pairs) return pairs.Count(p => !p.Frozen && p.A.Connected); } }

    public void Dispose()
    {
        stop.Cancel(); control.Stop(); state.Stop();
        lock (pairs) foreach (var p in pairs) p.Close();
    }
}

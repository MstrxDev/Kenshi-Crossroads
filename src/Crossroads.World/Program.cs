// Kenshi: Crossroads FG1 slice. GPL-3.0-or-later.
// genesis: a stock default new game at The Hub becomes revision 0 of a new disposable world, under the existing genesis rules.
// host:    reconcile, load the committed checkpoint, tick it in real time, serve its seats.
// FG3: genesis makes two seats by default (two characters, two invitations, container format 2). `--seats 1 --format 1` makes an
// FG1/FG2-shaped instance (one seat, format 1, version 1 manifest), which the host still serves.
// C11: replica: a headless replica of a running host for the lifecycle checks (HeadlessReplica.cs), with a seat's session and execution.
// C11 assignment 2 (private LAN kit): `--listen <IPv4>` serves the seats on a private LAN address instead of loopback (never 0.0.0.0, never a
// public address), and `--data <folder>` keeps the worlds, witnesses and manifests in the kit's own folder instead of the workspace's build/play/data.
// C11 assignment 5 (hosting from the game): `--log <file>` writes the host's JSON lines to that file (errors beside it, .err) instead of the
// console, so the game can start the host as a process of its own that outlives the game; and a host holds its world's host lock
// (instances/<name>.host) for as long as it runs: a second host for the same world is refused.
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Crossroads.Play;
using Crossroads.Protocol;
using Meitou.Simulation.Saving;

try
{
    if (args.Length == 0) throw new ArgumentException("Use genesis or host, with --name NAME [--port 27861] [--navmesh true|false] [--threads 4]; genesis also [--seats 2] [--format 2]");
    string mode = args[0], name = "hub", seat = "A"; int port = 27861, threads = 4, seatCount = 2, format = QualificationContainer.CurrentFormat; bool navmesh = true;
    Guid session = Guid.Empty, execution = Guid.Empty;
    IPAddress listen = IPAddress.Loopback; string? dataOption = null, logOption = null;
    for (int i = 1; i < args.Length; i += 2)
    {
        if (i + 1 == args.Length) throw new ArgumentException("Missing option value");
        switch (args[i])
        {
            case "--name": name = args[i + 1]; break;
            case "--port": port = int.Parse(args[i + 1]); break;
            case "--threads": threads = int.Parse(args[i + 1]); break;
            case "--navmesh": navmesh = bool.Parse(args[i + 1]); break;
            case "--seats": seatCount = int.Parse(args[i + 1]); break;
            case "--format": format = int.Parse(args[i + 1]); break;
            case "--session": session = Guid.Parse(args[i + 1]); break;
            case "--execution": execution = Guid.Parse(args[i + 1]); break;
            case "--seat": seat = args[i + 1]; break;
            case "--listen": listen = ListenAddress(args[i + 1]); break;
            case "--data": dataOption = Path.GetFullPath(args[i + 1]); break;
            case "--log": logOption = Path.GetFullPath(args[i + 1]); break;
            default: throw new ArgumentException("Unknown option: " + args[i]);
        }
    }
    // C11 A5: the host's lines go to its own log file (the game reads it for the host's status); the window keeps a plain banner.
    if (logOption is not null) HostOutput.Redirect(logOption, mode, name, listen, port);
    if (name.Length is < 1 or > 48 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        throw new ArgumentException("World name must be 1-48 ASCII letters, digits, hyphens or underscores");
    string data;
    if (dataOption is not null) data = dataOption;
    else
    {
        var home = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(home.FullName, "tools", "play.ps1")))
            home = home.Parent ?? throw new IOException("Launch the build inside the Crossroads workspace, or name a data folder with --data");
        data = Path.Combine(home.FullName, "build", "play", "data");
    }
    string root = Path.Combine(data, "worlds", name), witness = Path.Combine(data, "witnesses", name);
    string manifest = Path.Combine(data, "instances", name + ".json"), modsCfg = Path.Combine(data, "mods.cfg");
    string kenshi = Environment.GetEnvironmentVariable("KENSHI_PATH") ?? throw new ArgumentException("Set KENSHI_PATH to the Kenshi installation (read-only)");
    kenshi = Path.GetFullPath(kenshi);
    if (Path.GetFullPath(data).StartsWith(kenshi, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Crossroads data must be outside the Kenshi installation");
    Directory.CreateDirectory(data);
    // C11 A5: one host per world. The lock is taken before anything of the world is read or written, and held until the process ends (a killed
    // host lets go of it too). A host that cannot take it refuses to start: another host is serving (or still closing) this world.
    using var hostLock = mode == "host" ? HostLock.Acquire(Path.Combine(data, "instances"), name, listen, port, logOption) : null;
    // A stop file left from before this host is cleared now, while the lock is held, not after the world has loaded: a stop asked for while this
    // host is still starting (the game's CANCEL HOSTING) is then honoured as soon as it can stop cleanly.
    string stopFile = Path.Combine(data, "instances", name + ".stop");
    if (mode == "host") File.Delete(stopFile);
    // A Crossroads-owned mods.cfg listing nothing: base game data only. The installation's own file is never consulted.
    if (!File.Exists(modsCfg)) File.WriteAllText(modsCfg, "");
    // Fault injection for the recovery tests: "kill:<point>" ends the process abruptly there; "throw:<point>" raises an I/O error once.
    string? faultSpec = Environment.GetEnvironmentVariable("CROSSROADS_PLAY_FAULT");
    bool thrown = false;
    void Fault(string point)
    {
        if (faultSpec == "kill:" + point)
        {
            Console.WriteLine(Wire.Encode(new { kind = "fault", point, action = "kill" })); Console.Out.Flush();
            Process.GetCurrentProcess().Kill(); Thread.Sleep(Timeout.Infinite);
        }
        if (faultSpec == "throw:" + point && !thrown)
        {
            thrown = true;
            Console.WriteLine(Wire.Encode(new { kind = "fault", point, action = "throw" }));
            throw new IOException("Injected fault at " + point);
        }
    }
    var content = WorldContent.Load(kenshi, modsCfg, navmesh);
    content.Fg4Coverage = Environment.GetEnvironmentVariable("CROSSROADS_TEST_COVERAGE") == "leader";
    Console.WriteLine(Wire.Encode(new { kind = "content-loaded", loadOrder = content.Db.Files, navmesh, ms = Math.Round(content.LoadMs) }));
    if (mode == "genesis")
    {
        if (File.Exists(manifest) || Directory.Exists(root) || Directory.Exists(witness))
            throw new IOException("Instance already exists or genesis was interrupted; choose a new disposable name");
        if (seatCount is not (1 or 2) || format is not (1 or 2)) throw new ArgumentException("--seats and --format take 1 or 2");
        static string NewInvite() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        var instance = new Instance(1, Guid.NewGuid(), Guid.NewGuid(), NewInvite());
        using (var first = LiveWorld.Genesis(content, instance.World, threads, seatCount))
        {
            for (int i = 0; i < 60; i++) first.Tick();   // residents finish spawning; Previous holds every position
            // One character per seat, in the start squad's own order: the leader is seat A's. The binding is written once, here.
            var squad = first.World.Squads.Find(first.World.Player.Squad) ?? throw new InvalidOperationException("Genesis: no player squad");
            ulong[] people = [.. squad.Members.Select(m => first.World.Characters.Cold(m.Slot)?.QualificationPerson?.Number ?? 0)];
            if (people.Length != seatCount || people.Contains(0UL) || people.Distinct().Count() != seatCount || squad.Leader != squad.Members[0])
                throw new InvalidOperationException($"Genesis: the start squad has {people.Length} identified member(s) for {seatCount} seat(s)");
            if (seatCount == 2 || format != 1)
                instance = instance with { Version = 2, Seats = [.. people.Select((p, i) => new SeatFile(i == 0 ? "A" : "B", i == 0 ? instance.Invite : NewInvite(), p))] };
            var save = first.Capture();
            int keyed = save.Characters.Count(c => Person(c) is not null), all = save.Characters.Count();
            if (keyed != all) throw new InvalidOperationException($"Genesis: {all - keyed} of {all} saved characters have no person key");
            Directory.CreateDirectory(Path.GetDirectoryName(root)!); Directory.CreateDirectory(Path.GetDirectoryName(witness)!);
            using var lineage = QualificationLineage.Create(root, witness, instance.Witness, first.World, save, format);
            var genesis = lineage.Check(lineage.Ticket);
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            using var file = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(JsonSerializer.SerializeToUtf8Bytes(instance)); file.Flush(true);
            Console.WriteLine(Wire.Encode(new { kind = "initialized", name, instance.World, root, witness, genesis.Digest, seats = seatCount, format = genesis.Checkpoint.Version, people,
                characters = all, platoons = save.Platoons.Count(), containerBytes = new FileInfo(Path.Combine(root, "committed.q3")).Length }));
        }
        return 0;
    }
    if (mode is not ("host" or "replica")) throw new ArgumentException("Unknown command: " + mode);
    var config = JsonSerializer.Deserialize<Instance>(File.ReadAllBytes(manifest)) ?? throw new IOException("Missing explicit instance configuration");
    if (mode == "replica")
    {
        if (session == Guid.Empty || execution == Guid.Empty) throw new ArgumentException("replica needs --session and --execution of a joined seat");
        using var stopReplica = new CancellationTokenSource();
        string replicaStop = Path.Combine(data, "instances", name + "-replica-" + seat + ".stop");
        File.Delete(replicaStop);
        _ = Task.Run(async () => { while (!File.Exists(replicaStop)) await Task.Delay(100); stopReplica.Cancel(); });
        using var replica = new HeadlessReplica(content, config.World, execution, session, seat);
        replica.Run(port, stopReplica.Token);
        return 0;
    }
    // Version 1 (FG1/FG2): one seat, A, bound to the squad leader. Version 2: the seats and their persons as genesis recorded them.
    PlayHost.SeatConfig[] seats = config switch
    {
        { Version: 1, Seats: null } => [new("A", config.Invite, null)],
        { Version: 2, Seats: { Length: 1 or 2 } listed } when listed[0].Invite == config.Invite => [.. listed.Select(s => new PlayHost.SeatConfig(s.Player, s.Invite, s.Person))],
        _ => throw new IOException("Unsupported instance version or seat list"),
    };
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    // A clean stop request for tests, scripts and the game: a file named "<name>.stop" beside the instance manifest (cleared above, at the start).
    _ = Task.Run(async () => { while (!File.Exists(stopFile)) await Task.Delay(100); cancellation.Cancel(); });
    var durable = new DurableWorld(root, witness, config.World, config.Witness, Fault);
    // C11 test control only: a folder of lifecycle commands beside the manifest, read only when the tests set CROSSROADS_TEST_LIFECYCLE=1.
    string? testControl = Environment.GetEnvironmentVariable("CROSSROADS_TEST_LIFECYCLE") == "1" ? Path.Combine(data, "instances", name + ".lifecycle") : null;
    if (testControl is not null) Directory.CreateDirectory(testControl);
    using var host = new PlayHost(content, durable, config.World, seats, threads, Fault,
        Environment.GetEnvironmentVariable("CROSSROADS_PLAY_STREAM"), Environment.GetEnvironmentVariable("CROSSROADS_PLAY_TRACE") == "1", testControl);
    await host.Run(listen, port, cancellation.Token);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.ToString()); return 1;
}

static Meitou.Simulation.QualificationPerson? Person(Meitou.Data.Save.SaveCharacter c) => Meitou.Simulation.QualificationPerson.Parse(
    c.GameState?.Strings.GetValueOrDefault(Meitou.Simulation.QualificationIdentityFields.Person));

// C11 assignment 2: the seats are served on loopback, or on one private-network IPv4 address of this PC (RFC 1918: 10/8, 172.16/12, 192.168/16).
// Never every interface (0.0.0.0) and never a public address: the invitation-bound seats are a private-LAN trust model, not an internet one.
static IPAddress ListenAddress(string text)
{
    if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        throw new ArgumentException("--listen takes one IPv4 address of this PC");
    byte[] b = address.GetAddressBytes();
    bool privateLan = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    if (!IPAddress.IsLoopback(address) && !privateLan)
        throw new ArgumentException($"--listen {address}: only loopback or a private-network address (10.x, 172.16-31.x, 192.168.x) is allowed; never 0.0.0.0 or a public address");
    return address;
}

sealed record SeatFile(string Player, string Invite, ulong Person);
sealed record Instance(int Version, Guid World, Guid Witness, string Invite,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SeatFile[]? Seats = null);

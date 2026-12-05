// Kenshi: Crossroads FG1/FG2 slice. GPL-3.0-or-later. Compiled into the unmodified MeitouClient v0.17.2 game project at build time.
// The game runs its own GameHost.Run(), loop, renderer, camera and HUD. This module makes it a replica of the Crossroads host:
//   - join: the host's committed checkpoint is verified (digest, revision, receipt chain) and written as a save folder the game loads itself;
//   - local orders are forwarded to the host and never executed locally (Harmony prefix on CommandQueue.Enqueue);
//   - FG2: the replica world runs no simulation of its own. Every tick system's phases are gated (ReplicaGate.cs); only presentation runs;
//   - FG2: each tick the next host frame is written into the tick's working state between Schedule and Act, so the game's own animation
//     system sees the host's movement (position, facing, velocity, task) and renders it;
//   - FG2: a host rollback is followed by a verified reload through the game's own load path (ReplicaResync.cs).
//   - C11: NPCs the host creates, kills and removes are shown as it happens, under the host's person numbers (ReplicaLifecycle.cs).
// The client never establishes a gameplay outcome. Inactive unless CROSSROADS_HOST is set.
#pragma warning disable CA2255 // module initializer in an application assembly: the patches must be in place before any game code runs
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Crossroads.Protocol;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Saving;
using Meitou.Simulation.Session;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    /// <summary>Frames kept for playout. Beyond this the oldest are dropped (the newest state wins).</summary>
    const int MaxBuffered = 12;
    /// <summary>A step longer than this in one tick is shown as a placement, not as movement (both tick buffers are written).</summary>
    const float SnapDistance = 60;

    static readonly object Gate = new();
    static readonly Queue<string> Notices = new();
    static readonly ConcurrentQueue<PlayFrame> Frames = new();
    static readonly Dictionary<Guid, Guid> PendingOperations = [];   // request -> operation, forwarded and not yet answered
    static StreamWriter? log;
    static PlayerSession? session;
    static WorldState? state;
    // C11 A4: no world until the first join (a client can start on the main menu); joinedOnce says when this is a real lineage.
    static ReplicaLineage lineage = new(Guid.Empty, Guid.Empty, 0, []);
    static Guid worldId;
    static ulong ownNumber;
    static string seatName = "A";
    // FG3: the seat's own body in the replica world (slot and generation), for the order filter. -1 until the first host frame names it.
    static int ownSlot = -1, ownGeneration = -1;
    static long foreignOrders;
    // C11 A3 (persistent player seats): this seat's character as the host states it (SeatState.Character: Live, Dead, Deceased, Missing). A seat
    // without a living character watches: nothing is forwarded, and a plain notice says why for as long as that lasts.
    static volatile string ownCharacter = "Live";
    static string? ownCharacterDetail;
    static long characterlessOrders, characterNoticeAt;
    static bool Characterless => ownCharacter != "Live";
    // The other seats' living characters (person numbers), for a characterless seat's one camera placement; the world epoch it was made in.
    static volatile ulong[] OtherSeatNumbers = [];
    static int spectatorEpoch;
    static string clientDir = "";
    /// <summary>The module is in charge of the replica world: its simulation stays gated even when the view is no longer live.</summary>
    static volatile bool engaged;
    static bool forward = true, selfCheck, trace, localSimulation;
    static CommandQueue? replicaQueue;
    static World? replicaWorld;
    static int worldEpoch, ownEpoch, cameraEpoch;
    static float ownX, ownZ;

    // Tick-thread state.
    static readonly Dictionary<ulong, int> Slots = [];
    static long slotsAtSpawns = -1;
    static Vector3[] authorized = [];
    static int[] authorizedGeneration = [], appliedGeneration = [];
    static FramePerson[] lastMissing = [];
    static bool buffering = true, firstFrame = true, lastFresh;
    static long appliedHostTick = -1, appliedClientTick = -1, lastRevision;
    static double hostHours = double.NaN;
    static int lastMatched, lastUnmatched, lastDepth;
    static long frames, holds, skipped, dropped, snaps, unmatchedTotal, eventsSeen, blocked, forwarded, violations, checkedTicks, clockCorrections;
    /// <summary>C11 A6: the replica world's ragdolls (presenting only), and how far a whole-body ragdoll's root has lain from its body's position.</summary>
    static Meitou.Simulation.Ragdolls.RagdollSystem? replicaRagdolls;
    static long ragdollSamples, ragdollOffRows;
    static float ragdollOff;
    static float maxDrift, maxStep;
    // Which thread ran the replica's ticks: the game's tick-ahead thread ("Meitou.Tick", upstream's default "Always" since the v0.22.2 nightly) or
    // another (the game thread, when the game does not tick ahead). A replica tick that starts while another is still running is counted as an
    // overlap; the tick-thread state above assumes there are none. Evidence only: nothing here changes what a tick does.
    const string TickAheadThread = "Meitou.Tick";
    static long aheadTicks, otherTicks, tickOverlaps;
    static int ticksRunning;

    [ModuleInitializer]
    internal static void Start()
    {
        string? host = Environment.GetEnvironmentVariable("CROSSROADS_HOST");
        // C11 A4: a client started without an invitation to join at once opens on the main menu, where the player joins or rejoins a world.
        bool frontend = Environment.GetEnvironmentVariable("CROSSROADS_FRONTEND") == "1";
        if (string.IsNullOrEmpty(host) && !frontend) return;
        try
        {
            clientDir = Environment.GetEnvironmentVariable("CROSSROADS_CLIENT_DIR") ?? throw new InvalidOperationException("CROSSROADS_CLIENT_DIR is required");
            Directory.CreateDirectory(clientDir);
            log = new StreamWriter(Path.Combine(clientDir, "client.jsonl"), append: false) { AutoFlush = true };
            profileDir = Environment.GetEnvironmentVariable("CROSSROADS_PROFILE") is { Length: > 0 } profile ? profile : clientDir;
            forward = Environment.GetEnvironmentVariable("CROSSROADS_FORWARD") != "0";
            trace = Environment.GetEnvironmentVariable("CROSSROADS_TRACE") == "1";
            // Test control only: leaves the game's own simulation running, to show that the authority monitor sees what the gate prevents.
            localSimulation = Environment.GetEnvironmentVariable("CROSSROADS_TEST_LOCAL_SIMULATION") == "1";
            active = true;
            Patch();
            // FG3: which seat this client asks for. The host gives it only with that seat's own invitation.
            seatName = Environment.GetEnvironmentVariable("CROSSROADS_SEAT") is { Length: > 0 } named ? named : "A";
            if (!string.IsNullOrEmpty(host))
            {
                Join(FromEnvironment(host), Path.Combine(clientDir, "save"));
                engaged = true;
            }
            else Log(new { k = "frontend", profile = profileDir, last = LastWorld()?.Label, build = BuildIdentity.Current });
            AppDomain.CurrentDomain.ProcessExit += (_, _) => LeaveOnExit();
        }
        catch (Exception e)
        {
            // If a self-check or the join fails, the client refuses to start as a replica. C11 assignment 2: with a reason the kit's launcher turns
            // into plain words (unreachable, invitation, seat-taken, version, checkpoint, other).
            string reason = e switch { JoinRefused r => r.Reason, SocketException => "unreachable", _ => "other" };
            Log(new { k = "refused", reason, message = e.Message, error = e.ToString() });
            Console.Error.WriteLine("crossroads refused to join (" + reason + "): " + e.Message);
            Environment.Exit(70);
        }
    }

    /// <summary>A join the host or this client refused, with the reason the launcher shows the player.</summary>
    sealed class JoinRefused(string reason, string message) : IOException(message)
    {
        public string Reason { get; } = reason;
    }

    static void Log(object line)
    {
        lock (Gate) log?.WriteLine(JsonSerializer.Serialize(line));
    }

    static void Notice(string text)
    {
        lock (Notices) Notices.Enqueue(text);
        Log(new { k = "notice", text });
    }

    /// <summary>C11 A4: a notice about the session's state (connected, lost, reconnecting, loading): only the latest one waiting is shown.</summary>
    static void SessionNotice(string text)
    {
        Volatile.Write(ref sessionNotice, text);
        Log(new { k = "notice", text, session = true });
    }
    static string? sessionNotice;
    static readonly HashSet<string> SessionNotices = new(StringComparer.Ordinal);   // game thread

    static bool Live { get { lock (Gate) return lineage.Phase == ReplicaPhase.Live; } }

    /// <summary>Stops observation for good. The replica world stays gated and frozen; the reason stays on screen.</summary>
    static void Halt(string reason)
    {
        lock (Gate)
        {
            if (lineage.Phase == ReplicaPhase.Halted && haltShown) return;
            lineage.Halt(reason); haltShown = true;
            InvalidateCommands("halted");
        }
        while (Frames.TryDequeue(out _)) { }
        Log(new { k = "halted", reason = lineage.HaltReason });
        Notice("Crossroads: this view is no longer live. " + lineage.HaltReason);
        // C11 A4: a join made from the main menu that fails before its world is on screen goes back to the main menu and says why.
        UiActions.Enqueue(p => { if (engaged && !InSharedWorld(p) && p.TitleOpen) AbandonJoin(p, lineage.HaltReason ?? reason); });
    }
    static bool haltShown;
    static long haltNoticeAt;

    #region Patches

    /// <summary>
    /// C11 A7: a public engine method to patch, by its whole signature. Meitou keeps an old public signature as a forwarding overload when it changes
    /// one (f6f5fd7, from v0.24.0), so a lookup by name alone turns ambiguous at a new pin (World.RunTick(bool) beside RunTick(bool, bool) made every
    /// v0.24.0 client refuse to join); patched by signature, the implementation the overloads forward to is the one patched, and a signature that
    /// changes fails closed at start-up, as every other patch target does.
    /// </summary>
    internal static System.Reflection.MethodInfo Target(Type type, string name, params Type[] parameters) =>
        AccessTools.Method(type, name, parameters) ?? throw new InvalidOperationException($"{type.Name}.{name}({string.Join(", ", parameters.Select(p => p.Name))}) not found at this pin");

    static void Patch()
    {
        var harmony = new Harmony("crossroads.replica");
        harmony.Patch(Target(typeof(CommandQueue), nameof(CommandQueue.Enqueue), typeof(SimCommand)), prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeEnqueue)));
        harmony.Patch(Target(typeof(World), nameof(World.RunTick), typeof(bool), typeof(bool)), prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeTick)),
            finalizer: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterTick)));
        harmony.Patch(Target(typeof(SimulationClock), nameof(SimulationClock.SetSpeed), typeof(double)), prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeSetSpeed)));
        harmony.Patch(Target(typeof(Meitou.Game.PlayerInterface), nameof(Meitou.Game.PlayerInterface.Draw), typeof(Meitou.Game.Rendering.Overlays.DebugOverlay), typeof(int), typeof(int),
            typeof(Meitou.Game.Rendering.Overlays.DebugOverlay.OverlayPass)), postfix: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterDraw)));
        // A replica never writes its own autosaves: the host's committed checkpoint is the only durable world.
        var saves = typeof(Meitou.Game.Host.GameSaves);
        var autosave = AccessTools.Method(saves, "Autosave") ?? throw new InvalidOperationException("Autosave hook not found at this pin");
        harmony.Patch(autosave, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeAutosave)));
        PatchGate(harmony);
        PatchResync(harmony);
        PatchLifecycle(harmony);
        PatchCoop(harmony);
        PatchMenus(harmony);   // C11 A4: multiplayer-safe menus, the main menu's joins, the status line (ReplicaMenus.cs)
        // Start-up self-check: an order queued through the stock queue must not reach it.
        var probe = new CommandQueue();
        selfCheck = true;
        try
        {
            probe.Enqueue(new MoveOrder([], new Vector3(1, 2, 3)) { Tick = 0 });
            probe.Enqueue(new StopCommand([]) { Tick = 0 });
            probe.Enqueue(new RunSpeedCommand([]) { Tick = 0 });
            probe.Enqueue(new FocusCommand(default) { Tick = 0 });
        }
        finally { selfCheck = false; }
        if (probe.Count != 1) throw new InvalidOperationException($"Order interception self-check failed: {probe.Count} command(s) reached the queue, expected only the camera focus");
        Log(new { k = "self-check", ok = true, forward, gate = !localSimulation });
    }

    /// <summary>What the player's own interface may put in the replica world's queue: looking, selecting and inspecting. Nothing that changes the world.</summary>
    static bool PresentationCommand(SimCommand command) => command is FocusCommand or SelectCommand or InspectCommand or ShowInventoryCommand
        or InspectBuildingCommand or SeenDiscoveriesCommand or Meitou.Simulation.Bodies.CameraViewCommand or Meitou.Simulation.Locks.GateRegionsCommand or RepathCommand;

    // Local orders are forwarded, never executed locally. Everything else that is not presentation is refused.
    static bool BeforeEnqueue(CommandQueue __instance, SimCommand command)
    {
        if (PresentationCommand(command)) return true;
        if (selfCheck) return false;
        // Only the replica world's own queue. The game's other worlds (the title scene) keep their stock behaviour.
        if (!engaged || !ReferenceEquals(__instance, replicaQueue)) return true;
        // C11 A3: a seat without a living character gives no orders: nothing is forwarded or executed, and the player is told why.
        if (Characterless)
        {
            Interlocked.Increment(ref characterlessOrders);
            Log(new { k = "order-characterless", type = command.GetType().Name, character = ownCharacter });
            Notice(CharacterlessText());
            return false;
        }
        // C11 A4: without a connection to the host there is nobody to give an order to: it is refused here, and the player is told why.
        if (!Connected)
        {
            Interlocked.Increment(ref blocked);
            Log(new { k = "order-offline", type = command.GetType().Name, link = link.ToString(), reason = linkReason });
            SessionNotice(LinkText());
            return false;
        }
        // C11 A3: attack, first aid, pick-up, loot, give and equip are forwarded for this seat's own character (ReplicaCoop.cs).
        if (forward && Live && ForwardCoop(command)) return false;
        if (command is MoveOrder move && forward && Live)
        {
            // FG3: a seat orders only its own character. The player squad holds both seats' characters; an order that does not include this
            // seat's body is dropped here (the host would refuse it as NotOwner), and one that does is forwarded for that body alone.
            int slot = Volatile.Read(ref ownSlot), generation = Volatile.Read(ref ownGeneration);
            // The game's own interface sends an empty list: "whoever is selected when the click happens".
            CharacterId[] who;
            try { who = move.Characters.Count > 0 ? [.. move.Characters] : [.. replicaWorld?.Player.Selection ?? []]; }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { who = []; }   // the selection changed under the read
            if (slot >= 0 && who.Any(c => c.Slot == slot && c.Generation == generation)) { Forward(move.Target); return false; }
            Interlocked.Increment(ref foreignOrders);
            Log(new { k = "order-not-own", characters = who.Select(c => new[] { c.Slot, c.Generation }), ownSlot = slot });
            Notice("Crossroads: that character belongs to the other player");
            return false;
        }
        Interlocked.Increment(ref blocked);
        Log(new { k = "order-blocked", type = command.GetType().Name, forward, live = Live });
        if (!Live) Notice("Crossroads: no orders while this view is not live");
        else if (command is not MoveOrder) Notice($"Crossroads: {command.GetType().Name} is not available in this slice");
        return false;
    }

    static bool BeforeAutosave() => !engaged;

    // Speed fixed at 1x. The host owns time.
    // C11 A5: this is the one boundary every local pause and speed change passes (the pause key, the speed keys, the HUD's speed buttons, build mode,
    // photo mode, the console, the agent channel, a load's "pause after loading"): in a shared world none of them takes effect, and the player is
    // told why. A singleplayer game (engaged false) keeps every speed and the pause.
    static void BeforeSetSpeed(ref double value)
    {
        if (!engaged) return;
        if (value != 1)
        {
            Interlocked.Increment(ref timeRefused);
            Log(new { k = "time-refused", asked = value, live = Live });
            if (Live && resync is null && Stopwatch.GetElapsedTime(timeNoticeAt).TotalSeconds > 4)
            {
                timeNoticeAt = Stopwatch.GetTimestamp();
                Notice("Crossroads: the host keeps this world's time. Pause and game speed are not available in a shared world; it goes on at normal speed.");
            }
        }
        value = 1;
    }
    static long timeRefused, timeNoticeAt;

    /// <summary>
    /// C11 A5: a shared world plays at the host's speed. A speed or pause left over from a singleplayer game in this process (the game's clock is one for
    /// every world it loads) is put back to normal when the shared world is engaged, and kept there.
    /// </summary>
    static void HoldSharedSpeed(Meitou.Game.GameHost host)
    {
        var clock = host.Session.Simulation;
        if (clock.Speed == 1) return;
        double was = clock.Speed;
        clock.SetSpeed(1);
        Log(new { k = "speed-reset", was, live = Live });
    }

    static void AfterDraw(Meitou.Game.PlayerInterface __instance)
    {
        // C11 A4: the latest notice about the session replaces older session notices that are still waiting (the message panel shows one notice at a
        // time for some seconds: "connection lost" must not come up after the game is live again).
        if (Interlocked.Exchange(ref sessionNotice, null) is { } latest)
        {
            var waiting = NoticeQueueOf(__instance.MessageRoller);
            if (waiting.Count > 0 && SessionNotices.Count > 0)
            {
                var keep = waiting.Where(n => !SessionNotices.Contains(n.Text)).ToArray();
                waiting.Clear();
                foreach (var n in keep) waiting.Enqueue(n);
            }
            SessionNotices.Clear(); SessionNotices.Add(latest);
            __instance.Notice(latest, link == LinkState.Lost);
        }
        string? text = null;
        lock (Notices) if (Notices.Count > 0) text = Notices.Dequeue();
        // A halted replica says so for as long as it is shown.
        if (text is null && haltShown && Stopwatch.GetElapsedTime(haltNoticeAt).TotalSeconds > 6)
        {
            haltNoticeAt = Stopwatch.GetTimestamp();
            text = "Crossroads: this view is no longer live. " + lineage.HaltReason;
        }
        // C11 A3: so does a seat without a living character (the view stays live: it watches the world).
        else if (text is null && Characterless && Stopwatch.GetElapsedTime(characterNoticeAt).TotalSeconds > 8)
        {
            characterNoticeAt = Stopwatch.GetTimestamp();
            text = CharacterlessText();
        }
        if (text is not null) __instance.Notice(text, haltShown);
    }

    /// <summary>C11 A3: what a seat without a living character is told, in plain words.</summary>
    static string CharacterlessText() => ownCharacterDetail is { Length: > 0 } detail ? "Crossroads: " + detail
        : ownCharacter == "Missing" ? "Crossroads: your character is not in the world; orders are refused."
        : "Crossroads: your character is dead. This seat stays yours without a living character: you are watching the world; orders are refused.";

    /// <summary>C11 A3: this seat's character as the host now states it (from the session at the join, a state's seat list, or a `seat` message).</summary>
    static void OwnCharacter(string? character, string? detail, string why)
    {
        character ??= "Live";
        if (character == ownCharacter && (detail is null || detail == ownCharacterDetail)) return;
        string was = ownCharacter;
        ownCharacter = character;
        if (detail is not null) ownCharacterDetail = detail;
        if (character == "Live") ownCharacterDetail = null;
        Log(new { k = "seat", seat = seatName, character, was, why, detail = ownCharacterDetail, ht = appliedHostTick });
        if (character != "Live")
        {
            lock (Gate) InvalidateCommands("characterless");
            characterNoticeAt = Stopwatch.GetTimestamp();
            Notice(CharacterlessText());
        }
    }

    #endregion

    #region Tick

    static readonly AccessTools.FieldRef<CharacterTable, CharacterHot[]> PreviousOf = AccessTools.FieldRefAccess<CharacterTable, CharacterHot[]>("_previous");

    static bool IsReplica(World world) => engaged && world.QualificationWorld == worldId;

    // Start of a replica tick: what the last tick left is compared with what the host authorized, then logged.
    static void BeforeTick(World __instance, out bool __state)
    {
        __state = false;
        if (!IsReplica(__instance)) return;
        __state = true;
        if (Interlocked.Increment(ref ticksRunning) > 1) Interlocked.Increment(ref tickOverlaps);
        if (Thread.CurrentThread.Name == TickAheadThread) aheadTicks++; else otherTicks++;
        if (!ReferenceEquals(replicaWorld, __instance))
        {
            // A new world instance: the game loaded a checkpoint (the first join, or a resync).
            replicaWorld = __instance; replicaQueue = __instance.Commands; worldEpoch++;
            Slots.Clear(); slotsAtSpawns = -1; authorized = []; authorizedGeneration = []; appliedGeneration = [];
            Volatile.Write(ref ownSlot, -1); Volatile.Write(ref ownGeneration, -1);
            firstFrame = true; buffering = true; appliedHostTick = -1; appliedClientTick = -1;
            // C11 A6: the game's ragdolls only present the bodies the host's frames place (engine diff replica-ragdoll: RagdollSystem.Presenting):
            // a body lies and gets up where the host has it, and no ragdoll moves a character here (GFX5 run 20261126-110030: six get-ups moved a
            // body to where this client's own ragdoll had come to rest, 0.8 to 41 units from the host's body).
            var ragdolls = __instance.SystemOf<Meitou.Simulation.Ragdolls.RagdollSystem>();
            // Test-only control arm (CROSSROADS_TEST_RAGDOLL_LOCAL=1, never set outside the tests): the ragdolls as before the correction, so GKO shows
            // what the monitor sees without it.
            if (ragdolls is not null) ragdolls.Presenting = Environment.GetEnvironmentVariable("CROSSROADS_TEST_RAGDOLL_LOCAL") != "1";
            replicaRagdolls = ragdolls;
            Log(new { k = "world", epoch = worldEpoch, tick = __instance.Tick, characters = __instance.Characters.Count, ragdollsPresenting = ragdolls?.Presenting });
            WorldArrived(__instance);
            LifecycleWorldArrived();
            CoopWorldArrived();
        }
        var table = __instance.Characters; var previous = table.Previous;
        // Authority monitor. With the gate in place nothing but an applied host frame moves a character, so every body must still be
        // where the host last put it (or where the checkpoint loaded it). C11 A6: bodies that are down are checked too (the ragdolls only present
        // them, RagdollSystem.Presenting; before, a downed body was the ragdoll's to move and was left out here).
        if (authorized.Length < table.HighWater)
        {
            int had = authorized.Length, want = table.HighWater + 64;
            Array.Resize(ref authorized, want); Array.Resize(ref authorizedGeneration, want); Array.Resize(ref appliedGeneration, want);
            Array.Fill(authorizedGeneration, -1, had, want - had); Array.Fill(appliedGeneration, -1, had, want - had);
        }
        int moved = 0;
        List<object>? who = null;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!previous[s].Alive) { authorizedGeneration[s] = -1; continue; }
            if (authorizedGeneration[s] != previous[s].Generation) { authorizedGeneration[s] = previous[s].Generation; authorized[s] = previous[s].Position; continue; }
            float drift = Vector3.Distance(previous[s].Position, authorized[s]);
            if (drift > 0.001f)
            {
                moved++; maxDrift = MathF.Max(maxDrift, drift);
                // C11 A6 diagnosis: which body moved without a host frame, from where to where, and what held it (GFX5 run 20261126-110030 had six).
                if (violations < 20 && table.Cold(s) is { } c && (who ??= []).Count < 4)
                    who.Add(new { person = c.QualificationPerson?.Number ?? 0, name = c.Name, player = c.IsPlayer, drift = MathF.Round(drift, 2),
                        from = new[] { authorized[s].X, authorized[s].Y, authorized[s].Z }, to = new[] { previous[s].Position.X, previous[s].Position.Y, previous[s].Position.Z },
                        held = c.InSomething.ToString(), carried = !c.CarriedBy.IsNone, leavingBed = c.LeavingBed });
                authorized[s] = previous[s].Position;
            }
            // C11 A6: a body lying in a whole-body ragdoll: the ragdoll lies where the body is (the host's place), on the ground plane.
            if (replicaRagdolls is { } rag && rag.TryWholeRoot(table.IdOf(s), out var root))
            {
                float off = Vector2.Distance(new(root.X, root.Z), new(previous[s].Position.X, previous[s].Position.Z));
                ragdollSamples++; ragdollOff = MathF.Max(ragdollOff, off);
                if (off > 0.01f && ragdollOffRows++ < 20)
                    Log(new { k = "ragdoll-off", ct = __instance.Tick, person = table.Cold(s)?.QualificationPerson?.Number ?? 0, off = MathF.Round(off, 3),
                        root = new[] { root.X, root.Y, root.Z }, at = new[] { previous[s].Position.X, previous[s].Position.Y, previous[s].Position.Z } });
            }
        }
        violations += moved; checkedTicks++;
        if (moved > 0 && violations - moved < 20) Log(new { k = "authority-violation", ct = __instance.Tick, characters = moved, maxDrift, who });
        if (appliedClientTick == __instance.Tick - 1 || trace) { LogOwn(__instance); LogPeers(__instance); }
        if (checkedTicks % 150 == 0)
            Log(new { k = "authority", ct = __instance.Tick, checkedTicks, violations, maxDrift, deniedCalls = DeniedCalls(), aheadTicks, otherTicks, tickOverlaps = Interlocked.Read(ref tickOverlaps),
                frames, holds, skipped, dropped, snaps, maxStep, ragdollSamples, ragdollOff, ragdollsPresenting = replicaRagdolls?.Presenting,
                eventsSeen, npcMade, npcKilled, npcRemoved, clockCorrections, squadsEmptied, membersRefused, keptRefused, savedRefused, characters = table.Count, matched = lastMatched, unmatched = lastUnmatched, phase = lineage.Phase.ToString(), refused = RefusedCounts(),
                character = ownCharacter, characterlessOrders = Interlocked.Read(ref characterlessOrders), forwarded = Interlocked.Read(ref forwarded),
                link = link.ToString(), connection = connection?.Number ?? 0, queued = Frames.Count, queueDropped = Interlocked.Read(ref queueDropped),
                paused = ui?.Session.Simulation.IsPaused });
    }

    // End of a replica tick, also when it threw (a Harmony finalizer returning void rethrows the original exception).
    static void AfterTick(bool __state)
    {
        if (__state) Interlocked.Decrement(ref ticksRunning);
    }

    static object RefusedCounts() => new
    {
        staleTick = lineage.Refused(FrameVerdict.StaleTick), pastExecution = lineage.Refused(FrameVerdict.PastExecution), unknownExecution = lineage.Refused(FrameVerdict.UnknownExecution),
        wrongWorld = lineage.Refused(FrameVerdict.WrongWorld), revisionRegressed = lineage.Refused(FrameVerdict.RevisionRegressed),
        resyncing = lineage.Refused(FrameVerdict.Resyncing), halted = lineage.Refused(FrameVerdict.Halted),
    };

    // The own character as the last tick left it: position, facing, the host's movement state, and what the game's animation system made of it.
    // FG3: the other seat's character as this client's world and animation system hold it, in the same form as the own character's rows.
    static void LogPeers(World world)
    {
        foreach (var (number, slot) in Slots)
        {
            if (number == ownNumber || slot >= world.Characters.HighWater || !world.Characters.Previous[slot].Alive || world.Characters.Cold(slot) is not { IsPlayer: true }) continue;
            LogBody(world, "peer", number, slot);
        }
    }

    static void LogOwn(World world)
    {
        if (!Slots.TryGetValue(ownNumber, out int slot) || slot >= world.Characters.HighWater) return;
        LogBody(world, "applied", ownNumber, slot);
        if (trace && lastFresh && appliedHostTick % 30 == 0)
        {
            var all = world.Characters;
            int keyed = 0, unkeyed = 0;
            for (int s = 0; s < all.HighWater; s++)
                if (all.Previous[s].Alive) { if (all.Cold(s)?.QualificationPerson is { } q && q.World == worldId) keyed++; else unkeyed++; }
            Log(new { k = "people", ht = appliedHostTick, keyed, unkeyed, missing = lastMissing.Select(m => new object[] { m.Number, m.Position.X, m.Position.Z }), people = Slots.Where(p => p.Value < world.Characters.HighWater && world.Characters.Previous[p.Value].Alive)
                .Select(p => new object[] { p.Key, world.Characters.Cold(p.Value)?.Name ?? "", world.Characters.Previous[p.Value].Position.X, world.Characters.Previous[p.Value].Position.Z }) });
        }
    }

    static void LogBody(World world, string kind, ulong number, int slot)
    {
        var at = world.Characters.Previous[slot];
        object? layers = null; float phase = 0, phaseRate = 0;
        if (world.Characters.Cold(slot)?.Animation is { } a && Animation(world) is { } system)
        {
            var defs = system.Library.Definitions;
            layers = Enumerable.Range(0, a.Count).Where(i => a.Layers[i].Weight >= 0.05f)
                .Select(i => new object[] { a.Layers[i].Definition >= 0 && a.Layers[i].Definition < defs.Count ? defs[a.Layers[i].Definition].Name : "?", MathF.Round(a.Layers[i].Weight, 2) }).ToArray();
            phase = a.Phase; phaseRate = a.PhaseRate;
        }
        Log(new { k = kind, n = number, epoch = worldEpoch, ct = world.Tick - 1, ht = appliedHostTick, fresh = lastFresh && appliedClientTick == world.Tick - 1, rev = lastRevision, x = at.Position.X, y = at.Position.Y, z = at.Position.Z,
            yaw = at.Yaw, speed = at.Velocity.Length(), task = at.Task, depth = lastDepth, matched = lastMatched, unmatched = lastUnmatched, phase, phaseRate, layers });
    }

    static AnimationSystem? animation; static World? animationOf;
    static AnimationSystem? Animation(World world)
    {
        if (!ReferenceEquals(animationOf, world)) { animationOf = world; animation = world.Systems.OfType<AnimationSystem>().FirstOrDefault(); }
        return animation;
    }

    // The replica step: after Schedule, before Act. The next host frame becomes this tick's movement result.
    static void BeforeThinkMoveAct(World __instance)
    {
        if (!IsReplica(__instance)) return;
        lastFresh = false;
        var frame = NextFrame();
        lastDepth = Frames.Count;
        if (frame is null) { holds++; return; }
        var table = __instance.Characters; var next = table.Next; var previous = PreviousOf(table);
        if (slotsAtSpawns != table.Spawns)
        {
            slotsAtSpawns = table.Spawns; Slots.Clear();
            for (int s = 0; s < table.HighWater; s++)
                if (next[s].Alive && table.Cold(s)?.QualificationPerson is { } person && person.World == worldId) Slots[person.Number] = s;
        }
        int matched = 0, unmatched = 0;
        List<FramePerson>? missing = trace && frame.Tick % 30 == 0 ? [] : null;
        foreach (var p in frame.People)
        {
            if (!Slots.TryGetValue(p.Number, out int slot) || slot >= table.HighWater || slot >= authorized.Length || !next[slot].Alive || table.Cold(slot)?.QualificationPerson?.Number != p.Number)
            { unmatched++; missing?.Add(p); continue; }
            ref var hot = ref next[slot];
            // C11 A6: a body that is down takes the host's state like any other (its ragdoll lies over it: RagdollSystem.Presenting). Before, a
            // corpse or a knocked-out body was left where this client's own ragdoll took it, and getting up stood it there (GFX5.1).
            float step = Vector3.Distance(hot.Position, p.Position);
            var shownBefore = hot.Position;
            hot.Position = p.Position; hot.Yaw = p.Yaw; hot.Velocity = p.Velocity; hot.Goal = p.Goal; hot.Task = p.Task; hot.Mode = p.Mode;
            bool placed = appliedGeneration[slot] != hot.Generation;   // this body has not been given host state before
            if (firstFrame || placed || step > SnapDistance)
            {
                // A placement (the first host state for a body after a load, or a gap too long to show as a walk): the last tick's state
                // is written too, so neither the animation nor the interpolated picture shows it as movement.
                previous[slot].Position = p.Position; previous[slot].Yaw = p.Yaw; previous[slot].Velocity = p.Velocity;
                // after: the host tick of the frame shown before this one (a jump the host made in any tick after it shows here).
                // C11 A6 closure: with the frame's execution (the host's world instance) and what this client showed before and shows now, so the
                // test can tie the placement to one authoritative step of that execution (GFX5.1).
                if (!firstFrame && !placed)
                {
                    snaps++;
                    if (snaps <= 20) Log(new { k = "snap", ht = frame.Tick, after = appliedHostTick, person = p.Number, step, exec = frame.Execution, epoch = worldEpoch,
                        from = new[] { shownBefore.X, shownBefore.Y, shownBefore.Z }, to = new[] { p.Position.X, p.Position.Y, p.Position.Z } });
                }
            }
            else if (step > maxStep) maxStep = step;
            authorized[slot] = p.Position; authorizedGeneration[slot] = hot.Generation; appliedGeneration[slot] = hot.Generation;
            if (p.Number == ownNumber)
            {
                ownX = p.Position.X; ownZ = p.Position.Z;
                if (ownSlot != slot || ownGeneration != hot.Generation || ownEpoch != worldEpoch)
                {
                    Volatile.Write(ref ownSlot, slot); Volatile.Write(ref ownGeneration, hot.Generation);
                    // The bodies of the player squad in this client's own world, by person number: the test harness selects by these ids.
                    var squad = new List<object[]>();
                    foreach (var (number, body) in Slots)
                        if (body < table.HighWater && next[body].Alive && table.Cold(body) is { IsPlayer: true }) squad.Add([number, body, next[body].Generation]);
                    Log(new { k = "own", epoch = worldEpoch, seat = seatName, n = ownNumber, slot, generation = hot.Generation, squad });
                }
                Volatile.Write(ref ownEpoch, worldEpoch);
            }
            // C11 A3: a seat without a living character has no body to put the camera on; once per world it is put on a living seat's character
            // (presentation only: nothing is sent to the host, and the camera makes no simulation focus).
            else if (Characterless && Volatile.Read(ref spectatorEpoch) != worldEpoch && Array.IndexOf(OtherSeatNumbers, p.Number) >= 0)
            {
                ownX = p.Position.X; ownZ = p.Position.Z;
                Volatile.Write(ref spectatorEpoch, worldEpoch); Volatile.Write(ref ownEpoch, worldEpoch);
                Log(new { k = "spectator-camera", epoch = worldEpoch, person = p.Number, x = p.Position.X, z = p.Position.Z });
            }
            matched++;
        }
        firstFrame = false; lastFresh = true;
        if (missing is not null) lastMissing = [.. missing];
        lastMatched = matched; lastUnmatched = unmatched; unmatchedTotal += unmatched; eventsSeen += frame.Events.Length; frames++;
        appliedHostTick = frame.Tick; appliedClientTick = __instance.Tick; lastRevision = frame.Revision; hostHours = frame.GameHours;
        CoopFrameApplied(__instance, frame);
        LifecycleFrameApplied(frame, __instance.Tick);
        if (frames % 150 == 1)
            Log(new { k = "replica", ct = __instance.Tick, ht = frame.Tick, rev = frame.Revision, matched, unmatched, hostPeople = frame.People.Length, events = frame.Events.Length, frames,
                clientCharacters = table.Count, depth = lastDepth });
    }

    /// <summary>
    /// The frame this tick applies, in host tick order. One per tick; two while more than three wait (catching up after a delay, without a jump);
    /// none while the buffer refills after running dry. Every frame passes the lineage check first.
    /// </summary>
    static PlayFrame? NextFrame()
    {
        while (Frames.Count > MaxBuffered && Frames.TryDequeue(out var old)) { dropped++; Admit(old, apply: false); }
        if (buffering && Frames.Count < 2) return null;
        buffering = false;
        int take = Frames.Count > 3 ? 2 : 1;
        PlayFrame? chosen = null;
        while (take > 0 && Frames.TryDequeue(out var candidate))
        {
            if (!Admit(candidate, apply: true)) continue;   // a refused frame does not use up the tick
            if (chosen is not null) skipped++;
            chosen = candidate; take--;
        }
        if (chosen is null) buffering = true;
        return chosen;
    }

    static bool Admit(PlayFrame frame, bool apply)
    {
        FrameVerdict verdict; bool halted;
        lock (Gate)
        {
            verdict = lineage.Admit(frame.World, frame.Execution, frame.Revision, frame.Tick);
            halted = lineage.Phase == ReplicaPhase.Halted && !haltShown;
        }
        if (halted) Halt(lineage.HaltReason!);
        if (verdict != FrameVerdict.Apply && lineage.Refused(verdict) is 1 or 100)
            Log(new { k = "frame-refused", verdict = verdict.ToString(), ht = frame.Tick, rev = frame.Revision, execution = frame.Execution, count = lineage.Refused(verdict) });
        return verdict == FrameVerdict.Apply && apply;
    }

    #endregion

    #region Host

    static DurableFact[] Facts(IEnumerable<Receipt> receipts) => [.. receipts.Select(r => new DurableFact(r.Operation, r.Revision, r.PayloadHash))];
    static DurableFact[] Facts(IEnumerable<QualificationReceipt> receipts) => [.. receipts.Select(r => new DurableFact(r.Operation.Id, r.AcceptedRevision, r.PayloadHash))];

    static QualificationRecovered Decode(byte[] brotli) => Decode(brotli, worldId);

    static QualificationRecovered Decode(byte[] brotli, Guid world)
    {
        using var raw = new MemoryStream();
        using (var zip = new BrotliStream(new MemoryStream(brotli), CompressionMode.Decompress)) zip.CopyTo(raw);
        // Container checksum and invariants, and the world it belongs to.
        return QualificationContainer.Decode(raw.ToArray(), world);
    }

    // The join, the channels, the heartbeat, reconnection and leaving: ReplicaSession.cs (C11 A4).

    static string ReadLineNow(Stream source)
    {
        using var bytes = new MemoryStream();
        while (true)
        {
            int b = source.ReadByte();
            if (b < 0) throw new IOException("Host closed the connection");
            if (b == 10) return System.Text.Encoding.UTF8.GetString(bytes.ToArray());
            if (bytes.Length >= Wire.MaxLineBytes) throw new IOException("Message exceeds 64 KiB");
            bytes.WriteByte((byte)b);
        }
    }

    /// <summary>C11 A3: the other seats' characters as last stated; a change is shown (the other player's character died, or its death was committed).</summary>
    static readonly Dictionary<string, string> OtherSeats = new(StringComparer.Ordinal);
    static void Seats(SeatState[]? seats)
    {
        if (seats is null) return;
        OtherSeatNumbers = [.. seats.Where(s => s.Player != seatName && s.Character == "Live").Select(s => QualificationPerson.Parse(s.Person)?.Number ?? 0).Where(n => n > 0)];
        foreach (var s in seats)
        {
            if (s.Player == seatName) continue;
            string was;
            lock (OtherSeats) { was = OtherSeats.GetValueOrDefault(s.Player, "Live"); OtherSeats[s.Player] = s.Character; }
            if (was == s.Character) continue;
            Log(new { k = "seat-other", seat = s.Player, character = s.Character, was, name = s.Name, revision = s.Revision, ht = appliedHostTick });
            if (s.Character is "Dead" or "Deceased" && was == "Live") Notice($"Crossroads: the other player's character {s.Name} has died. Their seat stays; they can watch.");
        }
    }

    static void InvalidateCommands(string why)
    {
        // Under Gate. A forwarded order that has no final answer is void here: its result, if one comes, is only reported.
        if (PendingOperations.Count == 0) return;
        Log(new { k = "command-invalidated", why, operations = PendingOperations.Values.ToArray() });
        PendingOperations.Clear();
    }

    static void Forward(Vector3 target)
    {
        WorldState? now; lock (Gate) now = state;
        var me = now?.People.FirstOrDefault(p => p.Person == session!.Person);
        if (now is null || me is null) { Notice("Crossroads: no current binding for your character"); return; }
        var request = new Request(Wire.Version, "move", Guid.NewGuid(), Guid.NewGuid(), me.Binding, new(target.X, target.Y, target.Z),
            Session: session!.Id, Revision: now.Revision);
        Interlocked.Increment(ref forwarded);
        lock (Gate) PendingOperations[request.RequestId] = request.Operation;
        Log(new { k = "forwarded", operation = request.Operation, request = request.RequestId, x = target.X, y = target.Y, z = target.Z, revision = now.Revision });
        try { Send(request); }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { Notice("Crossroads: the order could not be sent"); }
    }

    #endregion
}

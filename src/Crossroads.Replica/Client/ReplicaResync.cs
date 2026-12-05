// Kenshi: Crossroads FG2 slice. GPL-3.0-or-later. Compiled into the unmodified MeitouClient v0.17.2 game project at build time.
// Recovery of a replica after the host replaced its live world (a rollback to the last committed revision).
//
//   stream thread   resync notice -> frames refused from here on, forwarded orders voided -> checkpoint decoded and checked
//                   (container checksum and invariants, world, revision, receipt chain against the receipts this replica holds)
//                   -> a fresh `state` is asked for on the control channel
//   game loop       GameSaves.HandleSaves (once per frame, between ticks, the point where the game takes its own load requests):
//                   the host's stated digest, revision, receipts and execution must equal the checkpoint's -> the checkpoint is written
//                   as a new save folder -> LoadRequestedFolder: the game's own loader reads it and swaps the world in at a tick boundary
//   tick thread     first tick of the new world: identity and the own character's position are checked -> frames of the new execution apply
//
// Any failure halts the replica: nothing further is applied, orders are refused, the gated world stands still, the reason stays on screen.
// The world is never loaded or touched from the stream thread or from the renderer.
using System.Diagnostics;
using System.Numerics;
using Crossroads.Protocol;
using HarmonyLib;
using Meitou.Game;
using Meitou.Game.Host;
using Meitou.Game.Ui;
using Meitou.Simulation;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    const double StateSeconds = 20, LoadSeconds = 180;

    sealed class Resync(ResyncNotice notice, int number)
    {
        public readonly ResyncNotice Notice = notice;
        public readonly int Number = number;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public QualificationRecovered? Recovered;      // decoded and lineage-checked
        public Guid StateRequest;
        public string? Folder;                         // set once the load was requested
        public long RequestedAt, StartedAt;
        public bool Started, Loaded;                   // the game began reading the folder; the game finished the load
        public Vector3? Expected;                      // the own character's position as the host states it for the new execution
        public bool Characterless;                     // C11 A3: the host states this seat's character dead in the recovered world
        public int WorldEpochAtRequest;
        public double DecodeMs, WriteMs, LoadMs;
        /// <summary>C11 A4: what brought the checkpoint: a rollback (the host's resync notice), a join from the main menu, or a reconnection.</summary>
        public string Kind = "rollback";
        /// <summary>C11 A4: a join's or reconnection's statement of the host's durable state (the hello's answer), against which its checkpoint was verified.</summary>
        public WorldState? Stated;
        /// <summary>C11 A4: the seat's character as the host's live world had it at the join (evidence only: it may have moved since the commit).</summary>
        public Vector3? Live;
        /// <summary>The evidence lines' prefix: resync-* for a rollback (as before), rejoin-* for a join or a reconnection.</summary>
        public string Lines => Kind == "rollback" ? "resync" : "rejoin";
    }

    static Resync? resync;
    static int resyncs;
    /// <summary>C11 A4: the game's queue of notices waiting for the message panel (private at this pin).</summary>
    static readonly AccessTools.FieldRef<MessageRoller, Queue<(string Text, bool Error)>> NoticeQueueOf =
        AccessTools.FieldRefAccess<MessageRoller, Queue<(string Text, bool Error)>>("_noticeQueue");
    static AccessTools.FieldRef<GameSaves, GameHost>? hostOf;

    static void PatchResync(Harmony harmony)
    {
        var handle = AccessTools.Method(typeof(GameSaves), "HandleSaves") ?? throw new InvalidOperationException("GameSaves.HandleSaves not found at this pin");
        harmony.Patch(handle, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeHandleSaves)), postfix: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterHandleSaves)));
        var field = AccessTools.GetDeclaredFields(typeof(GameSaves)).SingleOrDefault(f => f.FieldType == typeof(GameHost))
            ?? throw new InvalidOperationException("GameSaves has no single GameHost field at this pin");
        hostOf = AccessTools.FieldRefAccess<GameSaves, GameHost>(field);
    }

    // Stream thread. Order matters: observation stops before anything else is looked at.
    static void BeginResync(ResyncNotice notice)
    {
        Resync current;
        lock (Gate)
        {
            if (lineage.Phase == ReplicaPhase.Halted) return;
            lineage.BeginResync();
            InvalidateCommands("resync");
            resync = current = new Resync(notice, ++resyncs);
        }
        while (Frames.TryDequeue(out _)) { }
        Log(new { k = "resync-begin", n = current.Number, execution = notice.Execution, revision = notice.Revision, reason = notice.Reason, bytes = notice.Container.Length,
            leaving = lineage.Execution, ht = appliedHostTick });
        Notice("Crossroads: the host rolled back to its last committed revision. Reloading...");
        try
        {
            var watch = Stopwatch.StartNew();
            byte[] container = notice.Container;
            // Test control only: one damaged byte, to show that a checkpoint which fails verification is never loaded.
            if (Environment.GetEnvironmentVariable("CROSSROADS_TEST_CORRUPT_RESYNC") == "1") { container = [.. container]; container[container.Length / 2] ^= 0x5A; }
            var recovered = Decode(container);
            if (recovered.Checkpoint.Revision != notice.Revision) throw new IOException($"the checkpoint is at revision {recovered.Checkpoint.Revision}, the notice says {notice.Revision}");
            string? refusal;
            lock (Gate) refusal = lineage.AcceptCheckpoint(recovered.Checkpoint.World, notice.Execution, recovered.Checkpoint.Revision, Facts(recovered.Checkpoint.Receipts));
            if (refusal is not null) { Halt(refusal); return; }
            current.DecodeMs = watch.Elapsed.TotalMilliseconds;
            current.StateRequest = Guid.NewGuid();
            lock (Gate) current.Recovered = recovered;
            Log(new { k = "resync-checkpoint", n = current.Number, revision = recovered.Checkpoint.Revision, digest = recovered.Digest, receipts = recovered.Checkpoint.Receipts.Length,
                characters = recovered.Save.Characters.Count(), decodeMs = Math.Round(current.DecodeMs, 1) });
            Send(new Request(Wire.Version, "state", current.StateRequest, Session: session!.Id));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log(new { k = "recovery-error", at = "verify", error = e.Message });   // C11 A6: the technical text in the records, plain words on screen
            Halt("Recovery failed: the host's checkpoint did not pass verification (" + PlainError.Of(e) + ")");
        }
    }

    // Game loop, between ticks, before the game looks at its own save and load requests.
    static void BeforeHandleSaves(GameSaves __instance)
    {
        if (!active) return;
        var host = gameHost = hostOf!(__instance);
        if (!engaged) return;
        // C11 A4: after a disconnect the replica world stays gated until the game has replaced it with the main menu's world; then the module lets go.
        if (disengagePending && (replicaWorld is null || !ReferenceEquals(host.Session.World, replicaWorld)))
        {
            engaged = false; disengagePending = false; replicaWorld = null; replicaQueue = null;
            // The notices still waiting were about the world just left: they are not shown on the main menu.
            lock (Notices) Notices.Clear();
            Volatile.Write(ref sessionNotice, null);
            NoticeQueueOf(host.Player.MessageRoller).Clear();
            Log(new { k = "disengaged", utc = DateTime.UtcNow, screen = host.Player.TitleOpen ? "title" : "other" });
            return;
        }
        RefuseLocalSaves(__instance, host);
        HoldSharedSpeed(host);   // C11 A5
        SyncClock(host);
        PlaceCamera(host);
        Resync? current; WorldState? stated;
        lock (Gate) { current = resync; stated = current?.Stated ?? state; }
        if (current is null || lineage.Phase != ReplicaPhase.Resyncing) return;
        try
        {
            if (current.Folder is null)
            {
                if (current.Recovered is not { } recovered || stated is null || stated.Execution != current.Notice.Execution)
                {
                    if (current.Clock.Elapsed.TotalSeconds > StateSeconds) Halt("Recovery failed: the host did not confirm the checkpoint in time");
                    return;
                }
                // The host's own statement of its durable state, on the other channel, must describe exactly this checkpoint.
                if (stated.Digest != recovered.Digest || stated.Revision != recovered.Checkpoint.Revision || !Facts(stated.Receipts).SequenceEqual(Facts(recovered.Checkpoint.Receipts)))
                { Halt("Recovery failed: the checkpoint does not match the host's stated digest, revision or receipt chain"); return; }
                // C11 A3: a seat whose character is dead in the recovered world (the host's seat list says so) has no character to find: it watches.
                // Any other seat must have its one character where the host states it.
                current.Characterless = stated.Seats?.FirstOrDefault(x => x.Player == seatName) is { Character: not "Live" };
                if (!current.Characterless)
                {
                    if (stated.People.FirstOrDefault(p => p.Person == session!.Person) is not { } me) { Halt("Recovery failed: the recovered world has no character for this seat"); return; }
                    current.Expected = new(me.Position.X, me.Position.Y, me.Position.Z);
                    // C11 A4: a join or reconnection loads the committed checkpoint while the host's live world has gone on (the character may have moved
                    // since the last commit): the loaded character must be where the verified checkpoint saved it; the live place comes with the frames.
                    if (current.Kind != "rollback")
                    {
                        current.Live = current.Expected;
                        var saved = recovered.Save.Characters.FirstOrDefault(c => QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person))?.Number == ownNumber);
                        if (saved is null) { Halt("Recovery failed: the checkpoint has no character for this seat"); return; }
                        current.Expected = saved.Position;
                    }
                }
                if (__instance.Busy()) return;   // a load or save of the game's own is still on screen; next frame
                var watch = Stopwatch.StartNew();
                string folder = Path.Combine(clientDir, $"{current.Lines}-{current.Number}-r{recovered.Checkpoint.Revision}");
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                recovered.Save.Write(folder);
                current.WriteMs = watch.Elapsed.TotalMilliseconds;
                current.Folder = folder; current.RequestedAt = Stopwatch.GetTimestamp(); current.WorldEpochAtRequest = worldEpoch;
                // The game's own load request, taken by HandleSaves right after this prefix: read on a worker, swapped in at a tick boundary.
                __instance.LoadRequestedFolder = folder;
                Log(new { k = current.Lines + "-load-requested", n = current.Number, kind = current.Kind, folder, writeMs = Math.Round(current.WriteMs, 1), sinceNoticeMs = Math.Round(current.Clock.Elapsed.TotalMilliseconds) });
                return;
            }
            if (!current.Loaded)
            {
                if (__instance.SaveInUse == current.Folder && !host.Covered)
                {
                    current.Loaded = true; current.LoadMs = Stopwatch.GetElapsedTime(current.RequestedAt).TotalMilliseconds;
                    // The host owns time: a load that pauses (the game's "pause after loading") is resumed.
                    var clock = host.Session.Simulation;
                    if (clock.IsPaused) { clock.RequestedPause = false; clock.SetSpeed(1); }
                    Log(new { k = current.Lines + "-loaded", n = current.Number, kind = current.Kind, loadMs = Math.Round(current.LoadMs) });
                }
                else if (current.Started && !host.Covered && __instance.SaveInUse != current.Folder && Stopwatch.GetElapsedTime(current.StartedAt).TotalSeconds > 3)
                    Halt("Recovery failed: the game's loader refused the host's checkpoint");
                else if (Stopwatch.GetElapsedTime(current.RequestedAt).TotalSeconds > LoadSeconds)
                    Halt("Recovery failed: the reload did not complete");
            }
            else if (Stopwatch.GetElapsedTime(current.RequestedAt).TotalSeconds > LoadSeconds)
                Halt("Recovery failed: the reloaded world was never ticked");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log(new { k = "recovery-error", error = e.Message });
            Halt("Recovery failed: " + PlainError.Of(e));
        }
    }

    static void AfterHandleSaves(GameSaves __instance)
    {
        if (!engaged) return;
        Resync? current; lock (Gate) current = resync;
        if (current?.Folder is not { } folder || current.Started || current.Loaded) return;
        if (__instance.ReadingFolder == folder) { current.Started = true; current.StartedAt = Stopwatch.GetTimestamp(); }
        else if (__instance.LoadRequestedFolder is null)
        {
            // The game did not take the request this frame (it reported why on screen). Ask again; the overall time limit still applies.
            __instance.LoadRequestedFolder = folder;
        }
    }

    // Tick thread: the first tick of a new world instance (ReplicaClient.BeforeTick).
    static void WorldArrived(World world)
    {
        Resync? current; lock (Gate) current = resync;
        if (current is null || lineage.Phase != ReplicaPhase.Resyncing || current.Folder is null || worldEpoch == current.WorldEpochAtRequest) return;
        // The game ticks the new world once while it settles it, before the load is reported finished. Verification is of the world, so it can be done now.
        try
        {
            var table = world.Characters;
            var own = Enumerable.Range(0, table.HighWater).Where(s => table.Previous[s].Alive && table.Cold(s)?.QualificationPerson is { } p && p.World == worldId && p.Number == ownNumber).ToArray();
            if (world.QualificationWorld != worldId) throw new IOException("the reloaded world has another identity");
            Vector3 at = default; float off = float.NaN;
            if (current.Characterless)
            {
                // C11 A3: a characterless seat's person is no living body in the reloaded world (the engine's load makes no dead player character).
                if (own.Any(s => table.Cold(s) is { } c && !ReplicaBodies.IsDead(c))) throw new IOException("the seat's character is alive in the reloaded world, but the host states it dead");
            }
            else
            {
                if (own.Length != 1) throw new IOException($"the seat's character resolves to {own.Length} bodies in the reloaded world");
                at = table.Previous[own[0]].Position;
                off = current.Expected is { } expected ? current.Kind == "rollback" ? Vector3.Distance(at, expected) : Vector2.Distance(new(at.X, at.Z), new(expected.X, expected.Z)) : float.NaN;
                if (!(off <= 0.05f)) throw new IOException($"the seat's character is {off:0.###} units from where the host's committed world has it");
            }
            int keyed = Enumerable.Range(0, table.HighWater).Count(s => table.Previous[s].Alive && table.Cold(s)?.QualificationPerson is { } p && p.World == worldId);
            lock (Gate) { lineage.Resume(); resync = null; }
            if (lineage.Phase != ReplicaPhase.Live) throw new IOException(lineage.HaltReason ?? "the lineage did not resume");
            Log(new { k = current.Lines + "-complete", utc = DateTime.UtcNow, n = current.Number, kind = current.Kind, liveOff = current.Live is { } live && !current.Characterless ? Vector2.Distance(new(at.X, at.Z), new(live.X, live.Z)) : (float?)null, execution = lineage.Execution, revision = lineage.Revision,
                // A seat without a living character has no position to compare: null, never NaN (a NaN cannot be written as JSON).
                ownOff = float.IsNaN(off) ? (float?)null : off, characterless = current.Characterless, keyedCharacters = keyed,
                decodeMs = Math.Round(current.DecodeMs, 1), writeMs = Math.Round(current.WriteMs, 1), totalMs = Math.Round(current.Clock.Elapsed.TotalMilliseconds), x = at.X, y = at.Y, z = at.Z });
            SessionNotice(current.Kind switch { "title-join" or "title-rejoin" => $"Crossroads: joined the world at revision {lineage.Revision}. Live.", "reconnect" => $"Crossroads: reconnected at revision {lineage.Revision}. Live again.",
                _ => $"Crossroads: reloaded the host's committed revision {lineage.Revision}. Live again." });
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log(new { k = "recovery-error", error = e.Message });
            Halt("Recovery failed: " + PlainError.Of(e));
        }
    }

    // A checkpoint is committed by a host that has no camera, and the view it carries points at the world origin. Each time a checkpoint
    // world arrives (the join, a resync) the client's own camera is put on the seat's character, keeping its angle and zoom. The camera is
    // local presentation: it is never sent to the host and never part of a checkpoint.
    static void PlaceCamera(GameHost host)
    {
        int epoch = Volatile.Read(ref ownEpoch);
        if (epoch == 0 || cameraEpoch == epoch) return;
        cameraEpoch = epoch;
        var view = host.Session.Camera.Current;
        host.Session.Camera.Place(new Vector2(ownX, ownZ), view.Yaw, view.Pitch, view.Distance);
        Log(new { k = "camera", epoch, x = ownX, z = ownZ });
    }

    // The host's clock is the world's clock. The game's own clock runs between frames; it is set when it has drifted by half a game minute.
    static void SyncClock(GameHost host)
    {
        double hours = Volatile.Read(ref hostHours);
        if (double.IsNaN(hours) || !Live || host.Covered) return;
        var clock = host.Session.Clock;
        double was = clock.TotalHours;
        if (Math.Abs(hours - was) < 1.0 / 120) return;
        clock.SetTime((long)Math.Floor(hours / 24), hours - Math.Floor(hours / 24) * 24);
        if (clockCorrections++ < 5) Log(new { k = "clock", hostHours = hours, was });
    }
}

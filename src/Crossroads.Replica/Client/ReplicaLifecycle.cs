// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later. Compiled into the unmodified MeitouClient v0.17.2 game project at build time.
// Live NPC creation, death and removal on a running replica (docs/c11-npc-lifecycle.md).
//   - Within the host's interest, the host's frame decides who has a body here. Every NPC body is made from the host's description of that person,
//     through the game's own load path for a saved character (ReplicaBodies.Make), under the host's person number. The replica world's own
//     population still loads towns and buildings round the camera, but makes no people: the squads it would restore from its checkpoint (stored,
//     saved, kept wild) are not made (BeforeSpawnKept, BeforeSavedSpawn), as template squads already were not (ReplicaGate.BeforeSpawnSquad).
//     So no body here comes from a stale checkpoint record, and none can duplicate a body the host described.
//   - A death is shown on the existing body through the engine's own death function; the game's ragdoll presentation (already allowed on a
//     replica) puts it down. A removal (storage or a corpse removed) takes the body out. A person leaving the interest keeps its body, still.
//   - The work is done in the slow-world phase of a tick that applied a frame, where the engine itself adds and removes characters.
// Nothing here is sent to the host but read-only requests for descriptions; nothing here is durable.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    static readonly LifecycleReconciler reconciler = new();
    static readonly ReplicaBodies.Squads presentationSquads = new();
    static readonly ConcurrentQueue<PersonDescription> Descriptions = new();
    static readonly Dictionary<string, RaceData?> lifeRaces = new(StringComparer.Ordinal);
    static readonly Dictionary<string, BodyPartTemplate?> lifeParts = new(StringComparer.Ordinal);
    static readonly Stopwatch lifeClock = Stopwatch.StartNew();
    // The population's own character assembly (private at this pin), looked up when the module engages (PatchLifecycle), never at type load.
    static AccessTools.FieldRef<PopulationSystem, CharacterAssembly>? assemblyOf;
    static CharacterAssembly AssemblyOf(PopulationSystem population) => (assemblyOf ??= AccessTools.FieldRefAccess<PopulationSystem, CharacterAssembly>("_assembly"))(population);
    static PlayFrame? lifeFrame; static long lifeFrameClientTick = -1;
    static long npcMade, npcKilled, npcRemoved, npcRefused, npcConflicts, npcAsks, npcAsked, keptRefused, savedRefused, lifeSamples, lifeConverged;

    static void PatchLifecycle(Harmony harmony)
    {
        var slow = AccessTools.Method(typeof(World), "RunSlowWorld") ?? throw new InvalidOperationException("World.RunSlowWorld not found at this pin");
        harmony.Patch(slow, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeSlowWorld)));
        // The replica's own population makes no people (see the file header). Both are where the engine makes the squads a checkpoint holds.
        var kept = AccessTools.Method(typeof(PopulationSystem), "SpawnKept") ?? throw new InvalidOperationException("PopulationSystem.SpawnKept not found at this pin");
        if (kept.GetParameters().FirstOrDefault()?.ParameterType != typeof(World) || kept.ReturnType != typeof(Squad)) throw new InvalidOperationException("PopulationSystem.SpawnKept has another shape at this pin");
        var saved = AccessTools.Method(typeof(SavedCharacters), "Spawn") ?? throw new InvalidOperationException("SavedCharacters.Spawn not found at this pin");
        if (saved.GetParameters().FirstOrDefault()?.ParameterType != typeof(World) || saved.ReturnType != typeof(Squad)) throw new InvalidOperationException("SavedCharacters.Spawn has another shape at this pin");
        if (!localSimulation)
        {
            harmony.Patch(kept, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeSpawnKept)));
            harmony.Patch(saved, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeSavedSpawn)));
        }
        DeniedNames.Add("PopulationSystem.SpawnKept(people)"); DeniedNames.Add("SavedCharacters.Spawn(people)");
        assemblyOf = AccessTools.FieldRefAccess<PopulationSystem, CharacterAssembly>("_assembly");   // the field is where this code expects it
        ReplicaBodies.CheckReplica();
    }

    static bool BeforeSpawnKept(World __0, ref Squad? __result)
    {
        if (!engaged || __0.QualificationWorld != worldId) return true;
        Interlocked.Increment(ref keptRefused); __result = null;
        return false;
    }

    static bool BeforeSavedSpawn(World __0, ref Squad? __result)
    {
        if (!engaged || __0.QualificationWorld != worldId) return true;
        Interlocked.Increment(ref savedRefused); __result = null;
        return false;
    }

    /// <summary>A new replica world (the join, a resync): nothing described for the old one applies.</summary>
    static void LifecycleWorldArrived()
    {
        reconciler.Reset(lineage.Execution); presentationSquads.Clear();
        while (Descriptions.TryDequeue(out _)) { }
        lifeFrame = null; lifeFrameClientTick = -1;
    }

    /// <summary>The frame this tick applied, for the slow-world step of the same tick.</summary>
    static void LifecycleFrameApplied(PlayFrame frame, long clientTick) { lifeFrame = frame; lifeFrameClientTick = clientTick; }

    // Slow-world phase of a replica tick: the lifecycle step, then (C11 A3) the body states and loose items (ReplicaCoop.cs).
    static void BeforeSlowWorld(World __instance)
    {
        LifecycleSlowWorld(__instance);
        if (IsReplica(__instance)) CoopSlowWorld(__instance);
    }

    // Slow-world phase of a replica tick that applied a frame: the frame's persons against the bodies here.
    static void LifecycleSlowWorld(World __instance)
    {
        if (!IsReplica(__instance) || lifeFrame is not { } frame || lifeFrameClientTick != __instance.Tick || !Live) return;
        if (reconciler.Execution != frame.Execution) reconciler.Reset(frame.Execution);
        double now = lifeClock.Elapsed.TotalSeconds;
        while (Descriptions.TryDequeue(out var d)) reconciler.Offer(d, now);
        var table = __instance.Characters;
        var plan = reconciler.Decide(frame, ReplicaBodies.Bodies(__instance, worldId, next: true), now);
        if (plan.Empty) { SampleLifecycle(__instance, frame); return; }
        bool changed = false;
        foreach (var c in plan.Conflicts) { npcConflicts++; if (npcConflicts <= 50) Log(new { k = "npc-conflict", ht = frame.Tick, what = c }); }
        foreach (var (body, cause) in plan.Remove)
            if (ReplicaBodies.Remove(__instance, body)) { npcRemoved++; changed = true; Log(new { k = "npc-removed", ht = frame.Tick, ct = __instance.Tick, person = body.Number, cause, dead = body.Dead }); }
        foreach (var (body, _) in plan.Kill)
            if (ReplicaBodies.Kill(__instance, body.Slot))
            {
                npcKilled++;
                // Whether the engine's own rule now wants the body down as a ragdoll (the game's presentation of a corpse).
                Log(new { k = "npc-killed", ht = frame.Tick, ct = __instance.Tick, person = body.Number, cause = reconciler.CauseOf(body.Number),
                    ragdoll = table.Cold(body.Slot) is { } down && Meitou.Simulation.Ragdolls.RagdollSystem.IsRagdoll(down) });
            }
        if (plan.Make.Count > 0 && __instance.Systems.OfType<PopulationSystem>().FirstOrDefault() is { } population)
        {
            var notes = new List<string>();
            foreach (var (description, person, cause) in plan.Make)
            {
                reconciler.Used(description.Number);
                CharacterId? id; string? refusal;
                try { id = ReplicaBodies.Make(__instance, population.Data, AssemblyOf(population), worldId, description, person, presentationSquads, lifeRaces, lifeParts, notes, out refusal); }
                catch (Exception e) when (e is not OutOfMemoryException) { id = null; refusal = e.GetBaseException().Message; }
                if (id is not { } made) { npcRefused++; if (npcRefused <= 50) Log(new { k = "npc-make-refused", ht = frame.Tick, person = description.Number, refusal }); continue; }
                npcMade++; changed = true;
                bool dead = ReplicaBodies.IsDead(table.Cold(made.Slot)!);
                if (person.Life == Lifecycle.Dead && !dead) { ReplicaBodies.Kill(__instance, made.Slot); dead = true; }
                Log(new { k = "npc-made", ht = frame.Tick, ct = __instance.Tick, person = description.Number, cause, name = table.Cold(made.Slot)!.Name, dead, slot = made.Slot,
                    ragdoll = Meitou.Simulation.Ragdolls.RagdollSystem.IsRagdoll(table.Cold(made.Slot)!),
                    describedAt = description.Tick, x = person.Position.X, y = person.Position.Y, z = person.Position.Z, platoon = description.PlatoonName });
            }
        }
        foreach (var chunk in plan.Ask)
        {
            npcAsks++; npcAsked += chunk.Length;
            SendState(PlayWire.DescribeMessage, new DescribeRequest(chunk).Encode());
        }
        if (changed) slotsAtSpawns = -1;   // the person-to-slot map is read again at the next frame
        SampleLifecycle(__instance, frame);
    }

    // Every 150 applied frames: the roster as this replica holds it against the frame (same measures as the headless replica's replica-roster).
    static void SampleLifecycle(World world, PlayFrame frame)
    {
        if (frames % 150 != 2) return;
        var bodies = ReplicaBodies.Bodies(world, worldId, next: true);
        var listed = frame.People.ToDictionary(p => p.Number);
        var numbers = bodies.Select(b => b.Number).ToHashSet();
        int missing = frame.People.Count(p => !numbers.Contains(p.Number));
        int extra = bodies.Count(b => frame.Inside(b.At, LifecycleReconciler.Margin) && !listed.ContainsKey(b.Number));
        int lifeDiffers = bodies.Count(b => listed.TryGetValue(b.Number, out var p) && (p.Life == Lifecycle.Dead) != b.Dead);
        int duplicates = bodies.GroupBy(b => b.Number).Count(g => g.Count() > 1);
        bool equal = missing == 0 && extra == 0 && lifeDiffers == 0 && duplicates == 0;
        lifeSamples++; if (equal) lifeConverged++;
        Log(new { k = "lifecycle", ht = frame.Tick, ct = world.Tick, epoch = worldEpoch, listed = frame.People.Length, listedDead = frame.People.Count(p => p.Life == Lifecycle.Dead), bodies = bodies.Count,
            missing, extra, lifeDiffers, duplicates, equal, made = npcMade, killed = npcKilled, removed = npcRemoved, refused = npcRefused, conflicts = npcConflicts, asks = npcAsks, asked = npcAsked,
            descriptions = reconciler.DescriptionsOffered, descriptionsRefused = reconciler.DescriptionsRefused, events = reconciler.EventsSeen, keptRefused, savedRefused,
            samples = lifeSamples, converged = lifeConverged, watermark = world.QualificationNext });
    }
}

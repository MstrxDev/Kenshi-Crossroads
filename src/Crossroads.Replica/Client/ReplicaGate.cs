// Kenshi: Crossroads FG2 slice. GPL-3.0-or-later. Compiled into the unmodified MeitouClient v0.17.2 game project at build time.
// The simulation boundary of a replica. Meitou's world tick is a list of tick systems, each with up to eight phases
// (ITickSystem: Inputs, Schedule, Think, Move, BeforeAct, Act, Apply, SlowWorld), plus the decision pass and the task starts.
// On the replica world every one of those entry points is gated. What is not listed in Presentation below does not run:
// no AI, no path following, no combat, no bodies, no dialogue, no production, no spawning. The host's frames are the only source
// of movement (ReplicaClient.BeforeThinkMoveAct). Other worlds of the same process (the title scene) are untouched.
// The list is default-deny: a system this file does not know is gated.
using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    /// <summary>
    /// What still runs on the replica world, and why it is presentation and not simulation:
    /// AnimationSystem   derives clips and blends from the movement state the host sent; it decides nothing. Its root motion
    ///                   (Relocate, a clip that moves the body) is gated: bodies stand where the host's frames put them (C11 A3).
    /// RagdollSystem     draws bodies that are already down; nothing on a replica puts a body down. In its presenting mode (C11 A6,
    ///                   RagdollSystem.Presenting, set by ReplicaClient) it never moves a character: a body lies and gets up where the
    ///                   host's frames have it.
    /// WeatherSystem     the local sky. Not replicated in this slice; it has no effect here because bodies are gated.
    /// PopulationSystem  Inputs and SlowWorld only, for loading and unloading what the checkpoint holds round the camera
    ///                   (which saved characters are materialised). Its world-changing parts are gated by name below.
    /// PlayerSystem      Inputs only: selection and inspection. Orders never reach it (ReplicaClient.BeforeEnqueue).
    /// </summary>
    static readonly Dictionary<string, string[]?> Presentation = new()
    {
        ["AnimationSystem"] = null,
        ["RagdollSystem"] = null,
        ["WeatherSystem"] = null,
        ["PopulationSystem"] = ["Inputs", "SlowWorld"],
        ["PlayerSystem"] = ["Inputs"],
    };

    /// <summary>
    /// Population steps that create, move or remove world content on their own: off-screen travel, pool growth and filling, town wipes,
    /// campaigns, wars, off-screen fights. (EnsurePools stays: it only reads the checkpoint's own pool records, which loading a town needs.)
    /// Since the v0.22.2 nightly pin, SlowWorld also switches towns to their winning override off screen (StepOverrides) and gives separated
    /// squads' members back to their parent squad, removing a platoon left empty (RejoinSeparated): both change world content, so both are the
    /// host's alone.
    /// </summary>
    static readonly string[] PopulationEvolution =
        ["StepOffscreen", "GrowPools", "CheckTownWipes", "FillPools", "StepHomeless", "Fights", "TopUpNest", "StepCampaigns", "StepWarManager",
         "StepOverrides", "RejoinSeparated"];

    static readonly Dictionary<MethodBase, int> Denied = [];
    static long[] deniedCalls = [];
    static readonly List<string> DeniedNames = [], AllowedNames = [];

    static void PatchGate(Harmony harmony)
    {
        var gate = new HarmonyMethod(typeof(ReplicaClient), nameof(GatePhase));
        var phases = typeof(ITickSystem).GetMethods().Select(m => m.Name).ToHashSet();
        void Deny(MethodBase method, string name)
        {
            if (method.GetParameters().FirstOrDefault()?.ParameterType != typeof(World)) throw new InvalidOperationException($"Simulation gate: {name} does not take the world first at this pin");
            if (Denied.ContainsKey(method)) return;
            Denied[method] = DeniedNames.Count; DeniedNames.Add(name);
            if (!localSimulation) harmony.Patch(method, prefix: gate);
        }
        foreach (var assembly in new[] { typeof(World).Assembly, typeof(Meitou.Game.PlayerInterface).Assembly })
            foreach (var type in assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ITickSystem).IsAssignableFrom(t)).OrderBy(t => t.FullName, StringComparer.Ordinal))
            {
                if (type.ContainsGenericParameters) throw new InvalidOperationException($"Simulation gate: generic tick system {type.Name} cannot be gated");
                var map = type.GetInterfaceMap(typeof(ITickSystem));
                bool known = Presentation.TryGetValue(type.Name, out var kept);
                for (int i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    // A phase left at the interface's empty default does nothing and needs no gate.
                    if (map.TargetMethods[i] is not { } target || target.DeclaringType == typeof(ITickSystem)) continue;
                    string phase = map.InterfaceMethods[i].Name, name = type.Name + "." + phase;
                    if (!phases.Contains(phase)) continue;
                    if (known && (kept is null || kept.Contains(phase))) { AllowedNames.Add(name); continue; }
                    Deny(target, name);
                }
            }
        foreach (string step in PopulationEvolution)
            Deny(AccessTools.Method(typeof(PopulationSystem), step) ?? throw new InvalidOperationException($"Simulation gate: PopulationSystem.{step} not found at this pin"), "PopulationSystem." + step);
        // The decision pass and the task starts are the tick's own, outside any system.
        var decisions = AccessTools.Method(typeof(World), "RunDecisions") ?? throw new InvalidOperationException("Simulation gate: World.RunDecisions not found at this pin");
        Denied[decisions] = DeniedNames.Count; DeniedNames.Add("World.RunDecisions");
        var starts = AccessTools.Method(typeof(Meitou.Simulation.Ai.TaskStart), "CheckStarts") ?? throw new InvalidOperationException("Simulation gate: TaskStart.CheckStarts not found at this pin");
        Deny(starts, "TaskStart.CheckStarts");
        if (!localSimulation) harmony.Patch(decisions, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(GateOwn)));
        deniedCalls = new long[DeniedNames.Count];
        // New characters: PopulationSystem.SpawnSquad is the one place a squad is made from a template (town residents, wild squads, roamers,
        // regenerated squads); characters the checkpoint holds come back by another path and keep their identity. On the replica a squad made
        // from a template gets no members: the client never invents a person, and never allocates a person number the host might issue.
        var spawn = AccessTools.Method(typeof(PopulationSystem), "SpawnSquad") ?? throw new InvalidOperationException("Simulation gate: PopulationSystem.SpawnSquad not found at this pin");
        if (spawn.GetParameters() is not [{ } first, { } second, ..] || first.ParameterType != typeof(World) || second.ParameterType != typeof(PopulationSystem.BuiltSquad))
            throw new InvalidOperationException("Simulation gate: PopulationSystem.SpawnSquad has another shape at this pin");
        if (!localSimulation) harmony.Patch(spawn, prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeSpawnSquad)));
        DeniedNames.Add("PopulationSystem.SpawnSquad(members)");
        // The replica step itself: host state into the tick, after Schedule and before Act.
        harmony.Patch(AccessTools.Method(typeof(World), "RunThinkMoveAct") ?? throw new InvalidOperationException("World.RunThinkMoveAct not found at this pin"),
            prefix: new HarmonyMethod(typeof(ReplicaClient), nameof(BeforeThinkMoveAct)));
        // C11 A3: the animation system's root motion (AnimationSystem.Relocate: a clip that moves the body, such as an attack's lunge) is movement, not
        // presentation: on the replica a body stands where the host's frame put it, and the clip plays in place.
        var relocate = AccessTools.Method(typeof(Meitou.Simulation.Movement.AnimationSystem), "Relocate") ?? throw new InvalidOperationException("Simulation gate: AnimationSystem.Relocate not found at this pin");
        Deny(relocate, "AnimationSystem.Relocate");
        if (deniedCalls.Length < DeniedNames.Count) Array.Resize(ref deniedCalls, DeniedNames.Count);
        // Self-check: the systems that move, decide and injure must be among the gated ones.
        foreach (string must in new[] { "AiSystem.Think", "MovementSystem.Move", "MovementSystem.Think", "MovementSystem.Inputs", "CombatSystem.Move", "BodySystem.Act", "DialogueSystem.SlowWorld",
            "PopulationSystem.StepOffscreen", "World.RunDecisions", "TaskStart.CheckStarts", "AnimationSystem.Relocate" })
            if (!DeniedNames.Contains(must)) throw new InvalidOperationException($"Simulation gate self-check failed: {must} is not gated");
        if (AllowedNames.Any(n => !Presentation.ContainsKey(n.Split('.')[0]))) throw new InvalidOperationException("Simulation gate self-check failed: an unlisted system is allowed");
        Log(new { k = "gate", installed = !localSimulation, denied = DeniedNames, allowed = AllowedNames });
    }

    /// <summary>False (the phase does not run) on the replica world; the stock behaviour everywhere else.</summary>
    static bool GatePhase(World __0, MethodBase __originalMethod)
    {
        if (!engaged || __0.QualificationWorld != worldId) return true;
        if (Denied.TryGetValue(__originalMethod, out int index)) Interlocked.Increment(ref deniedCalls[index]);
        return false;
    }

    static bool GateOwn(World __instance, MethodBase __originalMethod)
    {
        if (!engaged || __instance.QualificationWorld != worldId) return true;
        if (Denied.TryGetValue(__originalMethod, out int index)) Interlocked.Increment(ref deniedCalls[index]);
        return false;
    }

    static long squadsEmptied, membersRefused;

    static void BeforeSpawnSquad(World __0, ref PopulationSystem.BuiltSquad __1)
    {
        if (!engaged || __0.QualificationWorld != worldId || __1.Members.Count == 0) return;
        Interlocked.Increment(ref squadsEmptied); Interlocked.Add(ref membersRefused, __1.Members.Count);
        __1 = __1 with { Members = [] };
    }

    static long DeniedCalls() { long sum = 0; for (int i = 0; i < deniedCalls.Length; i++) sum += Interlocked.Read(ref deniedCalls[i]); return sum; }
}

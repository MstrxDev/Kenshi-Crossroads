// Kenshi: Crossroads C11 assignment 7. GPL-3.0-or-later.
// A squad whose leader is down (docs/c11-a7-upstream-integration.md section 5.2). Meitou v0.24.0 (156d42f, ceb7481) has a member stand in for a
// knocked-out or carried leader, as the original's effective leader (FUN_140792b90): it takes the leader's goals and walks the patrol, and the
// followers follow it; on v0.23.2 such a squad halted while its leader lay. SQ checks it on the real engine (every stored diff) and the pinned
// upstream's synthetic test town (no Kenshi data), whose residents patrol by day: the stand-in leads and the squad moves on; membership, the stored
// leader and every person key are unchanged; a save taken meanwhile keeps the stored leader as the leader; the leader woken leads again.
using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using Meitou.Tests.Simulation;
using SimWorld = Meitou.Simulation.World;

namespace Crossroads.Play.Tests;

static class SquadLeaderChecks
{
    const int Window = 300;

    static FcsRecord Task(string id, TaskType type, TaskPriority tier)
    {
        var r = SyntheticTown.Rec(id, FcsRecordType.AiTask, type.ToString());
        r.Ints["enum"] = (int)type; r.Ints["classification"] = (int)tier; r.Ints["targeting"] = (int)TaskTargetType.Specific; r.Ints["ending"] = 0;
        return r;
    }

    /// <summary>
    /// The residents' squads patrol the town all day: the leader walks the patrol, the others follow their squad leader (the goal person 208 had),
    /// in the upstream AI tests' record form (as ThinkChecks gives them hours).
    /// </summary>
    static List<FcsRecord> Package()
    {
        var patrol = Task("921-t", TaskType.PatrolTown, TaskPriority.NonUrgent);
        var follow = Task("922-t", TaskType.FollowSquadleader, TaskPriority.NonUrgent);
        var package = SyntheticTown.Rec("930-t", FcsRecordType.AiPackage, "SQ patrol");
        package.References["Leader AI Goals"] = [SyntheticTown.Ref("921-t", 0, 24, 0)];
        package.References["Squad AI Goals"] = [SyntheticTown.Ref("922-t", 0, 24, 0)];
        return [patrol, follow, package];
    }

    static string P(Vector3 v) => $"({v.X:0}, {v.Z:0})";

    public static void Run(Action<string, bool, string> check)
    {
        var data = SyntheticTown.Data(SyntheticTown.Database(residentSquads: 3, roaming: true, anatomy: true, extra: Package(),
            changePatrol: p => p.References["AI packages"] = [SyntheticTown.Ref("930-t", 0)]));
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var systems = StandardSystems.Build(data, walk, new StandardSystemOptions
        {
            Parts = StandardParts.Population | StandardParts.Player | StandardParts.Movement | StandardParts.Ai | StandardParts.Body, SynchronousPaths = true,
        }).Systems;
        var w = new SimWorld(new WorldSettings { Seed = 5, Threads = 2, StartHours = 24 + 13, MinPartitionSize = 4, PublishSnapshots = false }, walk, systems);
        try
        {
            // Person keys as the host gives them (the identity diff's allocator), so identity is checked as on a shared world.
            w.ConfigureQualificationIdentity(Guid.Parse("7f3c2a10-0000-4000-8000-00000000a7a7"));
            w.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = 0 });
            w.RunTicks(900);
            var table = w.Characters;
            Vector3 At(CharacterId id) => table.Previous[id.Slot].Position;
            bool Down(CharacterId id) => table.Cold(id.Slot) is { Medical.Incapacitated: true };
            ulong Key(CharacterId id) => table.Cold(id.Slot)!.QualificationPerson!.Value.Number;

            // A squad of the town's residents with a leader and at least two others, all standing, the leader walking its patrol.
            Squad? squad = null; CharacterId leader = default;
            foreach (var q in w.Squads.All.Where(q => q.Members.Count >= 3 && q.Members.All(m => table.IsAlive(m) && table.Cold(m.Slot) is { IsPlayer: false, Ai: not null })))
            {
                var before = At(q.Leader);
                w.RunTicks(Window);
                if (Vector3.Distance(before, At(q.Leader)) > 20) { squad = q; leader = q.Leader; break; }
            }
            if (squad is null) { check("SQ1 a resident squad walks its patrol behind its leader", false, "no resident squad of three or more whose leader walks"); return; }
            var members = squad.Members.ToList();
            var keys = members.ToDictionary(m => m, Key);
            var others = members.Where(m => m != leader).ToList();
            check("SQ1 a resident squad walks its patrol behind its leader (the acting leader is the leader)",
                PopulationSystem.ActingLeaderOf(w, squad) == leader && AiSystem.RoleOf(w, squad, leader, table.Cold(leader.Slot)!) == AiRole.Leader,
                $"squad {squad.Id} of {members.Count}, leader person {keys[leader]} at {P(At(leader))}, goal {table.Cold(leader.Slot)!.Ai!.Goal?.Task.Type}; acting leader person {Key(PopulationSystem.ActingLeaderOf(w, squad))}");

            // SQ2: the leader knocked out (the engine's own debug knock-out, 60 s): a member stands in, takes the leader's goals and walks on; the
            // followers follow it. Membership, the stored leader and every person key unchanged.
            w.Commands.Enqueue(new DebugKnockOut([leader], 60) { Tick = w.Tick });
            w.RunTicks(30);
            var acting = PopulationSystem.ActingLeaderOf(w, squad);
            var standIn = acting;
            var leaderAt = At(leader); var actingAt = At(acting);
            var followersAt = others.Where(m => m != acting).ToDictionary(m => m, At);
            w.RunTicks(2 * Window);
            var actingNow = PopulationSystem.ActingLeaderOf(w, squad);
            float actingWalked = Vector3.Distance(actingAt, At(acting)), leaderMoved = Vector3.Distance(leaderAt, At(leader));
            var followers = others.Where(m => m != acting).ToList();
            float farthest = followers.Count == 0 ? 0 : followers.Max(m => Vector2.Distance(new(At(m).X, At(m).Z), new(At(acting).X, At(acting).Z)));
            int followersMoved = followers.Count(m => Vector3.Distance(followersAt[m], At(m)) > 20);
            bool same = squad.Members.Count == members.Count && members.All(squad.Members.Contains) && squad.Leader == leader && members.All(m => Key(m) == keys[m]);
            check("SQ2 the leader knocked out: a member stands in, takes the leader's goals and walks the patrol; the followers follow it; membership and person keys unchanged",
                Down(leader) && acting != leader && actingNow == acting && AiSystem.RoleOf(w, squad, acting, table.Cold(acting.Slot)!) == AiRole.Leader && actingWalked > 50 && leaderMoved < 5
                    && (followers.Count == 0 || followersMoved == followers.Count && farthest < 200) && same,
                $"leader person {keys[leader]} down {Down(leader)}, moved {leaderMoved:0.0}; stand-in person {Key(acting)} (role {AiSystem.RoleOf(w, squad, acting, table.Cold(acting.Slot)!)}, goal "
                + $"{table.Cold(acting.Slot)!.Ai!.Goal?.Task.Type}) walked {actingWalked:0} in {2 * Window} ticks to {P(At(acting))}; {followersMoved} of {followers.Count} followers moved, the farthest {farthest:0} from it; "
                + $"members {squad.Members.Count} (same {same}), stored leader person {Key(squad.Leader)}; followers: "
                + string.Join("; ", followers.Select(m => $"person {Key(m)} task {(CharacterTask)table.Previous[m.Slot].Task} goal {table.Cold(m.Slot)!.Ai?.Goal?.Task.Type} "
                    + $"follow order {(table.Cold(m.Slot)!.FollowOrder.IsNone ? "-" : Key(table.Cold(m.Slot)!.FollowOrder).ToString())} at {P(At(m))}, {Vector3.Distance(At(m), At(acting)):0} from the stand-in, "
                    + $"{Vector3.Distance(At(m), At(leader)):0} from the leader, moved {Vector3.Distance(followersAt[m], At(m)):0}")));

            // SQ3: a save taken while the leader is down keeps the stored leader as the squad's leader, and every member once (the stand-in is not
            // written as the leader: it leads only while the leader is down, as the original's effective leader is never stored).
            var save = SaveCapture.Capture(w, data, new SaveClock(3, 7, 45), null);
            var saved = save.Characters.Select(c => (Person: w.ReadQualificationPerson(c.GameState)?.Number, c.IsLeader)).Where(c => c.Person is not null).ToList();
            bool leaderSaved = saved.Count(c => c.Person == keys[leader] && c.IsLeader) == 1, standInNotLeader = saved.Count(c => c.Person == keys[standIn] && !c.IsLeader) == 1;
            bool allOnce = members.All(m => saved.Count(c => c.Person == keys[m]) == 1);
            check("SQ3 a save taken while the leader is down keeps the stored leader as the squad's leader and every member once",
                leaderSaved && standInNotLeader && allOnce,
                $"in the save: leader person {keys[leader]} written as leader {leaderSaved}; stand-in person {keys[standIn]} written as a member {standInNotLeader}; every member once {allOnce}");

            // SQ4: the leader woken (the engine's own wake-up): it leads again, takes its goals back and walks; the stand-in follows.
            w.Commands.Enqueue(new DebugWake([leader]) { Tick = w.Tick });
            w.RunTicks(30);
            var wokeAt = At(leader);
            w.RunTicks(2 * Window);
            float walkedAgain = Vector3.Distance(wokeAt, At(leader));
            check("SQ4 the leader woken leads again: it is the acting leader, takes its goals back and walks; membership and keys unchanged",
                !Down(leader) && PopulationSystem.ActingLeaderOf(w, squad) == leader && AiSystem.RoleOf(w, squad, leader, table.Cold(leader.Slot)!) == AiRole.Leader
                    && walkedAgain > 20 && squad.Members.Count == members.Count && members.All(m => Key(m) == keys[m]),
                $"leader person {keys[leader]} down {Down(leader)}, acting leader person {Key(PopulationSystem.ActingLeaderOf(w, squad))}, goal {table.Cold(leader.Slot)!.Ai!.Goal?.Task.Type}, "
                + $"walked {walkedAgain:0} in {2 * Window} ticks; members {squad.Members.Count}");
        }
        finally
        {
            w.Dispose();
            foreach (var s in w.Systems) (s as IDisposable)?.Dispose();
        }
    }
}

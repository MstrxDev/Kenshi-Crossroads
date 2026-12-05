// Kenshi: Crossroads C11 assignment 6: the dead of squads wiped out near one seat, the other, both or neither, through commits, looting, a seat leaving
// and returning, a fresh host and a failed commit. GPL-3.0-or-later.
// Found by the Stage 3 W walk (run 20261126-080927): the Hub's guards killed the last of a roaming bandit squad far from both seats; the engine's save
// (the original's saver rule, SaveCapture.KeepsDead) writes a squad with no one alive only while one of its dead is carried or the player squad's
// leader is within 500 units, so it left the seven bodies out and every later commit was refused. Both seats share the player's squad, led by seat A's
// character: a body beside seat B was dropped whenever seat A stood elsewhere (WS1 shows it with the rule as it was). The correction (engine diff
// multi-seat-save): a commit's capture writes every body the world holds (SaveCaptureOptions.KeepsWorldDead), and the rule counts every seat as a player
// (PlayerNear with the viewers). The A6 host's removal of left-out bodies after publishing is gone; anyone missing from a capture refuses the commit.
// Headless, deterministic: four NPCs (the engine's debug spawn, each a squad of its own) killed at chosen places round the two seats.
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Simulation;

namespace Crossroads.Play.Tests;

static class WipedSquad
{
    static readonly Vector2[] Directions = [new(1, 0), new(0, 1), new(-1, 0), new(0, -1), new(0.7f, 0.7f), new(-0.7f, -0.7f)];

    /// <summary>A walk of a seat's character of about 150 units in the first direction the engine completes; its final answer.</summary>
    static Response? Walk(Control c, bool seatA = true)
    {
        Response? last = null;
        foreach (var d in Directions)
        {
            var st = c.State(); var me = seatA ? st.A() : st.B();
            var request = c.Move(st, Guid.NewGuid(), new(me.Position.X + d.X * 150, me.Position.Y, me.Position.Z + d.Y * 150));
            c.Send(request);
            last = c.Final(request.RequestId, 90);
            if (last?.Status == "Accepted") return last;
        }
        return last;
    }

    /// <summary>One move order of seat A's character, about 150 units the first way; its final answer (no retry: a refusal stays the answer).</summary>
    static Response? WalkOnce(Control c, int way = 0)
    {
        var st = c.State(); var me = st.A(); var d = Directions[way % Directions.Length];
        var request = c.Move(st, Guid.NewGuid(), new(me.Position.X + d.X * 150, me.Position.Y, me.Position.Z + d.Y * 150));
        c.Send(request);
        return c.Final(request.RequestId, 90);
    }

    /// <summary>The committed checkpoint's persons: number and whether its record is dead.</summary>
    static Dictionary<ulong, bool> Saved(Suite s, string name) =>
        s.Paths.Read(name).Container.Save.Characters
            .Select(c => (Key: QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person)), Dead: c.Medical?.Bools.GetValueOrDefault("dead") == true))
            .Where(c => c.Key is not null).GroupBy(c => c.Key!.Value.Number).ToDictionary(g => g.Key, g => g.First().Dead);

    public static void Run(Suite s)
    {
        string name = s.Clone("ws");
        var host = CoopScene.StartHost(s, name);
        Control? a = null, b = null;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("WS0 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            a = new Control(host.Port); b = new Control(host.Port);
            a.Hello(s.Instance.Invite, "A"); var state = b.Hello(s.Instance.InviteB, "B").State!;
            CoopScene.Await(() => host.Logged("coverage-viewers"), l => l.GetProperty("viewers").GetArrayLength() == 2, 20);
            // The seats start side by side: seat B walks away first (legs of 380 units, the host's orders being 12-600 units, the first way the engine
            // completes) until it is more than 650 units from seat A, so that a body can lie beside one seat and far from the other.
            Response? apartWalk = null;
            static float Gap(WorldState w) => Vector2.Distance(new(CoopScene.At(w.B()).X, CoopScene.At(w.B()).Z), new(CoopScene.At(w.A()).X, CoopScene.At(w.A()).Z));
            foreach (var d in Directions)
            {
                for (int leg = 0; leg < 3 && Gap(b.State()) <= 650; leg++)
                {
                    var st = b.State(); var me = st.B();
                    var away = b.Move(st, Guid.NewGuid(), new(me.Position.X + d.X * 380, me.Position.Y, me.Position.Z + d.Y * 380));
                    b.Send(away);
                    apartWalk = b.Final(away.RequestId, 120);
                    if (apartWalk?.Status != "Accepted") break;
                }
                if (Gap(b.State()) > 650) break;
            }
            state = a.State();
            var atA = CoopScene.At(state.A()); var atB = CoopScene.At(state.B());
            var ab = new Vector3(atB.X - atA.X, 0, atB.Z - atA.Z); float apart = ab.Length(); var dir = ab / apart; var side = new Vector3(-dir.Z, 0, dir.X);
            static float Flat(Vector3 p, Vector3 q) => Vector2.Distance(new(p.X, p.Z), new(q.X, q.Z));

            var known = new HashSet<ulong>();
            ulong Spawned(Vector3 place, bool withItem)
            {
                long from = scene.HostTick();
                scene.Command("spawn", at: place, record: "Dust Bandit");
                var made = CoopScene.Await(() => host.Logged("npc-lifecycle"), l => CoopScene.Str(l, "event") == "created" && CoopScene.Tick(l) > from - 300
                    && !known.Contains(CoopScene.U(l, "person")) && Vector2.Distance(new(l.GetProperty("at")[0].GetSingle(), l.GetProperty("at")[2].GetSingle()), new(place.X, place.Z)) < 200, 30);
                ulong npc = made is { } m ? CoopScene.U(m, "person") : 0;
                if (npc > 0) known.Add(npc);
                if (npc > 0 && withItem) { scene.Command("give-item", npc, record: "Iron Club"); Thread.Sleep(500); }
                return npc;
            }
            (ulong Person, string Text) KilledAt(Vector3 place, string label, bool withItem = false)
            {
                ulong npc = Spawned(place, withItem);
                var spawned = (Status: npc > 0 ? "Done" : "none", 0);
                var killed = npc > 0 ? scene.Command("kill", npc) : ("NotFound", "", 0UL);
                var died = npc > 0 ? CoopScene.Await(() => host.Logged("npc-lifecycle"), l => CoopScene.Str(l, "event") == "died" && CoopScene.U(l, "person") == npc, 30) : null;
                return (died is null ? 0 : npc, $"{label}: person {npc} at {Flat(place, atA):0} from A and {Flat(place, atB):0} from B (spawn {spawned.Status}, kill {killed.Item1}, died {(died is not null ? "yes" : "no")})");
            }
            JsonElement? CaptureCheck(string? rule = null)
            {
                var answer = scene.Command("capture-check", quantity: rule switch { "original-rule" => 1, "original-leader-rule" => 2, _ => null });
                return answer.Status == "Done" ? host.Logged("capture-check").LastOrDefault() : null;
            }
            static HashSet<ulong> Missing(JsonElement? e) => e is { } x && x.TryGetProperty("missingNumbers", out var m) ? [.. m.EnumerateArray().Select(v => v.GetUInt64())] : [];
            string Of(HashSet<ulong> set, params (ulong P, string L)[] named) => "{" + string.Join(", ", named.Where(n => set.Contains(n.P)).Select(n => n.L)) + "}";

            // ---- four bodies: near A only, near B only, far from both, between both (each NPC a squad of its own: the squad wiped out) ----
            var nearA = KilledAt(atA - dir * 250, "near A only", withItem: true);
            var nearB = KilledAt(atB + dir * 250, "near B only");
            var farBoth = KilledAt((atA + atB) / 2 + side * 1300, "far from both");
            var between = KilledAt((atA + atB) / 2, "between both");
            (ulong, string)[] four = [(nearA.Person, "near A"), (nearB.Person, "near B"), (farBoth.Person, "far"), (between.Person, "between")];
            bool made4 = four.All(f => f.Item1 > 0);
            // A squad of the world's own (a template's, as the population makes them) wiped out near seat A: the nearest NPC's whole squad, every member
            // killed with the engine's own DebugKill. The debug spawns above are one-person squads of no template, which a loaded checkpoint keeps in
            // the save only (SaveLoader: a non-town platoon without a squad template is not made); the fresh-host check (WS8) needs real squads.
            ulong[] real = [];
            string realText = "none";
            foreach (var probe in new[] { atA, atA + side * 600, atA - side * 600, atA - dir * 600 })
            {
                var info = scene.Command("squad-info", at: probe);
                var row = host.Logged("squad-info").LastOrDefault();
                if (info.Status != "Done" || row.ValueKind != JsonValueKind.Object) continue;
                var members = row.GetProperty("members").EnumerateArray().ToArray();
                if (members.Length is < 1 or > 8 || members.Any(m => m.GetProperty("player").GetBoolean() || m.GetProperty("dead").GetBoolean())
                    || CoopScene.Str(row, "template").Length == 0 || members.Any(m => known.Contains(m.GetProperty("person").GetUInt64()))) continue;
                var wiped = scene.Command("kill-squad", CoopScene.U(row, "person"));
                if (wiped.Status != "Done") continue;
                real = [.. wiped.Detail.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ulong.Parse)];
                foreach (var r in real) CoopScene.Await(() => host.Logged("npc-lifecycle"), l => CoopScene.Str(l, "event") == "died" && CoopScene.U(l, "person") == r, 20);
                realText = $"squad {CoopScene.U(row, "squad")} (template {CoopScene.Str(row, "template")}, town {CoopScene.U(row, "town")}, platoon {row.GetProperty("platoon")}) of {real.Length}: {string.Join(",", real)}";
                break;
            }
            string placed = $"real squad wiped: {realText}; seat B walked away ({apartWalk?.Status ?? "no answer"}); seats {apart:0} apart; " + string.Join("; ", new[] { nearA.Text, nearB.Text, farBoth.Text, between.Text });

            var leader = Missing(CaptureCheck("original-leader-rule"));
            var original = Missing(CaptureCheck("original-rule"));
            var commitRule = Missing(CaptureCheck());
            s.Check("WS1 the rule as it was (the player squad's leader only): a body beside seat B is dropped because seat A stands away, and the far one",
                made4 && leader.Contains(nearB.Person) && leader.Contains(farBoth.Person) && !leader.Contains(nearA.Person) && !leader.Contains(between.Person),
                $"{placed}; missing with the leader-only rule: {Of(leader, four)} (diagnosis only: no commit captures so)");
            s.Check("WS2 with every seat counted as a player, the original's rule keeps the bodies beside either seat; it would still drop the one far from both",
                made4 && original.Contains(farBoth.Person) && !original.Contains(nearB.Person) && !original.Contains(nearA.Person) && !original.Contains(between.Person),
                $"missing with the original's rule and the seats: {Of(original, four)} (diagnosis only)");
            s.Check("WS3 a commit's capture keeps every body the world holds: nothing is missing", made4 && commitRule.Count == 0,
                $"missing with the commit's rule: {commitRule.Count}");

            // ---- a commit: accepted; the checkpoint holds the four as dead; none leaves the live world ----
            long before = s.Paths.Evidence(name).Revision;
            var walk1 = Walk(a);
            var saved1 = Saved(s, name); long rev1 = s.Paths.Evidence(name).Revision;
            bool removedAny() => host.Logged("npc-lifecycle").Any(l => CoopScene.Str(l, "event") == "removed" && four.Any(f => f.Item1 == CoopScene.U(l, "person")));
            s.Check("WS4 the next commit is accepted and holds all four bodies and the wiped squad's, dead, under their person numbers; none is removed from the world",
                made4 && real.Length > 0 && walk1?.Status == "Accepted" && rev1 == before + 1 && four.All(f => saved1.TryGetValue(f.Item1, out bool dead) && dead)
                    && real.All(r => saved1.TryGetValue(r, out bool rd) && rd) && !removedAny()
                    && host.Logged("save-left-out").Length == 0 && host.Logged("npc-lifecycle-anomaly").Length == 0,
                $"walk {walk1?.Status ?? "no answer"}; revision {before} -> {rev1}; the wiped squad's {real.Length} in the checkpoint dead: {real.All(r => saved1.TryGetValue(r, out bool rd2) && rd2)}; in the checkpoint: {string.Join(", ", four.Select(f => $"{f.Item2} {(saved1.TryGetValue(f.Item1, out bool d) ? d ? "dead" : "ALIVE" : "MISSING")}"))}; removed: {removedAny()}");

            // ---- looting: seat A loots the body near it; the next commit holds the looted body ----
            state = a.State();
            int itemsBefore = state.A().Items?.Sum(i => i.Quantity) ?? 0;
            var loot = CoopScene.Act(a, state, "loot", Guid.NewGuid(), opponent: scene.P(nearA.Person));
            a.Send(loot);
            var looted = a.Final(loot.RequestId, 150);
            var lootCommit = looted?.Status == "Accepted" ? scene.Committed(loot.Operation, 15) : null;
            int itemsAfter = a.State().A().Items?.Sum(i => i.Quantity) ?? 0;
            var saved2 = Saved(s, name);
            s.Check("WS5 a looted body: the loot is receipted and committed; the body stays in the world and in the checkpoint, dead",
                looted?.Status == "Accepted" && lootCommit is not null && itemsAfter > itemsBefore && saved2.TryGetValue(nearA.Person, out bool la) && la && !removedAny(),
                $"loot {looted?.Status ?? "no answer"} ({looted?.Detail}); A carries {itemsBefore} -> {itemsAfter} units; the body in the checkpoint: {(saved2.TryGetValue(nearA.Person, out bool l2) ? l2 ? "dead" : "ALIVE" : "MISSING")}");

            // ---- seat B leaves and comes back: the body beside it stays ----
            b.Dispose(); b = null;
            var left = CoopScene.Await(() => host.Logged("coverage-viewers"), l => l.GetProperty("reason").GetString() == "left B", 15);
            var walk2 = Walk(a);
            var saved3 = Saved(s, name);
            b = new Control(host.Port);
            var back = b.Hello(s.Instance.InviteB, "B");
            var walk3 = Walk(b, seatA: false);
            var saved4 = Saved(s, name);
            s.Check("WS6 seat B leaves and returns: the bodies beside it stay in the world and in each commit (while B is away and after it is back)",
                left is not null && walk2?.Status == "Accepted" && back.Status == "Current" && walk3?.Status == "Accepted" && saved3.ContainsKey(nearB.Person) && saved4.ContainsKey(nearB.Person)
                    && saved4.ContainsKey(between.Person) && !removedAny() && CaptureCheck() is { } cc && Missing(cc).Count == 0,
                $"B left ({left is not null}); commit while away {walk2?.Status ?? "no answer"} holds the body near B: {saved3.ContainsKey(nearB.Person)}; B back {back.Status}, its walk {walk3?.Status ?? "no answer"}, the commit holds it: {saved4.ContainsKey(nearB.Person)}");

            // ---- the safeguard: a commit whose capture lacks a living person, or a body, is refused (test-only omission); then the next is accepted ----
            ulong livingNpc = Spawned(CoopScene.At(a.State().A()) + side * 300, false);
            Thread.Sleep(1500);
            (Response? R, string Text) Refused(ulong person)
            {
                scene.Command("omit-next-capture", person);
                var r = WalkOnce(a);
                return (r, $"{r?.Status ?? "no answer"} ({r?.Detail})");
            }
            long revBefore = s.Paths.Evidence(name).Revision;
            var (refusedLiving, livingText) = Refused(livingNpc);
            // The refusal rolled the world back to the committed revision: the wiped squad's bodies are made again as their platoon activates.
            ulong bodyPerson = real.Length > 0 ? real[0] : nearB.Person;
            for (int i = 0; i < 30; i++)
            {
                var again = CaptureCheck();
                if (again is { } bk && bk.TryGetProperty("deadInWorld", out var dw) && dw.EnumerateArray().Any(v => v.GetUInt64() == bodyPerson)) break;
                Thread.Sleep(1000);
            }
            var (refusedBody, bodyText) = Refused(bodyPerson);
            var after = Walk(a);
            long revAfter = s.Paths.Evidence(name).Revision;
            var notCommitted = host.Logged("operation-not-committed").Select(l => CoopScene.Str(l, "detail")).ToArray();
            bool namedLiving = notCommitted.Any(d => d.Contains("missing from the capture") && d.Contains($"{livingNpc} Dust Bandit") && d.Contains("dead False"));
            bool namedBody = notCommitted.Any(d => d.Contains("missing from the capture") && d.Contains($"{bodyPerson} ") && d.Contains("dead True"));
            s.Check("WS7 the safeguard: a commit whose capture lacks a living person is refused, and so is one that lacks a body, each named; the next commit is accepted",
                livingNpc > 0 && refusedLiving?.Status != "Accepted" && refusedBody?.Status != "Accepted" && namedLiving && namedBody && after?.Status == "Accepted" && revAfter == revBefore + 1,
                $"living person {livingNpc} left out: {livingText}, named in the refusal {namedLiving}; body {bodyPerson} left out: {bodyText}, named {namedBody}; then {after?.Status ?? "no answer"}; revision {revBefore} -> {revAfter}");

            // ---- a failed commit (an injected I/O error after the capture): the world goes back to the committed revision, bodies included ----
            a.Dispose(); a = null; b?.Dispose(); b = null;
            File.WriteAllText(s.Paths.StopFile(name), ""); host.WaitExit(60); host.Dispose();
            var committed = Saved(s, name);
            host = new HostProcess(s.Paths, name, s.NextPort(), Path.Combine(s.OutDir, name + "-restart-host.log"), fault: "throw:after-capture",
                env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1" });
            if (host.Wait("listening", 240) is null) { s.Check("WS8 fresh host", false, host.Errors); return; }
            scene = new CoopScene(s, host);
            var loaded = host.Logged("world-loaded").LastOrDefault();
            var deadAtLoad = loaded.ValueKind == JsonValueKind.Object ? loaded.GetProperty("lifecycle").GetProperty("deadInWorld").EnumerateArray().Select(x => x.GetUInt64()).ToHashSet() : [];
            a = new Control(host.Port); b = new Control(host.Port);
            a.Hello(s.Instance.Invite, "A"); b.Hello(s.Instance.InviteB, "B");
            // The saved platoons come into the world as the population activates them round the seats (a 2 s dwell once their zone's navmesh is ready).
            HashSet<ulong> deadNow = [];
            JsonElement? freshCheck = null;
            for (int i = 0; i < 30 && !(real.Length > 0 && real.All(deadNow.Contains)); i++)
            {
                Thread.Sleep(1000);
                freshCheck = CaptureCheck();
                deadNow = freshCheck is { } fc && fc.TryGetProperty("deadInWorld", out var dw) ? [.. dw.EnumerateArray().Select(v => v.GetUInt64())] : [];
            }
            var fresh = Missing(freshCheck);
            // Diagnosis: the saved platoons holding each of the four, and their stand-ins' state.
            var platoons = four.Select(f => { scene.Command("platoon-check", f.Item1); var l = host.Logged("platoon-check").LastOrDefault(); return l.ValueKind == JsonValueKind.Object ? l.GetProperty("rows").GetRawText() : "none"; }).ToArray();
            Console.WriteLine("WS8 platoons: " + string.Join(" | ", platoons));
            s.Check("WS8 a fresh host process on the committed world: the wiped squad's bodies come back into its world, dead, under their numbers; its capture lacks no one",
                real.Length > 0 && real.All(deadNow.Contains) && real.All(r => committed.TryGetValue(r, out bool d) && d) && fresh.Count == 0 && four.All(f => committed.TryGetValue(f.Item1, out bool d4) && d4),
                $"the wiped squad ({real.Length}): dead in the world at load {real.Count(deadAtLoad.Contains)}, once its platoon is made {real.Count(deadNow.Contains)}; missing from its capture: {fresh.Count}; "
                    + $"the four debug spawns (no squad template): in the checkpoint, dead, {four.All(f => committed.TryGetValue(f.Item1, out bool d5) && d5)}; in the fresh world {four.Count(f => deadNow.Contains(f.Item1))} (a template-less non-town platoon stays in the save only)");
            var fifth = KilledAt(atA + side * 1600, "after the last commit, far from both");
            long revF = s.Paths.Evidence(name).Revision;
            var failed = WalkOnce(a);
            var faultLine = CoopScene.Await(() => host.Logged("fault"), l => true, 10) ?? default;
            var retry = Walk(a);
            var savedF = Saved(s, name); long revR = s.Paths.Evidence(name).Revision;
            var afterRollback = Missing(CaptureCheck());
            s.Check("WS9 a commit that fails after its capture: nothing is published, the world goes back to the committed revision (the bodies with it); the next commit holds them",
                faultLine.ValueKind == JsonValueKind.Object && failed?.Status != "Accepted" && retry?.Status == "Accepted" && revR == revF + 1 && four.All(f => savedF.TryGetValue(f.Item1, out bool d) && d)
                    && real.All(r => savedF.TryGetValue(r, out bool rf) && rf)
                    && afterRollback.Count == 0,
                $"injected fault {(faultLine.ValueKind == JsonValueKind.Object ? CoopScene.Str(faultLine, "point") : "not hit")}; that commit {failed?.Status ?? "no answer"}; the next {retry?.Status ?? "no answer"}, revision {revF} -> {revR}; "
                    + $"four bodies in it: {four.All(f => savedF.ContainsKey(f.Item1))}, the wiped squad's: {real.All(savedF.ContainsKey)}; the body killed after the last commit ({fifth.Person}) {(savedF.ContainsKey(fifth.Person) ? "in it" : "not in it (the rolled-back evolution, FG1 restriction 1)")}; missing from a capture now: {afterRollback.Count}");
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or KeyNotFoundException or TimeoutException) { s.Check("WS harness", false, e.ToString()); }
        finally
        {
            a?.Dispose(); b?.Dispose();
            File.WriteAllText(s.Paths.StopFile(name), ""); host.WaitExit(60); host.Dispose();
        }
    }
}

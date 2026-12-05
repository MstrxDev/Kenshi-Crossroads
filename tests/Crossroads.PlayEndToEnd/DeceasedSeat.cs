// Kenshi: Crossroads C11 assignment 3 (continuation): persistent player seats (docs/c11-coop-combat.md section 7). GPL-3.0-or-later.
//   DS   a real Kenshi world on a headless host, both seats on the control channel: a corrupted or missing seat binding refused at load; a knock-out
//        is not a death and interrupts a walk without holding the other seat's commit; a knocked-out character comes back through a restart as a live
//        seat; a seat's character killed during its own fight (the engine's kill) commits as a death; the characterless seat is refused every order,
//        reconnects and watches; the surviving seat plays on; restarts with one deceased seat and with every seat characterless; no character is made,
//        revived or handed over; the committed record and seat record are kept.
//   GDS  the smallest graphical check: two real Meitou clients; seat A's character dies, its client says so and forwards nothing; after a host restart
//        client A joins as a characterless seat and watches, client B plays on.
// World set-up and deaths use the host's test-only control (the engine's own debug commands). Single PC, loopback: not physical multi-machine play.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Simulation;
using static Crossroads.Play.Tests.TwoClients;

namespace Crossroads.Play.Tests;

static class DeceasedSeat
{
    /// <summary>The camera-record string of the committed seat record (PlayHost.SeatRecordKey).</summary>
    const string SeatRecordKey = "crossroads seats v1";
    static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();
    static PersonState? Find(WorldState st, ulong n) => st.People.FirstOrDefault(p => p.Person.EndsWith(":" + n, StringComparison.Ordinal));
    static SeatState? SeatOf(WorldState st, string seat) => st.Seats?.FirstOrDefault(x => x.Player == seat);
    static string Seats(WorldState? st) => st is null ? "no state" : string.Join(", ", st.Seats?.Select(x => $"{x.Player} {x.Character}{(x.Revision is { } r ? "@" + r : "")}") ?? ["none"]);
    static readonly Vector2[] Directions = [new(1, 0), new(0, 1), new(-1, 0), new(0, -1), new(0.7f, 0.7f), new(-0.7f, -0.7f), new(0.7f, -0.7f), new(-0.7f, 0.7f)];

    static Request MoveOf(Control c, WorldState st, PersonState p, Vector2 dir, float length, Binding? binding = null) =>
        new(Wire.Version, "move", Guid.NewGuid(), Guid.NewGuid(), binding ?? p.Binding, new(p.Position.X + dir.X * length, p.Position.Y, p.Position.Z + dir.Y * length),
            Session: c.Session!.Id, Revision: st.Revision);

    /// <summary>A walk of about <paramref name="length"/> units in the first direction the engine completes; its final answer.</summary>
    static (Response? Final, Request? Request) Walk(Control c, ulong person, float length, double seconds = 60)
    {
        Response? last = null; Request? sent = null;
        foreach (var dir in Directions)
        {
            var st = c.State();
            if (Find(st, person) is not { } me) return (null, null);
            sent = MoveOf(c, st, me, dir, length);
            c.Send(sent);
            last = c.Final(sent.RequestId, seconds);
            if (last?.Status is "Accepted" or "RecoveredAccepted") return (last, sent);
            if (last?.Status is "Deceased" or "Incapacitated" or "CharacterMissing") return (last, sent);
        }
        return (last, sent);
    }

    /// <summary>Starts a host that is expected to refuse the world; its refusal (stderr) or null if it listened.</summary>
    static string? Refusal(Suite s, string name, string tag)
    {
        using var host = new HostProcess(s.Paths, name, s.NextPort(), Path.Combine(s.OutDir, $"{name}-{tag}-host.log"), env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1" });
        var listening = host.Wait("listening", 120);
        if (listening is not null) { s.Stop(host); return null; }
        host.WaitExit(30);
        return host.Errors;
    }

    static string Reason(string? errors) => errors is null ? "it listened"
        : errors.Split('\n').FirstOrDefault(l => l.Contains("QualificationRecoveryRequired"))?.Split("QualificationRecoveryRequired:").LastOrDefault()?.Trim() ?? errors.Split('\n')[0];

    public static void Run(Suite s)
    {
        string name = s.Clone("ds");
        ulong nA = Seating.NumberA, nB = Seating.NumberB;
        string manifest = s.Paths.Manifest(name);
        string original = File.ReadAllText(manifest);
        var seatsJson = s.Instance.Seats!;
        string WithSeats(ulong a, ulong b) => JsonSerializer.Serialize(s.Instance with { Seats = [seatsJson[0] with { Person = a }, seatsJson[1] with { Person = b }] });

        // ---- DS0: a seat binding that names nobody, or somebody who is not a player character, is refused at load (the world is not touched) ----
        var before0 = s.Paths.Evidence(name);
        var savedAll = s.Paths.Read(name).Container.Save.Characters
            .Select(c => (Person: QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person)), c.Platoon.FactionId, c.Name)).ToArray();
        string playerFaction = savedAll.First(c => c.Person?.Number == nA).FactionId;
        var npcRecord = savedAll.FirstOrDefault(c => c.Person is { } p && p.Number != nA && p.Number != nB && c.FactionId != playerFaction);
        File.WriteAllText(manifest, WithSeats(nA, 999_999));
        string? missing = Refusal(s, name, "missing");
        File.WriteAllText(manifest, WithSeats(nA, npcRecord.Person?.Number ?? 999_998));
        string? npcBound = Refusal(s, name, "npc");
        File.WriteAllText(manifest, original);
        var after0 = s.Paths.Evidence(name);
        s.Check("DS0 a seat bound to nobody, or to a character that is not a player character, is refused at load; nothing durable changes",
            missing is not null && missing.Contains("QualificationRecoveryRequired") && npcBound is not null && npcBound.Contains("QualificationRecoveryRequired")
                && after0.Revision == before0.Revision && after0.Digest == before0.Digest,
            $"seat B as person 999999: refused ({Reason(missing)}); seat B as person {npcRecord.Person?.Number} ({npcRecord.Name}, an NPC): refused ({Reason(npcBound)}); revision {after0.Revision}, digest {after0.Digest[..12]} unchanged");

        var host = CoopScene.StartHost(s, name);
        Control? a = null, b = null;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("DS1 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            a = new Control(host.Port); b = new Control(host.Port);
            var helloA = a.Hello(s.Instance.Invite, "A"); var state = b.Hello(s.Instance.InviteB, "B").State!;

            // ---- DS1: a knock-out is not a death; a walk interrupted by it is not an arrival and does not hold the other seat's commit ----
            Response? interrupted = null; double interruptedAfter = -1; Request? walkA = null;
            foreach (var dir in Directions)
            {
                var st = a.State(); var me = Find(st, nA)!;
                walkA = MoveOf(a, st, me, dir, 480);
                a.Send(walkA);
                var first = a.Next(walkA.RequestId, 20);
                if (first?.Kind != PlayWire.AdmittedKind) continue;
                Thread.Sleep(800);
                var watch = Stopwatch.StartNew();
                scene.Command("knockout", nA, seconds: 20);
                interrupted = a.Final(walkA.RequestId, 30);
                interruptedAfter = watch.Elapsed.TotalSeconds;
                break;
            }
            var interruptLine = host.Logged("operation-interrupted").FirstOrDefault(l => walkA is not null && l.GetProperty("operation").GetGuid() == walkA.Operation);
            var downState = a.State();
            var refusedDown = a.Ask(MoveOf(a, downState, Find(downState, nA)!, Directions[0], 150));
            var walkB = Walk(b, nB, 200);
            var bAt = walkB.Final?.State?.Revision;
            bool seatLiveWhileDown = SeatOf(downState, "A")?.Character == "Live" && Find(downState, nA)?.Health is { Incapacitated: true, Dead: false };
            s.Check("DS1 a knock-out is not a death: seat A stays live; its walk ends Interrupted (no receipt, not an arrival); its orders are refused while down; seat B's walk commits without waiting",
                interrupted?.Status == PlayWire.InterruptedStatus && interrupted.Receipt is null && interruptedAfter < 5 && Has(interruptLine) && CoopScene.Str(interruptLine, "cause") == "down"
                    && !host.Logged("arrived").Any(l => walkA is not null && l.GetProperty("operation").GetGuid() == walkA.Operation)
                    && seatLiveWhileDown && refusedDown.Status == "Incapacitated" && walkB.Final?.Status == "Accepted",
                $"A's walk: {interrupted?.Status} {interruptedAfter:0.0} s after the knock-out ({interrupted?.Detail}); seats while down: {Seats(downState)}, A down {Find(downState, nA)?.Health?.Incapacitated}; "
                    + $"A's next order {refusedDown.Status} ({refusedDown.Detail}); B's walk {walkB.Final?.Status} at revision {bAt}");

            // ---- DS2: a knocked-out character comes back through a restart as a live seat ----
            var longKo = scene.Command("knockout", nA, seconds: 900);
            Thread.Sleep(1000);
            var walkB2 = Walk(b, nB, 200);   // the commit captures A unconscious
            var koCommit = walkB2.Final?.Receipt is { } kr ? scene.Committed(kr.Operation) : null;
            a.Dispose(); b.Dispose(); a = null; b = null;
            s.Stop(host); host.Dispose();
            host = CoopScene.StartHost(s, name);
            scene = new CoopScene(s, host);   // the new host process: its log answers the test commands
            var loaded1 = host.Wait("world-loaded", 300); var listening1 = host.Wait("listening", 120);
            a = new Control(host.Port); b = new Control(host.Port);
            var hA1 = a.Hello(s.Instance.Invite, "A"); var st1 = b.Hello(s.Instance.InviteB, "B").State!;
            var aDown = Find(st1, nA);
            var refusedKo = aDown is null ? null : a.Ask(MoveOf(a, st1, aDown, Directions[0], 150));
            var woke = scene.Command("wake", nA);
            WorldState? awake = null;
            for (int i = 0; i < 40 && awake is null; i++) { var x = a.State(); if (Find(x, nA)?.Health is { Incapacitated: false }) awake = x; else Thread.Sleep(500); }
            var walkAfter = awake is null ? (null, null) : Walk(a, nA, 150);
            s.Check("DS2 a knocked-out character is committed down and comes back down through a restart: its seat is live (not deceased), refused while down, plays once awake",
                longKo.Status == "Done" && walkB2.Final?.Status == "Accepted" && koCommit is { } kc && CoopScene.Unconscious(CoopScene.BodyIn(kc, nA)) && loaded1 is not null && listening1 is not null
                    && hA1.Session?.Character is null && SeatOf(st1, "A")?.Character == "Live" && aDown?.Health is { Incapacitated: true } && refusedKo?.Status == "Incapacitated"
                    && woke.Status == "Done" && awake is not null && walkAfter.Final?.Status == "Accepted",
                $"commit {walkB2.Final?.Receipt?.Revision} holds A {DeceasedText(koCommit is { } k1 ? CoopScene.BodyIn(k1, nA) : null)}; after the restart seats {Seats(st1)}, A's session character {hA1.Session?.Character ?? "(live)"}, "
                    + $"A down {aDown?.Health?.Incapacitated}; A's order {refusedKo?.Status}; woken ({woke.Status}); A's walk {walkAfter.Final?.Status}");

            // ---- DS3: seat A's character is killed during its own fight (the engine's kill); the fight's commit holds the death ----
            state = a.State();
            var arena = CoopScene.At(Find(state, nA)!) + new Vector3(0, 0, 350);
            long spawnFrom = scene.HostTick();
            var spawned = scene.Command("spawn", at: arena, record: "Dust Bandit");
            var made = scene.Created(arena, spawnFrom);
            ulong npc = made is { } m ? CoopScene.U(m, "person") : 0;
            Thread.Sleep(1000);
            state = a.State();
            var preDeath = Find(state, nA);   // A's own state and binding just before the fight (its slot and generation outlive the death)
            var attackA = CoopScene.Act(a, state, "attack", Guid.NewGuid(), opponent: scene.P(npc));
            a.Send(attackA); var admittedAttack = a.Next(attackA.RequestId, 20);
            long fightFrom = scene.HostTick();
            var engaged = CoopScene.Await(() => host.Logged("combat-hit"), l => CoopScene.Tick(l) >= fightFrom && (CoopScene.U(l, "attacker") == nA || CoopScene.U(l, "victim") == nA), 40);
            var killedA = scene.Command("kill", nA);
            var finalAttack = a.Final(attackA.RequestId, 120);
            var died = CoopScene.Await(() => host.Logged("seat-character-died"), l => CoopScene.Str(l, "seat") == "A", 10);
            var deceased = CoopScene.Await(() => host.Logged("seat-deceased"), l => CoopScene.Str(l, "seat") == "A", 10);
            var deathCommit = finalAttack?.Receipt is { } ar ? scene.Committed(ar.Operation) : null;
            long deathRevision = finalAttack?.Receipt?.Revision ?? -1;
            var ended = host.Logged("action-ended").FirstOrDefault(l => l.GetProperty("operation").GetGuid() == attackA.Operation);
            var seatMsgB = b.Seen(1).Where(t => t.Kind == PlayWire.SeatKind).ToArray();
            var stB = b.State();
            var record3 = s.Paths.Read(name).Container.Save.Camera.Record.Strings.GetValueOrDefault(SeatRecordKey);
            s.Check("DS3 death in an active session: A's character, fighting, is killed by the engine's kill; its fight ends attacker-down and commits; seat A becomes deceased at that revision; B is told",
                spawned.Status == "Done" && npc > 0 && admittedAttack?.Kind == PlayWire.AdmittedKind && engaged is not null && killedA.Status == "Done" && finalAttack?.Status == "Accepted"
                    && CoopScene.Str(ended, "outcome") == "attacker-down" && died is not null && deceased is not null && L(deceased.Value, "revision") == deathRevision
                    && deathCommit is { } dc && (CoopScene.BodyIn(dc, nA) ?? "").StartsWith('D') && seatMsgB.Length > 0 && SeatOf(stB, "A") is { Character: "Deceased" } sa && sa.Revision == deathRevision
                    && record3 is not null && record3.Contains($"\"person\":{nA}") && record3.Contains($"\"revision\":{deathRevision}"),
                $"NPC {npc} spawned; first hit with A at tick {(engaged is { } e1 ? CoopScene.Tick(e1) : -1)}; kill {killedA.Status}; A's attack {finalAttack?.Status} ({CoopScene.Str(ended, "outcome")}) at revision {deathRevision}; "
                    + $"committed body of A {DeceasedText(deathCommit is { } d2 ? CoopScene.BodyIn(d2, nA) : null)}; B saw {seatMsgB.Length} seat message(s), seats {Seats(stB)}; seat record {record3}");

            // ---- DS4: every order from the characterless seat is refused, nothing runs; no implicit ownership transfer ----
            var before4 = s.Paths.Evidence(name);
            state = a.State();
            var corpse = Find(state, nA) ?? preDeath;   // its body still lies in this execution's world
            var item = corpse?.Items?.FirstOrDefault();
            var refusals = new List<(string What, string Status)>();
            if (corpse is not null)
            {
                refusals.Add(("move", a.Ask(MoveOf(a, state, corpse, Directions[1], 150)).Status));
                refusals.Add(("attack", a.Ask(CoopScene.Act(a, state, "attack", Guid.NewGuid(), opponent: scene.P(npc))).Status));
                refusals.Add(("treat", a.Ask(CoopScene.Act(a, state, "treat", Guid.NewGuid(), opponent: scene.P(nB))).Status));
                if (item is not null) refusals.Add(("equip", a.Ask(CoopScene.Act(a, state, "equip", Guid.NewGuid(), item: CoopScene.Cell(item))).Status));
                if (item is not null) refusals.Add(("give", a.Ask(CoopScene.Act(a, state, "give", Guid.NewGuid(), recipient: scene.P(nB), item: CoopScene.Cell(item, 1))).Status));
            }
            // A forged binding: seat A's person with B's body and the current execution.
            var forged = Find(state, nB) is { } bodyB ? a.Ask(MoveOf(a, state, bodyB, Directions[0], 150, bodyB.Binding with { Person = corpse?.Person ?? scene.P(nA) })).Status : "no B";
            var lootCorpse = b.Ask(CoopScene.Act(b, state, "loot", Guid.NewGuid(), opponent: scene.P(nA)));
            var after4 = s.Paths.Evidence(name);
            bool noneAdmitted = !host.Logged("admitted").Any(l => CoopScene.Tick(l) > (died is { } dd ? CoopScene.Tick(dd) : long.MaxValue) && CoopScene.Str(l, "seat") == "A");
            s.Check("DS4 the characterless seat's orders (move, attack, first aid, equip, give, a forged binding) are all refused Deceased; B cannot loot A's body; nothing admitted, revision and receipts unchanged",
                refusals.Count >= 3 && refusals.All(r => r.Status == "Deceased") && forged == "Deceased" && lootCorpse.Status == "NotOwner" && noneAdmitted
                    && after4.Revision == before4.Revision && after4.Receipts == before4.Receipts,
                $"{string.Join(", ", refusals.Select(r => r.What + " " + r.Status))}; forged binding {forged}; B's loot of A's body {lootCorpse.Status} ({lootCorpse.Detail}); revision {after4.Revision}, {after4.Receipts} receipts unchanged");

            // ---- DS5: the surviving player plays on; the deceased seat reconnects and watches ----
            var walkB3 = Walk(b, nB, 200);
            int leftBefore = host.Logged("player-left").Length;
            a.Dispose();
            // The seat is free once the host has seen the connection end (an occupied seat is never taken over).
            CoopScene.Await(() => host.Logged("player-left"), _ => host.Logged("player-left").Length > leftBefore, 15);
            a = new Control(host.Port);
            var helloA5 = a.Hello(s.Instance.Invite, "A");
            var joined5 = host.Logged("player-joined").LastOrDefault(l => l.GetProperty("session").GetProperty("player").GetString() == "A");
            s.Check("DS5 seat B plays on (its walk commits); seat A reconnects without a character: its session and the state say deceased",
                walkB3.Final?.Status == "Accepted" && helloA5.Status == "Current" && helloA5.Session?.Character == "Deceased" && helloA5.State is { } h5 && SeatOf(h5, "A")?.Character == "Deceased"
                    && CoopScene.Str(joined5, "character") == "Deceased",
                $"B's walk {walkB3.Final?.Status} at revision {walkB3.Final?.State?.Revision}; A rejoined: {helloA5.Status}, session character {helloA5.Session?.Character}, seats {Seats(helloA5.State)}");

            // ---- DS5b: the engine's corpse rule removes A's body (test control `decay`: the rule's own three calls, at once instead of after 12 game
            // hours); the next save leaves A's record out, as the original game does; the committed seat record still holds the death ----
            var decayed = scene.Command("decay", nA);
            var bodyGone = CoopScene.Await(() => host.Logged("seat-body-gone"), l => CoopScene.Str(l, "seat") == "A", 10);
            var walkB3b = Walk(b, nB, 200);
            var (container5b, _) = s.Paths.Read(name);
            int savedA5b = container5b.Save.Characters.Count(c => QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person))?.Number == nA);
            var record5b = container5b.Save.Camera.Record.Strings.GetValueOrDefault(SeatRecordKey);
            s.Check("DS5b the engine's corpse rule removes A's body; B's next commit saves no record of A (the original's rule); the committed seat record still holds A's death",
                decayed.Status == "Done" && bodyGone is not null && walkB3b.Final?.Status == "Accepted" && savedA5b == 0
                    && record5b is not null && record5b.Contains($"\"person\":{nA}") && record5b.Contains($"\"revision\":{deathRevision}"),
                $"decay {decayed.Status} ({decayed.Detail}); seat-body-gone at tick {(bodyGone is { } bg ? CoopScene.Tick(bg) : -1)}; B's walk {walkB3b.Final?.Status} at revision {walkB3b.Final?.State?.Revision}; "
                    + $"records of A in the committed save {savedA5b}; seat record {record5b}");

            // ---- DS6: host restart with one deceased seat ----
            var lastB = walkB3b.Request ?? walkB3.Request; var lastBTarget = lastB?.Target;
            ulong nextBefore = ulong.Parse(s.Paths.Read(name).Container.Save.Camera.Record.Strings[QualificationIdentityFields.Next]);
            var staleA = (Find(a.State(), nA) ?? preDeath)?.Binding;
            a.Dispose(); b.Dispose(); a = null; b = null;
            s.Stop(host); host.Dispose();
            host = CoopScene.StartHost(s, name);
            scene = new CoopScene(s, host);   // the new host process: its log answers the test commands
            var loaded2 = host.Wait("world-loaded", 300); var listening2 = host.Wait("listening", 120);
            var atLoad = CoopScene.Await(() => host.Logged("seat-deceased-at-load"), l => CoopScene.Str(l, "seat") == "A", 5);
            a = new Control(host.Port); b = new Control(host.Port);
            var hA2 = a.Hello(s.Instance.Invite, "A"); var hB2 = b.Hello(s.Instance.InviteB, "B"); var st2 = hB2.State!;
            var staleAnswer = staleA is null ? "no binding" : a.Ask(new Request(Wire.Version, "move", Guid.NewGuid(), Guid.NewGuid(), staleA, new(0, 0, 0), Session: a.Session!.Id, Revision: st2.Revision)).Status;
            var dup = lastB is null ? null : b.Ask(b.Move(st2, lastB.Operation, lastBTarget!));
            var walkB4 = Walk(b, nB, 200);
            s.Check("DS6 restart with one deceased seat whose body has gone: the world loads; seat A deceased from the committed seat record, B live; A joins and watches; B's committed order is a Duplicate and B plays on; A's old binding is refused",
                loaded2 is not null && listening2 is not null && atLoad is not null && CoopScene.Str(atLoad.Value, "evidence").Contains("committed seat record") && hA2.Session?.Character == "Deceased" && SeatOf(st2, "A") is { Character: "Deceased" } s2 && s2.Revision == deathRevision
                    && SeatOf(st2, "B")?.Character == "Live" && Find(st2, nA) is null && dup?.Status == "Duplicate" && walkB4.Final?.Status == "Accepted" && staleAnswer == "Deceased",
                loaded2 is { } l2 ? $"revision {L(l2, "revision")}: {CoopScene.Str(atLoad ?? default, "evidence")}; seats {Seats(st2)}; A's session {hA2.Session?.Character}; A's body in the state: {Find(st2, nA) is not null}; "
                    + $"B's last order again {dup?.Status}; B's walk {walkB4.Final?.Status}; A's binding from before the restart {staleAnswer}" : host.Errors);

            // ---- DS7: nothing is made, revived or handed over; the death and the identity are kept ----
            var (container7, _) = s.Paths.Read(name);
            var savedA = container7.Save.Characters.Where(c => QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(QualificationIdentityFields.Person))?.Number == nA).ToArray();
            var record7 = container7.Save.Camera.Record.Strings.GetValueOrDefault(SeatRecordKey);
            ulong nextAfter = ulong.Parse(container7.Save.Camera.Record.Strings[QualificationIdentityFields.Next]);
            int players2 = loaded2 is { } lp ? (int)L(lp, "playerCharacters") : -1;
            s.Check("DS7 after the restart and B's commit: no record of A is made up (none saved since its body went; never more than one), the seat record still holds the death at its revision; one player character in the world; no new person issued for the seat",
                savedA.Length <= 1 && (savedA.Length == 1 || (record7 ?? "").Contains($"\"person\":{nA}")) && record7 is not null && record7.Contains($"\"revision\":{deathRevision}")
                    && players2 == 1 && nextAfter >= nextBefore && host.Logged("world-loaded").Last().GetProperty("seatStates").GetRawText().Contains("Deceased"),
                $"A saved {savedA.Length} time(s){(savedA.Length == 1 ? $" in platoon '{savedA[0].Platoon.Name}' as {savedA[0].Name}" : "")}; seat record {record7}; player characters at the load {players2}; "
                    + $"person allocator {nextBefore} before, {nextAfter} after (it never goes back; A's number is not issued again)");

            // ---- DS8: seat B's character is killed in its own fight too; the world restarts with every seat characterless ----
            state = b.State();
            var arena8 = CoopScene.At(Find(state, nB)!) + new Vector3(0, 0, 350);
            long spawn8 = scene.HostTick();
            var spawned8 = scene.Command("spawn", at: arena8, record: "Dust Bandit");
            var made8 = scene.Created(arena8, spawn8);
            ulong npc8 = made8 is { } m8 ? CoopScene.U(m8, "person") : 0;
            Thread.Sleep(1000);
            state = b.State();
            var attackB = CoopScene.Act(b, state, "attack", Guid.NewGuid(), opponent: scene.P(npc8));
            b.Send(attackB); b.Next(attackB.RequestId, 20);
            long fight8 = scene.HostTick();
            CoopScene.Await(() => host.Logged("combat-hit"), l => CoopScene.Tick(l) >= fight8 && (CoopScene.U(l, "attacker") == nB || CoopScene.U(l, "victim") == nB), 40);
            var killedB = scene.Command("kill", nB);
            var finalB = b.Final(attackB.RequestId, 120);
            var deceasedB = CoopScene.Await(() => host.Logged("seat-deceased"), l => CoopScene.Str(l, "seat") == "B", 10);
            a.Dispose(); b.Dispose(); a = null; b = null;
            s.Stop(host); host.Dispose();
            host = CoopScene.StartHost(s, name);
            scene = new CoopScene(s, host);   // the new host process: its log answers the test commands
            var loaded3 = host.Wait("world-loaded", 300); var listening3 = host.Wait("listening", 120);
            a = new Control(host.Port); b = new Control(host.Port);
            var hA3 = a.Hello(s.Instance.Invite, "A"); var hB3 = b.Hello(s.Instance.InviteB, "B"); var st3 = hB3.State!;
            var windows3 = Stopwatch.StartNew(); long t0 = scene.HostTick();
            while (windows3.Elapsed.TotalSeconds < 25 && scene.HostTick() < t0 + 600) Thread.Sleep(500);
            long t1 = scene.HostTick();
            var bindingB = new Binding(scene.P(nB), st3.Execution, 0, 0, 0);
            var refusedB3 = b.Ask(new Request(Wire.Version, "move", Guid.NewGuid(), Guid.NewGuid(), bindingB, new(0, 0, 0), Session: b.Session!.Id, Revision: st3.Revision)).Status;
            var refusedA3 = a.Ask(new Request(Wire.Version, "attack", Guid.NewGuid(), Guid.NewGuid(), new Binding(scene.P(nA), st3.Execution, 0, 0, 0), Session: a.Session!.Id, Revision: st3.Revision,
                Opponent: scene.P(npc8))).Status;
            s.Check("DS8 restart with every seat characterless: B's character is killed in its fight and commits as a death; the world loads with no player character; both seats join and watch; the world advances; every order refused",
                spawned8.Status == "Done" && killedB.Status == "Done" && finalB?.Status == "Accepted" && deceasedB is not null && loaded3 is not null && listening3 is not null
                    && (int)L(loaded3.Value, "playerCharacters") == 0 && hA3.Session?.Character == "Deceased" && hB3.Session?.Character == "Deceased"
                    && SeatOf(st3, "A")?.Character == "Deceased" && SeatOf(st3, "B")?.Character == "Deceased" && st3.People.Length == 0 && t1 >= t0 + 300
                    && refusedA3 == "Deceased" && refusedB3 == "Deceased",
                loaded3 is { } l3 ? $"B's attack {finalB?.Status} at revision {finalB?.Receipt?.Revision}; load: revision {L(l3, "revision")}, player characters {L(l3, "playerCharacters")}, seats {Seats(st3)}; "
                    + $"sessions A {hA3.Session?.Character}, B {hB3.Session?.Character}; players in the state {st3.People.Length}; host ticks {t0} -> {t1}; orders: A {refusedA3}, B {refusedB3}" : host.Errors);

            // ---- DS9: a seat binding that contradicts the committed seat record (the seats' persons swapped) is refused; nothing durable changes ----
            a.Dispose(); b.Dispose(); a = null; b = null;
            s.Stop(host); host.Dispose();
            var before9 = s.Paths.Evidence(name);
            File.WriteAllText(manifest, WithSeats(nB, nA));
            string? swapped = Refusal(s, name, "swapped");
            File.WriteAllText(manifest, original);
            var after9 = s.Paths.Evidence(name);
            host = CoopScene.StartHost(s, name);
            scene = new CoopScene(s, host);   // the new host process: its log answers the test commands
            var again9 = host.Wait("listening", 240);
            s.Check("DS9 the seats' persons swapped in the instance (a corrupted binding or an attempted transfer) are refused against the committed seat record; the true binding loads again",
                swapped is not null && swapped.Contains("QualificationRecoveryRequired") && after9.Revision == before9.Revision && after9.Digest == before9.Digest && again9 is not null,
                $"swapped: refused ({Reason(swapped)}); revision {after9.Revision}, digest {after9.Digest[..12]} unchanged; the original instance listens again: {again9 is not null}");

            // ---- DS10: safety over the scenario ----
            static string Shared(string file) { using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var r = new StreamReader(f); return r.ReadToEnd(); }
            string text = string.Join("\n", Directory.GetFiles(s.OutDir, name + "-host.log").Select(Shared));
            bool fenced = text.Contains("Host fenced") || text.Contains("\"kind\":\"operation-not-committed\"");
            int missingSeat = text.Split('\n').Count(t => t.Contains("\"kind\":\"seat-character-missing\""));
            s.Check("DS10 no failed commit, no fenced host, no seat character missing without a death", !fenced && missingSeat == 0, $"failed commits or fences: {fenced}; unexplained seat absences: {missingSeat}");
            s.Measures["c11a3.ds.deathRevision"] = deathRevision;
        }
        finally
        {
            File.WriteAllText(manifest, original);
            a?.Dispose(); b?.Dispose();
            if (!host.Exited) s.Stop(host);
            host.Dispose();
        }
    }

    static string DeceasedText(string? body) => body is null ? "none" : body.Length > 0 && body[0] == 'D' ? "dead (" + CoopWorld.Short(body)[..Math.Min(20, body.Length)] + ")"
        : body.Length > 1 && body[1] == 'U' ? "unconscious (" + CoopWorld.Short(body)[..Math.Min(20, body.Length)] + ")" : "alive";
}

static class GraphicalDeceasedSeat
{
    static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();

    /// <summary>A walk through the client's own order command, from its character, in the first of four directions the host accepts.</summary>
    static JsonElement? Walk(Player p, ulong person)
    {
        JsonElement? last = null;
        foreach (var (dx, dz) in new[] { (-150f, 0f), (0f, 150f), (150f, 0f), (0f, -150f) })
        {
            p.Game.WaitLog("applied", 30);
            var at = Pos(p.Own());
            int before = p.Results();
            var op = p.Order(p.Body(person) ?? "--none", at.X + dx, at.Z + dz);
            last = op is null ? null : p.Result(before, 90);
            if (last is { } r && CoopScene.Str(r, "status") == "Accepted") return last;
        }
        return last;
    }

    public static void Run(Suite s)
    {
        string name = s.Clone("gds");
        var host = CoopScene.StartHost(s, name);
        var shots = new List<string>();
        Player? A = null, B = null;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("GDS0 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            ulong nA = Seating.NumberA, nB = Seating.NumberB;
            void Shot(Player p, string file) { string path = Path.Combine(s.OutDir, file + ".png"); shots.Add(path); p.Game.Send("screenshot " + path, 20); }
            void Camera(Player p, Vector3 at) => p.Game.Send($"camera set --pos {I(at.X)} {I(at.Z)} --zoom 140", 5);
            A = Boot(s, "clientD-A", host.Port, "A", out var bootA)!; B = Boot(s, "clientD-B", host.Port, "B", out var bootB)!;
            if (bootA is null || bootB is null) { s.Check("GDS1 two clients", false, $"boot {bootA}/{bootB}"); return; }
            A.Game.WaitLog("applied", 60); B.Game.WaitLog("applied", 60);
            var where = Pos(A.Own());

            // ---- GDS1: seat A's character dies (the engine's kill); B commits a walk; both clients show it; A forwards nothing ----
            var killed = scene.Command("kill", nA);
            var deadOnA = A.Game.WaitLog("seat", 20, l => l.GetProperty("character").GetString() is "Dead" or "Deceased");
            var deadOnB = B.Game.WaitLog("seat-other", 20, l => l.GetProperty("character").GetString() is "Dead" or "Deceased");
            var resultB = Walk(B, nB);
            var deceasedOnA = A.Game.WaitLog("seat", 20, l => l.GetProperty("character").GetString() == "Deceased");
            Camera(A, where); Camera(B, where); Thread.Sleep(1500); Shot(A, "gds-1-dead-A"); Shot(B, "gds-1-dead-B");
            int forwardedA = A.Game.Log("forwarded").Length, blockedA = A.Game.Log("order-characterless").Length;
            // With its dead body, or nothing, selected the game's own interface gives no order at all (runs 20261125-062552, -063627). With the other
            // player's living character selected it sends a move, which must reach the module and stop there (characterless, before "not own").
            A.Game.Send("select " + (A.Body(nB) ?? "--none")); Thread.Sleep(300);
            A.Game.Send($"order move {I(where.X + 150)} {I(where.Z)}", 10); Thread.Sleep(1500);
            bool noticeA = A.Game.Log("notice").Any(n => n.GetProperty("text").GetString()!is { } t && (t.Contains("dead", StringComparison.OrdinalIgnoreCase) || t.Contains("died", StringComparison.OrdinalIgnoreCase)));
            s.Check("GDS1 seat A's character dies: client A says its character is dead (then committed) and forwards no order; client B is told and its walk commits",
                killed.Status == "Done" && deadOnA is not null && deadOnB is not null && resultB is { } rb && CoopScene.Str(rb, "status") == "Accepted" && deceasedOnA is not null
                    && A.Game.Log("forwarded").Length == forwardedA && A.Game.Log("order-characterless").Length > blockedA && noticeA,
                $"kill {killed.Status}; A's seat line {deadOnA?.GetProperty("character")} then {deceasedOnA?.GetProperty("character")}; B told {deadOnB?.GetProperty("character")}; B's walk {(resultB is { } r2 ? CoopScene.Str(r2, "status") : "no answer")}; "
                    + $"A's order: forwarded {A.Game.Log("forwarded").Length - forwardedA}, blocked {A.Game.Log("order-characterless").Length - blockedA}; notice shown {noticeA}; screenshots gds-1-dead-A/B");

            // ---- GDS2: after a host restart client A joins as a characterless seat and watches; client B plays on ----
            A.Game.Quit(); A.Game.Dispose(); B.Game.Quit(); B.Game.Dispose(); A = null; B = null;
            s.Stop(host); host.Dispose();
            host = CoopScene.StartHost(s, name);
            if (host.Wait("listening", 240) is null) { s.Check("GDS2 restart", false, host.Errors); return; }
            scene = new CoopScene(s, host);
            A = Boot(s, "clientD-A2", host.Port, "A", out var bootA2)!; B = Boot(s, "clientD-B2", host.Port, "B", out var bootB2)!;
            var joinedA = A.Game.Log("joined").LastOrDefault();
            var seatA = A.Game.WaitLog("seat", 10, l => l.GetProperty("character").GetString() == "Deceased");
            Thread.Sleep(3000);
            int forwarded2 = A.Game.Log("forwarded").Length, blocked2 = A.Game.Log("order-characterless").Length;
            A.Game.Send($"order move {I(where.X + 150)} {I(where.Z)}", 10); Thread.Sleep(1500);
            var resultB2 = Walk(B, nB);
            var bAt = Pos(B.Own());
            var spectator = A.Game.WaitLog("spectator-camera", 10);
            Camera(A, bAt); Thread.Sleep(1500); Shot(A, "gds-2-watching-A"); Shot(B, "gds-2-playing-B");
            bool cleanA = Clean(A, out string ta, host), cleanB = Clean(B, out string tb, host);
            s.Check("GDS2 after a host restart client A joins without a character (joined as deceased, notice, nothing forwarded), watches live frames; client B's walk commits; no authority violation, nothing halted",
                bootA2 is not null && bootB2 is not null && Has(joinedA) && CoopScene.Str(joinedA, "character") == "Deceased" && seatA is not null
                    && A.Game.Log("forwarded").Length == forwarded2 && A.Game.Log("order-characterless").Length > blocked2
                    && resultB2 is { } r3 && CoopScene.Str(r3, "status") == "Accepted" && cleanA && cleanB && !A.Game.Log("halted").Any() && !B.Game.Log("halted").Any()
                    && A.Game.Log("replica").Length > 0 && spectator is not null,
                $"client A joined as {CoopScene.Str(joinedA, "character")} after {bootA2:0} s; its camera put once on B's character ({(spectator is { } sp ? $"person {sp.GetProperty("person")}" : "never")}); order blocked {A.Game.Log("order-characterless").Length - blocked2}, forwarded {A.Game.Log("forwarded").Length - forwarded2}; "
                    + $"B's walk {(resultB2 is { } r4 ? CoopScene.Str(r4, "status") : "no answer")}; {ta}; {tb}; screenshots gds-2-watching-A, gds-2-playing-B");
            s.Check("GDS3 screenshots written", shots.All(f => File.Exists(f) && new FileInfo(f).Length > 100_000), $"{shots.Count} screenshots");
            s.Measures["c11a3.gds.screenshots"] = shots;
        }
        finally
        {
            A?.Game.Dispose(); B?.Game.Dispose();
            if (!host.Exited) s.Stop(host);
            host.Dispose();
        }
    }
}

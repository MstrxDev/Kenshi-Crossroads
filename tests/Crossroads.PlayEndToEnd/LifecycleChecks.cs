// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later.
// The lifecycle wire and the replica's reconciliation rules, without a game or a Kenshi world (docs/c11-npc-lifecycle.md). The same classes
// (src/Crossroads.Replica/Shared: PlayWire.cs, LifecycleReconciler.cs, ReplicaLineage.cs) are compiled into the host, the headless replica and the
// Meitou client. A replica's world is stood in for by a list of bodies to which each plan is applied as the engine glue would apply it.
using System.Numerics;
using Crossroads.Play;

namespace Crossroads.Play.Tests;

static class LifecycleChecks
{
    static readonly Guid World = Guid.NewGuid();

    static FramePerson P(ulong n, float x, byte life = Lifecycle.Alive) => new(n, new(x, 0, 0), 0, Vector3.Zero, new(x, 0), 0, 0, life);
    static PlayFrame F(Guid e, long tick, FramePerson[] people, LifeEvent[]? events = null, float radius = 40000) =>
        new(World, e, 0, tick, 1, people, radius, [Vector3.Zero], events ?? []);
    static PersonDescription D(Guid e, ulong n, long tick = 1, byte life = Lifecycle.Alive) => new(e, tick, n, 1000, 7, 3, life, "squad-7", [1, 2, 3]);

    /// <summary>A stand-in for a replica world: the plan carried out as ReplicaBodies would carry it out.</summary>
    sealed class Bodies
    {
        public readonly List<ReplicaBody> List = [];
        int nextSlot;
        public int Made, Killed, Removed;
        public ReplicaBody Add(ulong n, float x, bool dead = false, bool player = false) { var b = new ReplicaBody(n, nextSlot++, 0, new(x, 0, 0), dead, player); List.Add(b); return b; }
        public void Carry(LifecyclePlan plan, LifecycleReconciler r)
        {
            foreach (var (b, _) in plan.Remove) if (List.Remove(b)) Removed++;
            foreach (var (b, _) in plan.Kill) { int i = List.IndexOf(b); if (i >= 0) { List[i] = b with { Dead = true }; Killed++; } }
            foreach (var (d, p, _) in plan.Make) { r.Used(d.Number); Add(d.Number, p.Position.X, p.Life == Lifecycle.Dead || d.Life == Lifecycle.Dead); Made++; }
        }
        public void Move(PlayFrame f)
        {
            for (int i = 0; i < List.Count; i++)
                if (!List[i].Dead && f.People.FirstOrDefault(p => p.Number == List[i].Number) is { Number: > 0 } p) List[i] = List[i] with { At = p.Position };
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        Guid e1 = Guid.NewGuid(), e2 = Guid.NewGuid();

        // ---- LC1: the wire ----
        var frame = new PlayFrame(World, e1, 3, 77, 12.5, [P(9, 5), P(10, 6, Lifecycle.Dead)], 40000, [new(1, 2, 3), new(-4, 5, -6)], [new(4, 10, Lifecycle.Died, 70), new(5, 11, Lifecycle.Created, 71)]);
        var back = PlayFrame.Decode(frame.Encode());
        byte[] two = frame.Encode(); two[0] = (byte)'C'; two[1] = (byte)'R'; two[2] = (byte)'F'; two[3] = (byte)'2';
        bool twoRefused = Throws(() => PlayFrame.Decode(two));
        byte[] badLife = frame.Encode(); badLife[4 + 16 + 16 + 8 + 8 + 8 + 4 + 4 + 24 + 4 + 46] = 7;
        bool badLifeRefused = Throws(() => PlayFrame.Decode(badLife));
        var request = DescribeRequest.Decode(new DescribeRequest([4, 5, 6]).Encode());
        bool tooMany = Throws(() => new DescribeRequest([.. Enumerable.Range(1, PlayWire.MaxDescribe + 1).Select(i => (ulong)i)]).Encode());
        var described = new PersonDescription(e1, 90, 42, 100, 7, 3, Lifecycle.Dead, "Hub_12", [9, 8, 7, 6]);
        var dBack = PersonDescription.Decode(described.Encode());
        bool overWatermark = Throws(() => PersonDescription.Decode((described with { Number = 100 }).Encode()));
        check("LC1 frame format 3, describe request and person description round-trip", back.People.SequenceEqual(frame.People) && back.Centres.SequenceEqual(frame.Centres) && back.Radius == 40000
            && back.Events.SequenceEqual(frame.Events) && back.Tick == 77 && twoRefused && badLifeRefused && request.Numbers.SequenceEqual(new ulong[] { 4, 5, 6 }) && tooMany
            && dBack with { Platoon = [] } == described with { Platoon = [] } && dBack.Platoon.SequenceEqual(described.Platoon) && overWatermark,
            "life states, interest and events survive; a format 2 frame, a life state out of range, an oversized request and a person at or past the host's allocator are refused");

        // ---- LC2: creation, asked for until described; a description of another execution is refused ----
        var r = new LifecycleReconciler(); r.Reset(e1); var w = new Bodies();
        var created = new LifeEvent(1, 50, Lifecycle.Created, 10);
        var p1 = r.Decide(F(e1, 10, [P(50, 100)], [created]), w.List, 0);
        var p2 = r.Decide(F(e1, 11, [P(50, 100)], [created]), w.List, 0.5);
        var p3 = r.Decide(F(e1, 70, [P(50, 100)], [created]), w.List, 2.1);
        bool foreign = r.Offer(D(e2, 50), 2.2);
        bool own = r.Offer(D(e1, 50), 2.3);
        var p4 = r.Decide(F(e1, 71, [P(50, 120)], [created]), w.List, 2.4); w.Carry(p4, r);
        var p5 = r.Decide(F(e1, 72, [P(50, 121)], [created]), w.List, 2.5);
        check("LC2 a person the frame lists gets a body only from the host's description", p1.Ask is [[50]] && p2.Ask.Count == 0 && p3.Ask is [[50]] && !foreign && own
            && p4.Make is [{ Cause: "created", Person.Position.X: 120 }] && w.List is [{ Number: 50 }] && p5.Empty && r.EventsSeen == 1,
            "asked once, asked again after 2 s while still missing; another execution's description refused; made at the newest frame's place, cause 'created'; then nothing more to do; the repeated event counted once");

        // ---- LC3: death is shown on the existing body; nothing is brought back ----
        r = new(); r.Reset(e1); w = new(); var alive = w.Add(60, 0); var corpse = w.Add(61, 10, dead: true);
        var k1 = r.Decide(F(e1, 1, [P(60, 0, Lifecycle.Dead), P(61, 10, Lifecycle.Dead)], [new(1, 60, Lifecycle.Died, 1)]), w.List, 0); w.Carry(k1, r);
        var k2 = r.Decide(F(e1, 2, [P(60, 0, Lifecycle.Dead), P(61, 10, Lifecycle.Alive)]), w.List, 0.1);
        check("LC3 a death kills the existing body; a corpse is never revived", k1.Kill is [{ Body.Number: 60 }] && k1.Make.Count == 0 && k1.Remove.Count == 0 && w.List.All(b => b.Dead)
            && k2.Kill.Count == 0 && k2.Conflicts is [{ } revive] && revive.Contains("alive on the host and dead here") && w.Killed == 1 && w.List.Count == 2,
            "one kill for person 60, none for the corpse already down; an alive state for a corpse is reported as a conflict and changes nothing");

        // ---- LC4: absent inside the interest is removed; leaving the interest is not ----
        r = new(); r.Reset(e1); w = new();
        w.Add(70, 1000); w.Add(71, 1100); w.Add(72, 39000); w.Add(73, 45000); var seat = w.Add(74, 500, player: true);
        var events = new[] { new LifeEvent(1, 70, Lifecycle.Stored, 5), new LifeEvent(2, 71, Lifecycle.Removed, 5) };
        var q = r.Decide(F(e1, 5, [], events), w.List, 0); w.Carry(q, r);
        check("LC4 a body the frame no longer lists is removed only well inside the interest", q.Remove.Select(x => (x.Body.Number, x.Cause)).SequenceEqual(new[] { (70UL, "stored"), (71UL, "removed") })
            && q.Outside == 2 && w.List.Select(b => b.Number).Order().SequenceEqual(new ulong[] { 72, 73, 74 }) && q.Kill.Count == 0
            && q.Conflicts is [{ } seatConflict] && seatConflict.Contains("seat character 74"),
            "stored and removed persons inside the interest lose their bodies; one 1000 units from the edge and one outside keep theirs untouched (neither dead nor removed); the absent seat character is a conflict, not removed");

        // ---- LC5: one body per person ----
        r = new(); r.Reset(e1); w = new(); w.Add(80, 0); w.Add(80, 5);
        var dup = r.Decide(F(e1, 1, [P(80, 0)]), w.List, 0); w.Carry(dup, r);
        check("LC5 a second body for a person is removed and reported", dup.Remove is [{ Cause: "duplicate", Body.Slot: 1 }] && dup.Conflicts.Count == 1 && w.List is [{ Number: 80, Slot: 0 }],
            "the lower slot is kept");

        // ---- LC6: causes ----
        r = new(); r.Reset(e1); w = new();
        r.Decide(F(e1, 1, [P(90, 0), P(91, 1), P(92, 2)], [new(3, 90, Lifecycle.Returned, 1), new(4, 91, Lifecycle.Created, 1)]), w.List, 0);
        foreach (ulong n in new ulong[] { 90, 91, 92 }) r.Offer(D(e1, n), 0.1);
        bool stale = r.Offer(D(e1, 92, tick: 0), 0.2);
        var c6 = r.Decide(F(e1, 2, [P(90, 0), P(91, 1), P(92, 2)]), w.List, 0.3); w.Carry(c6, r);
        check("LC6 each body is made with the host's cause, and only once", c6.Make.Select(m => (m.Description.Number, m.Cause)).SequenceEqual(new[] { (90UL, "returned"), (91UL, "created"), (92UL, "seen") })
            && !stale && r.Decide(F(e1, 3, [P(90, 0), P(91, 1), P(92, 2)]), w.List, 0.4).Empty,
            "returned, created, and 'seen' for a person already in the host's world before this replica saw it; an older description of the same person refused");

        // ---- LC7: at most MakesPerFrame bodies per frame; the rest follow ----
        r = new(); r.Reset(e1); w = new();
        var crowd = Enumerable.Range(1, 30).Select(i => P((ulong)(200 + i), i)).ToArray();
        r.Decide(F(e1, 1, crowd), w.List, 0);
        foreach (var p in crowd) r.Offer(D(e1, p.Number), 0.1);
        var m1 = r.Decide(F(e1, 2, crowd), w.List, 0.2); w.Carry(m1, r);
        var m2 = r.Decide(F(e1, 3, crowd), w.List, 0.3); w.Carry(m2, r);
        var m3 = r.Decide(F(e1, 4, crowd), w.List, 0.4); w.Carry(m3, r);
        check("LC7 a crowd is made a few bodies per frame", m1.Make.Count == LifecycleReconciler.MakesPerFrame && m2.Make.Count == LifecycleReconciler.MakesPerFrame && m3.Make.Count == 30 - 2 * LifecycleReconciler.MakesPerFrame
            && w.List.Count == 30 && m1.Ask.Count == 0, $"{LifecycleReconciler.MakesPerFrame} per frame; all 30 made by the third frame, none asked twice");

        // ---- LC8: a host timeline under dropped, repeated, delayed and out-of-order frames and lost descriptions converges ----
        var (ok, detail) = Timeline(e1);
        check("LC8 dropped, repeated, delayed and out-of-order frames and lost descriptions only delay the right roster", ok, detail);

        // ---- LC9: a resync forgets the old execution ----
        r = new(); r.Reset(e1); w = new();
        r.Decide(F(e1, 1, [P(300, 0)]), w.List, 0); r.Offer(D(e1, 300), 0.1);
        r.Reset(e2);
        var after = r.Decide(F(e2, 1, [P(300, 0)]), w.List, 0.2);
        bool oldRefused = !r.Offer(D(e1, 300), 0.3);
        var wrong = r.Decide(F(e1, 2, [P(300, 0)]), w.List, 0.4);
        check("LC9 after a resync nothing of the old execution is used", after.Make.Count == 0 && after.Ask is [[300]] && oldRefused && wrong.Conflicts.Count == 1 && wrong.Make.Count == 0 && wrong.Remove.Count == 0,
            "the cached description dropped, the person asked for again; a late description and a frame of the old execution refused");
    }

    static bool Throws(Action a) { try { a(); return false; } catch (Exception e) when (e is IOException or ArgumentException) { return true; } }

    /// <summary>
    /// 600 host ticks: persons created, returned, stored, killed and removed, some inside and one leaving the interest; frames pass the lineage check
    /// after one in four is dropped, ten are held and delivered late, and old and repeated ones are injected; every person's first description is lost.
    /// </summary>
    static (bool Ok, string Detail) Timeline(Guid e)
    {
        var lineage = new ReplicaLineage(World, e, 0, []);
        var r = new LifecycleReconciler(); r.Reset(e); var w = new Bodies();
        var host = new Dictionary<ulong, (float X, bool Dead)> { [1] = (100, false), [2] = (200, false), [3] = (300, false), [9] = (500, false) };
        var events = new List<LifeEvent>(); long seq = 0;
        w.Add(1, 100); w.Add(2, 200); w.Add(9, 500, player: true);   // the checkpoint's bodies; 3 is not yet held here
        var delayed = new List<PlayFrame>(); var answered = new HashSet<ulong>();
        int refused = 0, revived = 0, wrongRemovals = 0, lostDescriptions = 0, everDuplicate = 0;
        PlayFrame? last = null;
        for (long t = 1; t <= 600; t++)
        {
            void Event(ulong n, byte kind) => events.Add(new(++seq, n, kind, t));
            if (t == 50) { host[4] = (150, false); Event(4, Lifecycle.Created); }
            if (t == 120) { host.Remove(2); Event(2, Lifecycle.Stored); }
            if (t == 200) { host[2] = (210, false); Event(2, Lifecycle.Returned); }
            if (t == 260) { host[1] = (host[1].X, true); Event(1, Lifecycle.Died); }
            if (t == 330) { host.Remove(1); Event(1, Lifecycle.Removed); }
            if (t > 380) host[3] = (300 + (t - 380) * 200, false);   // 3 walks out of the interest (radius 40000) at 200 units a tick, far faster than anyone runs
            if (t == 450) { host[5] = (160, true); Event(5, Lifecycle.Created); }  // created and already dead by the time a frame names it
            var people = host.Where(p => Math.Abs(p.Value.X) <= 40000).Select(p => P(p.Key, p.Value.X, p.Value.Dead ? Lifecycle.Dead : Lifecycle.Alive)).ToArray();
            var frame = F(e, t, people, [.. events.Where(x => x.Tick >= t - 150)]);
            var deliver = new List<PlayFrame>();
            if (t % 4 == 1) { }                                         // dropped
            else if (t % 90 < 10) delayed.Add(frame);                   // held back
            else { deliver.AddRange(delayed); delayed.Clear(); deliver.Add(frame); }
            if (t % 15 == 0 && last is not null) { deliver.Add(last); deliver.Add(last with { Tick = t - 20 }); }   // repeated and old
            foreach (var f in deliver)
            {
                if (lineage.Admit(f.World, f.Execution, f.Revision, f.Tick) != FrameVerdict.Apply) { refused++; continue; }
                last = f;
                w.Move(f);
                var before = w.List.ToDictionary(b => b.Number, b => b.Dead);
                var plan = r.Decide(f, w.List, t / 30.0);
                foreach (var (b, _) in plan.Remove) if (f.People.Any(p => p.Number == b.Number) || !f.Inside(b.At, LifecycleReconciler.Margin)) wrongRemovals++;
                w.Carry(plan, r);
                revived += w.List.Count(b => !b.Dead && before.TryGetValue(b.Number, out bool wasDead) && wasDead);
                foreach (var chunk in plan.Ask)
                    foreach (ulong n in chunk)
                    {
                        if (answered.Add(n)) { lostDescriptions++; continue; }   // every person's first answer is lost; it is asked for again
                        r.Offer(D(e, n, t, host.TryGetValue(n, out var h) && h.Dead ? Lifecycle.Dead : Lifecycle.Alive), t / 30.0);
                    }
                everDuplicate += w.List.GroupBy(b => b.Number).Count(g => g.Count() > 1);
            }
        }
        // The final roster: inside the interest, exactly the host's persons with their life states; person 3 (outside) kept its body, still alive.
        var expected = host.Where(p => Math.Abs(p.Value.X) <= 40000).ToDictionary(p => p.Key, p => p.Value.Dead);
        var inside = w.List.Where(b => Math.Abs(b.At.X) <= 40000 - LifecycleReconciler.Margin).ToDictionary(b => b.Number, b => b.Dead);
        bool rosterEqual = expected.Count == inside.Count && expected.All(x => inside.TryGetValue(x.Key, out bool d) && d == x.Value);
        bool outsideKept = w.List.Any(b => b.Number == 3 && !b.Dead);
        bool ok = rosterEqual && outsideKept && revived == 0 && wrongRemovals == 0 && everDuplicate == 0 && refused > 0 && lostDescriptions > 0 && w.Made >= 3;
        return (ok, $"final roster inside the interest {string.Join(",", inside.OrderBy(x => x.Key).Select(x => x.Key + (x.Value ? "(dead)" : "")))} = host {string.Join(",", expected.OrderBy(x => x.Key).Select(x => x.Key + (x.Value ? "(dead)" : "")))}; "
            + $"person 3 left the interest and kept its body ({outsideKept}); {refused} frames refused by the lineage, {lostDescriptions} descriptions lost; made {w.Made}, killed {w.Killed}, removed {w.Removed}; "
            + $"{revived} revivals, {wrongRemovals} removals of listed or outside persons, {everDuplicate} duplicate bodies");
    }
}

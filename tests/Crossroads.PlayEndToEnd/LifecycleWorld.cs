// Kenshi: Crossroads C11 NPC lifecycle. GPL-3.0-or-later.
// Lifecycle replication on a real Kenshi world, headless (docs/c11-npc-lifecycle.md):
//   NL   rides on the W walk (Coverage.cs), unchanged: two seats apart, together, apart again, one seat away and back, restart. With NL the host
//        runs with the test-only lifecycle control and the stream faults (skip, burst, stale) for the whole execution, and two headless replicas
//        (HeadlessReplica.cs, one per seat's session) follow it, plus a late one. The W checks are evaluated as in W.
//   NLR  a death after the last commit, then a commit that fails: host and both replicas roll back to the same world (the person alive again).
// Every check reads the host's own lifecycle record (npc-lifecycle) and each replica's evidence (replica-*); none reads the other's state.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;

namespace Crossroads.Play.Tests;

sealed class LifecycleRun : IDisposable
{
    readonly Suite s;
    readonly HostProcess host;
    readonly string name;
    readonly Control a, b;
    readonly List<HostProcess> replicas = [];
    public HostProcess RA = null!, RB = null!;
    HostProcess? late;
    public ulong K1, K3;                         // the person killed and then removed at the start; the one killed before the last commit
    readonly List<string> notes = [];

    public const string Faults = "skip,burst,stale";

    LifecycleRun(Suite s, HostProcess host, string name, Control a, Control b) { this.s = s; this.host = host; this.name = name; this.a = a; this.b = b; }

    public static HostProcess StartHost(Suite s, string name, string? fault = null, bool faults = true) =>
        new(s.Paths, name, s.NextPort(), Path.Combine(s.OutDir, name + "-host.log"), fault, stream: faults ? Faults : null,
            env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1" });

    static HostProcess Replica(Suite s, HostProcess host, string name, Control seat, Guid execution, string tag) =>
        new(s.Paths, name, 0, Path.Combine(s.OutDir, $"{name}-replica-{tag}.log"), mode: "replica", navmesh: false,
            extra: ["--port", host.Port.ToString(), "--session", seat.Session!.Id.ToString(), "--execution", execution.ToString(), "--seat", seat.Session.Player]);

    static long Tick(JsonElement l) => l.TryGetProperty("tick", out var t) ? t.GetInt64() : l.TryGetProperty("ht", out var h) ? h.GetInt64() : -1;
    static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();
    static ulong Person(JsonElement e) => e.GetProperty("person").GetUInt64();
    static string S(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    static string S(JsonElement? e, string name) => e is { } x ? S(x, name) : "";

    static JsonElement? Await(HostProcess p, string kind, Func<JsonElement, bool> where, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds)
        {
            foreach (var l in p.Logged(kind)) if (where(l)) return l;
            if (p.Exited) return null;
            Thread.Sleep(200);
        }
        return null;
    }

    /// <summary>A replica's first roster sample after host tick <paramref name="after"/> in which it holds exactly the frame's persons.</summary>
    static JsonElement? Converged(HostProcess replica, long after, double seconds) =>
        Await(replica, "replica-roster", l => Tick(l) > after && l.GetProperty("equal").GetBoolean(), seconds);

    long HostTick() => host.Logged("world-advancing").Select(Tick).Concat(host.Logged("npc-lifecycle").Select(Tick)).DefaultIfEmpty(0).Max();

    JsonElement[] Events(string kind, long from = 0) =>
        [.. host.Logged("npc-lifecycle").Where(l => S(l, "event") == kind && Tick(l) > from)];

    /// <summary>The host's answer to a test-only lifecycle command.</summary>
    public sealed record TestAnswer(string Status, string Detail, ulong Person);

    /// <summary>
    /// A test-only lifecycle command, through the host's command folder (`<instance>.lifecycle`, read only under CROSSROADS_TEST_LIFECYCLE=1), and
    /// the host's answer from its log.
    /// </summary>
    public static TestAnswer Command(Paths paths, HostProcess host, string action, ulong? person = null, Vector3? near = null)
    {
        string id = Guid.NewGuid().ToString("N"), dir = Path.Combine(paths.Data, "instances", host.Name + ".lifecycle");
        Directory.CreateDirectory(dir);
        string temporary = Path.Combine(dir, id + ".tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { id, action, person, x = near?.X, y = near?.Y, z = near?.Z }));
        File.Move(temporary, Path.Combine(dir, $"{DateTime.UtcNow.Ticks:D20}-{id}.cmd"));
        var line = Await(host, "test-lifecycle", l => S(l, "id") == id, 30);
        return line is { } l ? new(S(l, "status"), S(l, "detail"), l.GetProperty("person").GetUInt64()) : new("NoAnswer", "", 0);
    }

    TestAnswer Test(string action, ulong? person = null, Position? near = null) => Command(s.Paths, host, action, person, near is { } p ? new Vector3(p.X, p.Y, p.Z) : null);

    static Position PositionOf(PersonState p) => p.Position;

    /// <summary>Starts the two replicas on the seats' sessions and checks the join: each replica holds the host's roster.</summary>
    public static LifecycleRun Join(Suite s, HostProcess host, string name, Control a, Control b, WorldState state)
    {
        var run = new LifecycleRun(s, host, name, a, b);
        run.RA = Replica(s, host, name, a, state.Execution, "A"); run.RB = Replica(s, host, name, b, state.Execution, "B");
        run.replicas.AddRange([run.RA, run.RB]);
        var loadedA = Await(run.RA, "replica-loaded", _ => true, 420); var loadedB = Await(run.RB, "replica-loaded", _ => true, 420);
        long from = run.HostTick();
        var eqA = Converged(run.RA, from, 180); var eqB = Converged(run.RB, from, 180);
        s.Check("NL0 two headless replicas join and hold the host's roster", loadedA is not null && loadedB is not null && eqA is not null && eqB is not null
            && L(eqA.Value, "conflicts") == 0 && L(eqB.Value, "conflicts") == 0 && L(eqA.Value, "refusedMakes") == 0 && L(eqB.Value, "refusedMakes") == 0,
            eqA is { } x && eqB is { } y ? $"each loaded the committed checkpoint ({L(loadedA!.Value, "bodies")} keyed bodies, {L(loadedA.Value, "players")} of them the seats'; its NPC platoons are not made), then made every NPC of the frame from the host's descriptions: "
                + $"A {L(x, "made")} bodies by host tick {Tick(x)} ({L(x, "listed")} listed, {L(x, "listedDead")} corpses), B {L(y, "made")} by tick {Tick(y)}; under the stream faults; 0 conflicts, 0 refused descriptions"
                : $"replica A {(loadedA is null ? "did not load" : eqA is null ? "never held the roster" : "ok")}, B {(loadedB is null ? "did not load" : eqB is null ? "never held the roster" : "ok")}: {run.RA.Errors}{run.RB.Errors}");
        run.AtHub();
        return run;
    }

    // NL4 at the start, where both seats stand: a death shown on both replicas, the corpse kept (its removal: NL5, CorpseRemoved).
    void AtHub()
    {
        var state = a.State();
        var killed = Test("kill", near: PositionOf(state.A()));
        K1 = killed.Person;
        var died = Await(host, "npc-lifecycle", l => S(l, "event") == "died" && Person(l) == K1, 30);
        var shownA = Await(RA, "replica-killed", l => Person(l) == K1, 30); var shownB = Await(RB, "replica-killed", l => Person(l) == K1, 30);
        Thread.Sleep(5000);
        long kept = HostTick();
        var stillA = Converged(RA, kept, 30); var stillB = Converged(RB, kept, 30);
        bool corpseKept = !RA.Logged("replica-removed").Any(l => Person(l) == K1) && !RB.Logged("replica-removed").Any(l => Person(l) == K1)
            && stillA is { } sa && L(sa, "listedDead") >= 1 && stillB is { } sb && L(sb, "listedDead") >= 1;
        s.Check("NL4 a death on the host is shown on both replicas; the corpse stays", killed.Status == "Done" && died is not null && shownA is not null && shownB is not null && corpseKept
            && host.Logged("npc-lifecycle").Count(l => Person(l) == K1 && S(l, "event") == "died") == 1,
            died is { } d ? $"person {K1} ({S(d, "name")}) killed through the engine's own kill command at host tick {Tick(d)}; replica A showed the death at host tick {(shownA is { } ka ? Tick(ka) : -1)}, B at {(shownB is { } kb ? Tick(kb) : -1)} "
                + $"(the engine's own death function on the existing body); 5 s later both still hold the corpse and the host's roster ({(stillA is { } x ? L(x, "listedDead") : -1)} corpses listed); the host classified it 'died' once, not removed"
                : $"{killed.Status} {killed.Detail}: no death in the host's record");
        // NL5 (the corpse's removal) is checked after the second separation: the engine's own corpse rule removes it 12 game hours (39272 ticks)
        // after the death, with no help from the test, while the walk goes on.
    }

    /// <summary>
    /// NL5: the corpse of the start (K1) removed by the engine's own corpse rule, 12 game hours after its death, leaves both replicas as removed. If
    /// the walk was quicker than 12 game hours, the test-only `decay` command makes the same three calls as the rule (with the NL7 correction).
    /// </summary>
    void CorpseRemoved()
    {
        var natural = host.Logged("npc-lifecycle").FirstOrDefault(l => S(l, "event") == "removed" && Person(l) == K1);
        TestAnswer? decayed = natural.ValueKind == JsonValueKind.Object ? null : Test("decay", person: K1);
        var gone = Await(host, "npc-lifecycle", l => S(l, "event") == "removed" && Person(l) == K1, 30);
        var goneA = Await(RA, "replica-removed", l => Person(l) == K1, 30); var goneB = Await(RB, "replica-removed", l => Person(l) == K1, 30);
        var died = host.Logged("npc-lifecycle").FirstOrDefault(l => S(l, "event") == "died" && Person(l) == K1);
        string how = decayed is null
            ? $"the engine's own corpse rule removed it at host tick {(gone is { } g0 ? Tick(g0) : -1)}, {(gone is { } g1 && died.ValueKind == JsonValueKind.Object ? Tick(g1) - Tick(died) : -1)} ticks after its death (no test command)"
            : $"the walk ended before the rule's 12 hours; the test's decay command ({decayed.Status}: {decayed.Detail})";
        s.Check("NL5 a corpse the engine removes leaves both replicas", (decayed is null || decayed.Status == "Done") && gone is not null && goneA is { } ra && S(ra, "cause") == "removed" && goneB is { } rb && S(rb, "cause") == "removed"
            && ra.GetProperty("dead").GetBoolean() && rb.GetProperty("dead").GetBoolean(),
            gone is { } g ? $"person {K1}'s corpse: {how} ('{S(g, "detail")}'); replica A removed the body at host tick {(goneA is { } ga ? Tick(ga) : -1)} "
                + $"(cause '{(goneA is { } ga2 ? S(ga2, "cause") : "")}'), B at {(goneB is { } gb ? Tick(gb) : -1)} ('{(goneB is { } gb2 ? S(gb2, "cause") : "")}'); that it is never made again is checked at the end of the run (NL5.2)"
                : $"no removal of person {K1} in the host's record ({(decayed is null ? "no test command" : $"{decayed.Status} {decayed.Detail}")})");
    }

    /// <summary>NL1 after the first separation: persons the host created within the interest have bodies on both replicas; then the late joiner (NL8).</summary>
    public void AfterApart(long walkFrom)
    {
        long now = HostTick();
        var eqA = Converged(RA, now, 120); var eqB = Converged(RB, now, 120);
        var created = Events("created", walkFrom).Where(l => l.GetProperty("inInterest").GetBoolean()).ToArray();
        // Created persons still in the host world now (not stored or removed since), each made on both replicas with cause 'created', under its name.
        var leftSince = host.Logged("npc-lifecycle").Where(l => S(l, "event") is "stored" or "removed").Select(Person).ToHashSet();
        var current = created.Where(c => !leftSince.Contains(Person(c))).ToArray();
        int Made(HostProcess r, string cause) => current.Count(c => r.Logged("replica-made").Any(m => Person(m) == Person(c) && S(m, "cause") == cause && S(m, "name") == S(c, "name")));
        int madeA = Made(RA, "created"), madeB = Made(RB, "created");
        ulong hostNext = host.Logged("world-advancing").Select(w => w.GetProperty("lifecycle").GetProperty("next").GetUInt64()).DefaultIfEmpty(0UL).Max();
        ulong replicaNext = new[] { RA, RB }.SelectMany(r => r.Logged("replica-roster")).Select(l => l.GetProperty("watermark").GetUInt64()).DefaultIfEmpty(0UL).Max();
        s.Check("NL1 persons the host creates appear on both running replicas, under the host's numbers and names", current.Length > 0 && madeA == current.Length && madeB == current.Length
            && eqA is not null && eqB is not null && replicaNext <= hostNext && Anomalies() == 0,
            $"{created.Length} persons created by the host within the interest during the walk apart ({current.Length} still in its world now); of these, replica A made {madeA} and B {madeB} with cause 'created', "
                + $"each under the host's person number and name; both hold the host's roster again by host tick {(eqA is { } x ? Tick(x) : -1)} / {(eqB is { } y ? Tick(y) : -1)}; "
                + $"the replicas' allocator watermark (at most {replicaNext}) never passed the host's ({hostNext}): no number of their own; {Anomalies()} host anomalies");

        // NL8: a replica that joins now, after creations and a death, holds the same roster as the running ones.
        var state = a.State();
        late = Replica(s, host, name, a, state.Execution, "late"); replicas.Add(late);
        var loaded = Await(late, "replica-loaded", _ => true, 420);
        long from = HostTick();
        var lateEq = Await(late, "replica-roster", l => Tick(l) > from && l.GetProperty("equal").GetBoolean() && l.GetProperty("people").ValueKind == JsonValueKind.Array, 240);
        JsonElement? sameA = lateEq is { } le ? Await(RA, "replica-roster", l => Math.Abs(Tick(l) - Tick(le)) <= 60 && l.GetProperty("equal").GetBoolean() && l.GetProperty("people").ValueKind == JsonValueKind.Array, 120) : null;
        string Roster(JsonElement l) => string.Join(",", l.GetProperty("people").EnumerateArray().Select(p => $"{p[0].GetUInt64()}:{p[1].GetUInt64()}"));
        // Persons near both samples' ticks may differ by who entered or left the interest in between; compare the persons inside both.
        bool same = false; int common = 0, differ = 0;
        if (lateEq is { } x1 && sameA is { } x2)
        {
            var p1 = x1.GetProperty("people").EnumerateArray().ToDictionary(p => p[0].GetUInt64(), p => p[1].GetUInt64());
            var p2 = x2.GetProperty("people").EnumerateArray().ToDictionary(p => p[0].GetUInt64(), p => p[1].GetUInt64());
            common = p1.Keys.Intersect(p2.Keys).Count(); differ = p1.Keys.Intersect(p2.Keys).Count(k => p1[k] != p2[k]);
            same = common > 0 && differ == 0 && Math.Abs(p1.Count - p2.Count) <= 3;
        }
        s.Check("NL8 a replica that joins late holds the same roster as the running replicas", loaded is not null && lateEq is not null && same && L(lateEq!.Value, "conflicts") == 0,
            lateEq is { } z ? $"joined at host tick {from} from the committed checkpoint; held the host's roster at host tick {Tick(z)} ({L(z, "made")} bodies made, {L(z, "listedDead")} corpses among them); "
                + $"against replica A at host tick {(sameA is { } q ? Tick(q) : -1)}: {common} persons in both samples, {differ} with another life state" : $"the late replica never held the roster: {late.Errors}");
        notes.Add($"late roster sample {(lateEq is { } r1 ? Roster(r1) : "-")}");
    }

    /// <summary>NL3 after the reunion: persons the host stored (its far towns unloaded) left both replicas as stored, not dead and not removed.</summary>
    public void AfterTogether(long walkFrom)
    {
        long now = HostTick();
        var eqA = Converged(RA, now, 120); var eqB = Converged(RB, now, 120);
        var stored = Events("stored", walkFrom).Where(l => l.GetProperty("inInterest").GetBoolean()).Select(Person).ToHashSet();
        int Removed(HostProcess r) => stored.Count(n => r.Logged("replica-removed").Any(m => Person(m) == n && Tick(m) > walkFrom && S(m, "cause") == "stored"));
        bool notKilled = stored.All(n => !RA.Logged("replica-killed").Concat(RB.Logged("replica-killed")).Any(m => Person(m) == n && Tick(m) > walkFrom));
        bool notDeadOnHost = stored.All(n => !Events("died", walkFrom).Concat(Events("removed", walkFrom)).Any(l => Person(l) == n));
        int ra = Removed(RA), rb = Removed(RB);
        s.Check("NL3 persons the host stores leave both replicas as stored, neither dead nor removed for good", stored.Count > 0 && ra == stored.Count && rb == stored.Count && notKilled && notDeadOnHost && eqA is not null && eqB is not null,
            $"{stored.Count} persons stored by the host within the interest while the two walked back together (their towns unloaded, the persons kept with their platoons); replica A removed {ra} bodies and B {rb}, each with cause 'stored'; "
                + $"none was killed on a replica or classified died or removed on the host; both hold the host's roster by host tick {(eqA is { } x ? Tick(x) : -1)} / {(eqB is { } y ? Tick(y) : -1)}");
        stored4 = stored;
    }
    HashSet<ulong> stored4 = [];

    /// <summary>NL2 after the second separation: the stored persons are back under the same numbers, classified as returned, never as new.</summary>
    public void AfterApartAgain(long walkFrom)
    {
        long now = HostTick();
        var eqA = Converged(RA, now, 120); var eqB = Converged(RB, now, 120);
        var returned = Events("returned", walkFrom).Where(l => stored4.Contains(Person(l))).ToArray();
        bool neverCreated = !Events("created", walkFrom).Any(l => stored4.Contains(Person(l)));
        int Made(HostProcess r) => returned.Count(c => r.Logged("replica-made").Any(m => Person(m) == Person(c) && Tick(m) > walkFrom && S(m, "cause") == "returned"));
        int ma = Made(RA), mb = Made(RB);
        int duplicates = new[] { RA, RB }.SelectMany(r => r.Logged("replica-roster")).Count(l => L(l, "duplicates") > 0);
        s.Check("NL2 stored persons come back under the same numbers, as returned and never as new", returned.Length > 0 && ma == returned.Length && mb == returned.Length && neverCreated && duplicates == 0 && eqA is not null && eqB is not null,
            $"{returned.Length} of the {stored4.Count} stored persons back in the host's world with the second separation, each classified 'returned' (none 'created'); replica A made {ma} and B {mb} of them again with cause 'returned'; "
                + $"no roster sample of either replica held a person in two bodies; both hold the host's roster by host tick {(eqA is { } x ? Tick(x) : -1)} / {(eqB is { } y ? Tick(y) : -1)}");
        CorpseRemoved();
    }

    /// <summary>Before the run's last commit: a person killed near seat A, so that the commit holds a corpse (NL7).</summary>
    public void BeforeLastCommit()
    {
        var state = a.State();
        var killed = Test("kill", near: PositionOf(state.A()));
        if (killed.Status == "NotFound") killed = Test("kill", near: PositionOf(state.B()));
        K3 = killed.Person;
        Await(host, "npc-lifecycle", l => S(l, "event") == "died" && Person(l) == K3, 30);
        Await(RA, "replica-killed", l => Person(l) == K3, 30);
    }

    long Anomalies() => host.Logged("world-advancing").Select(w => L(w.GetProperty("lifecycle"), "anomalies")).DefaultIfEmpty(0).Max()
        + host.Logged("npc-lifecycle-anomaly").Length;

    /// <summary>NL5.2 and NL6, over the whole execution.</summary>
    public void Finish()
    {
        // The roster after the last change inside the interest, awaited before anything is measured.
        long lastChange = host.Logged("npc-lifecycle").Where(l => l.GetProperty("inInterest").GetBoolean()).Select(Tick).DefaultIfEmpty(0).Max();
        Converged(RA, lastChange, 90); Converged(RB, lastChange, 90);
        var removedAt = host.Logged("npc-lifecycle").Where(l => S(l, "event") == "removed").GroupBy(Person).ToDictionary(g => g.Key, g => g.Min(Tick));
        int remade = new[] { RA, RB }.Concat(late is null ? [] : [late]).SelectMany(r => r.Logged("replica-made")).Count(m => removedAt.TryGetValue(Person(m), out long t) && Tick(m) > t);
        int hostBack = host.Logged("npc-lifecycle").Count(l => removedAt.TryGetValue(Person(l), out long t) && Tick(l) > t);
        s.Check("NL5.2 a person removed for good is never made again", removedAt.Count > 0 && removedAt.ContainsKey(K1) && remade == 0 && hostBack == 0,
            $"{removedAt.Count} persons removed for good by the host in this execution (person {K1} among them); no replica made any of them again afterwards, and none came back into the host's world");

        var samples = new[] { RA, RB }.SelectMany(r => r.Logged("replica-roster")).ToArray();
        var lastA = RA.Logged("replica-roster").LastOrDefault(); var lastB = RB.Logged("replica-roster").LastOrDefault();
        long conflicts = new[] { RA, RB }.Sum(r => r.Logged("replica-roster").Select(l => L(l, "conflicts")).DefaultIfEmpty(0).Max());
        long dup = samples.Count(l => L(l, "duplicates") > 0);
        long refused = new[] { lastA, lastB }.Sum(l => l.ValueKind == JsonValueKind.Object ? l.GetProperty("refused").EnumerateObject().Sum(p => p.Value.GetInt64()) : 0);
        int equal = samples.Count(l => l.GetProperty("equal").GetBoolean());
        var skipped = host.Logged("world-advancing").Select(w => L(w, "skippedFrames")).DefaultIfEmpty(0).Max();
        var delayed = host.Logged("world-advancing").Select(w => L(w, "delayedFrames")).DefaultIfEmpty(0).Max();
        var poisoned = host.Logged("world-advancing").Select(w => L(w, "poisonedFrames")).DefaultIfEmpty(0).Max();
        // Convergence after each lifecycle change within the interest: the first sample after it in which each replica held the host's roster again.
        var changes = host.Logged("npc-lifecycle").Where(l => l.GetProperty("inInterest").GetBoolean()).Select(Tick).Distinct().Order().ToArray();
        long[] lag = [.. changes.Select(t => RA.Logged("replica-roster").Where(l => Tick(l) >= t && l.GetProperty("equal").GetBoolean()).Select(l => Tick(l) - t).DefaultIfEmpty(-1).Min())];
        s.Check("NL6 under dropped, repeated, delayed and stale frames the replicas keep converging to the host's roster", lastA.ValueKind == JsonValueKind.Object && lastB.ValueKind == JsonValueKind.Object
            && conflicts == 0 && dup == 0 && refused > 0 && skipped > 0 && delayed > 0 && poisoned > 0 && lag.All(x => x >= 0) && Anomalies() == 0,
            $"stream faults all execution: {skipped} frames never sent, {delayed} held and sent late, {poisoned} stale ones (old, repeated, another execution, another world, an older revision) sent; the two replicas' lineage refused {refused}; "
                + $"{samples.Length} roster samples, {equal} equal to the frame they were taken against (the others within a changing moment); after each of the {changes.Length} host ticks with a lifecycle change inside the interest replica A held the roster again "
                + $"within {(lag.Length > 0 ? lag.Max() : 0)} host ticks (median {(lag.Length > 0 ? lag.Order().ElementAt(lag.Length / 2) : 0)}); 0 conflicts, 0 duplicate bodies, {Anomalies()} host anomalies");
        s.Measures["c11.lifecycle"] = new
        {
            host = host.Logged("world-advancing").LastOrDefault() is { ValueKind: JsonValueKind.Object } w ? JsonSerializer.Deserialize<object>(w.GetProperty("lifecycle").GetRawText()) : null,
            replicaA = lastA.ValueKind == JsonValueKind.Object ? new { made = L(lastA, "made"), killed = L(lastA, "killed"), removed = L(lastA, "removed"), asks = L(lastA, "asks"), descriptions = L(lastA, "descriptions"), samples = L(lastA, "samples"), converged = L(lastA, "converged") } : null,
            replicaB = lastB.ValueKind == JsonValueKind.Object ? new { made = L(lastB, "made"), killed = L(lastB, "killed"), removed = L(lastB, "removed"), asks = L(lastB, "asks"), descriptions = L(lastB, "descriptions"), samples = L(lastB, "samples"), converged = L(lastB, "converged") } : null,
            notes,
        };
    }

    /// <summary>NL7 at the restart: the committed corpse is still dead, the removed person absent, every person saved once.</summary>
    public void Persistence(Meitou.Simulation.Saving.QualificationRecovered container, JsonElement loadedLine)
    {
        var saved = container.Save.Characters.Select(c => (Person: Meitou.Simulation.QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(Meitou.Simulation.QualificationIdentityFields.Person))?.Number ?? 0,
            Dead: c.Medical?.Bools.GetValueOrDefault("dead") == true)).Where(c => c.Person > 0).ToArray();
        bool once = saved.Length == saved.Select(c => c.Person).Distinct().Count();
        bool k3Dead = saved.Count(c => c.Person == K3) == 1 && saved.Single(c => c.Person == K3).Dead;
        bool k1Absent = saved.All(c => c.Person != K1);
        var created = host.Logged("npc-lifecycle").Where(l => S(l, "event") == "created").Select(Person).ToHashSet();
        int createdSaved = saved.Count(c => created.Contains(c.Person));
        var lc = loadedLine.GetProperty("lifecycle");
        var deadAtLoad = lc.GetProperty("deadInWorld").EnumerateArray().Select(x => x.GetUInt64()).ToHashSet();
        var k1 = saved.Where(c => c.Person == K1).ToArray();
        s.Check("NL7 commit and restart: a committed corpse stays dead, a removed person stays absent, every person is saved once", once && k3Dead && k1Absent && createdSaved > 0 && deadAtLoad.Contains(K3),
            $"in the committed container: {saved.Length} persons, {(once ? "each once" : $"{saved.Length - saved.Select(c => c.Person).Distinct().Count()} saved more than once")}; "
                + $"person {K3} (killed before the last commit) saved {saved.Count(c => c.Person == K3)} time(s), {(k3Dead ? "dead" : "not dead")}, and {(deadAtLoad.Contains(K3) ? "dead" : "not dead")} in the world the fresh host loaded; "
                + $"person {K1} (removed for good before the commit) {(k1Absent ? "not saved" : $"saved {k1.Length} time(s), {(k1.All(c => c.Dead) ? "dead" : "alive")}")}; "
                + $"{createdSaved} of the {created.Count} persons created in the first execution are saved (the others had left the world before the commit). Uncommitted evolution after the last commit is not kept (FG1 restriction 1, unchanged)");
    }

    /// <summary>Stops the replicas. The seats' connections belong to the caller.</summary>
    public void Dispose() { foreach (var r in replicas) r.Dispose(); }

    /// <summary>NLR: a death after the last commit, then a commit that fails. The host reloads its committed world; both replicas follow it.</summary>
    public static void Rollback(Suite s)
    {
        string name = s.Clone("nlr");
        using var host = StartHost(s, name, fault: "throw:after-capture", faults: false);
        Suite.Listening(host);
        using var a = new Control(host.Port); using var b = new Control(host.Port);
        a.Hello(s.Instance.Invite, "A"); var state = b.Hello(s.Instance.InviteB, "B").State!;
        using var run = new LifecycleRun(s, host, name, a, b);
        run.RA = Replica(s, host, name, a, state.Execution, "A"); run.RB = Replica(s, host, name, b, state.Execution, "B");
        run.replicas.AddRange([run.RA, run.RB]);
        Await(run.RA, "replica-loaded", _ => true, 420); Await(run.RB, "replica-loaded", _ => true, 420);
        long from = run.HostTick();
        Converged(run.RA, from, 180); Converged(run.RB, from, 180);
        var killed = run.Test("kill", near: state.A().Position);
        ulong k = killed.Person;
        var shownA = Await(run.RA, "replica-killed", l => Person(l) == k, 30); var shownB = Await(run.RB, "replica-killed", l => Person(l) == k, 30);
        // The failing commit: seat A's move, whose capture throws once.
        var now = a.State(); var me = now.A();
        Response? final = null;
        foreach (var dir in new Position[] { new(120, 0, 0), new(0, 0, 120), new(-120, 0, 0), new(0, 0, -120) })
        {
            var request = a.Move(now, Guid.NewGuid(), new(me.Position.X + dir.X, me.Position.Y, me.Position.Z + dir.Z));
            a.Send(request);
            if (a.Next(request.RequestId, 20)?.Kind != PlayWire.AdmittedKind) continue;
            final = a.Final(request.RequestId, 120);
            break;
        }
        Await(host, "operation-not-committed", _ => true, 120);
        var reloaded = host.Logged("world-loaded") is { Length: >= 2 } loads ? loads[^1] : (JsonElement?)null;
        var resA = Await(run.RA, "replica-loaded", l => S(l, "why") == "resync", 120); var resB = Await(run.RB, "replica-loaded", l => S(l, "why") == "resync", 120);
        // After the reload: the person is in the host's world, alive (in every frame); each replica holds the host's roster, the person alive in it.
        var eqA = Await(run.RA, "replica-roster", l => S(l, "execution") == S(resA, "execution") && l.GetProperty("equal").GetBoolean() && l.GetProperty("people").ValueKind == JsonValueKind.Array, 180);
        var eqB = Await(run.RB, "replica-roster", l => S(l, "execution") == S(resB, "execution") && l.GetProperty("equal").GetBoolean() && l.GetProperty("people").ValueKind == JsonValueKind.Array, 180);
        bool AliveIn(JsonElement? l) => l is { } x && x.GetProperty("people").EnumerateArray().Any(p => p[0].GetUInt64() == k && p[1].GetUInt64() == 0);
        bool hostAlive = reloaded is { } r && !r.GetProperty("lifecycle").GetProperty("deadInWorld").EnumerateArray().Any(x => x.GetUInt64() == k);
        s.Check("NLR a death after the last commit rolls back the same way on the host and both replicas", killed.Status == "Done" && shownA is not null && shownB is not null && final is { Status: "NotCommitted" }
            && reloaded is not null && hostAlive && resA is not null && resB is not null && AliveIn(eqA) && AliveIn(eqB),
            $"person {k} killed and shown dead on both replicas; then seat A's order: {final?.Status} (capture failed once by injection); the host reloaded its committed revision {(reloaded is { } rr ? L(rr, "revision") : -1)}, where person {k} is alive "
                + $"(not among the dead at load); both replicas reloaded the same checkpoint (resync) and hold the host's new roster with person {k} alive: A {AliveIn(eqA)}, B {AliveIn(eqB)}. Uncommitted evolution rolls back (FG1 restriction 1, unchanged)");
        s.Stop(host);
    }
}

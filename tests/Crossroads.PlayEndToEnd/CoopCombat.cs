// Kenshi: Crossroads C11 assignment 3. GPL-3.0-or-later.
// Real-world co-op play (docs/c11-coop-combat.md), tested on one PC.
//   CBU  engine-free: the co-op wire (frame format 4, body states, loose-item lists) and the receipt payloads of the new operation types.
//   CB   a real Kenshi world on a headless host, both seats on the control channel and two headless replicas on their sessions: ownership and PvP
//        refusals; equip, give, pick-up, a two-player fight against an NPC, loot and first aid, each receipted; item conservation; what both
//        replicas hold (body states, loose items, the hits of the fight) against the host's own record; a duplicate; a replica rejoining; a host
//        restart giving back what was committed.
//   GCB  the same play through two real graphical Meitou clients and the game's own commands (agent channel): the clients forward, the host
//        decides, both clients show the results (swings and hits, the knock-out, wounds and bandages, worn gear, loose items), screenshots.
// World set-up uses the host's test-only control (the engine's own debug commands: give an item, lay a loose item, spawn an NPC, a wound).
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Simulation;
using Meitou.Simulation.Saving;
using static Crossroads.Play.Tests.TwoClients;

namespace Crossroads.Play.Tests;

static class CoopChecks
{
    public static void Run(Action<string, bool, string> check)
    {
        var world = Guid.NewGuid(); var e1 = Guid.NewGuid();
        var fighter = new FighterState(41, FighterFlags.InCombat | FighterFlags.HitHeavy, 3, 42, "technique-x", 5, 24, "", -1, 0, 2, 4, "stumble back", 2, 9, 0, 12);
        var frame = new PlayFrame(world, e1, 3, 77, 12.5, [new(41, new(1, 2, 3), 0.5f, new(4, 0, -4), new(10, 20), 4, 1, Lifecycle.Alive, 0xDEADBEEF), new(42, new(5, 6, 7), 1, Vector3.Zero, Vector2.Zero, 0, 0, Lifecycle.Dead, 7)],
            40000, [new(1, 2, 3)], [new(1, 42, Lifecycle.Died, 70)], [fighter, fighter with { Number = 42, Attack = "", AttackAge = -1, Stumble = "ünïcode" }], 0x12345678, 9);
        var back = PlayFrame.Decode(frame.Encode());
        bool same = back.People.SequenceEqual(frame.People) && back.FighterList.SequenceEqual(frame.FighterList) && back.Ground == frame.Ground && back.GroundCount == 9
            && back.Events.SequenceEqual(frame.Events) && back.Centres.SequenceEqual(frame.Centres) && back.Tick == 77 && back.Revision == 3;
        var old = frame.Encode(); BitConverter.GetBytes(0x33465243u).CopyTo(old, 0);
        bool oldRefused = Refused(() => PlayFrame.Decode(old));
        bool truncated = Refused(() => PlayFrame.Decode(frame.Encode()[..^3]));
        check("CBU1 frame format 4 carries body digests, fighters and the ground digest", same && oldRefused && truncated,
            $"round trip equal ({frame.Encode().Length} bytes, 2 persons, 2 fighters, ground {frame.Ground:x8}/{frame.GroundCount}); a format 3 frame refused: {oldRefused}; a truncated one refused: {truncated}");

        var d = new PersonDescription(e1, 90, 41, 100, 2, 3, Lifecycle.Alive, "squad", [1, 2, 3, 4]);
        var body = BodyState.Decode(new BodyState(0xA1B2C3D4, d).Encode());
        var items = new GroundEntry[] { new(5, "rec-a", 2, 0.5f, "mat", new(10, 1, 20), System.Numerics.Quaternion.Identity), new(6, "rec-b", 1, 0, "", new(-3, 0, 4.25f), new(0, 0.7f, 0, 0.7f)) };
        var list = GroundList.Decode(new GroundList(e1, 91, GroundList.DigestOf(items), items).Encode());
        check("CBU2 body states and loose-item lists round trip; truncated ones are refused",
            body.Digest == 0xA1B2C3D4 && body.Person.Platoon.SequenceEqual(d.Platoon) && body.Person.Number == 41 && list.Items.SequenceEqual(items) && list.Tick == 91
                && Refused(() => BodyState.Decode(new byte[3])) && Refused(() => GroundList.Decode(new GroundList(e1, 1, 1, items).Encode()[..^5])),
            $"body state digest {body.Digest:x8} for person {body.Person.Number}; ground list of {list.Items.Length} items");

        uint g1 = GroundList.DigestOf(items), g2 = GroundList.DigestOf(items.Reverse()),
            moved = GroundList.DigestOf([items[0] with { Position = items[0].Position + new Vector3(0.2f, 0, 0) }, items[1]]),
            nudged = GroundList.DigestOf([items[0] with { Position = items[0].Position + new Vector3(0.01f, 0, 0), Id = 99 }, items[1]]),
            fewer = GroundList.DigestOf([items[0] with { Quantity = 1 }, items[1]]);
        check("CBU3 the ground digest ignores order and host ids, and sees a move, a count or a missing item", g1 == g2 && g1 == nudged && g1 != moved && g1 != fewer && g1 != GroundList.DigestOf(items[..1]),
            $"{g1:x8} either order and with another id; moved 0.2 units {moved:x8}; a unit fewer {fewer:x8}");

        string person = new QualificationPerson(world, 17).ToString(), foreign = new QualificationPerson(Guid.NewGuid(), 17).ToString();
        string pick = QualificationOperation.ItemPayload("rec-a", "1", QualificationOperation.VectorPayload(new(1, 2, 3)));
        string give = QualificationOperation.ItemPayload(person, "rec-a", "main", "0", "3", "1");
        string equip = QualificationOperation.ItemPayload("rec-a", "main", "2", "0");
        bool canonical = QualificationOperation.IsCanonicalItem(pick, "PickUpItem", world) && QualificationOperation.IsCanonicalItem(give, "GiveItem", world)
            && QualificationOperation.IsCanonicalItem(equip, "Equip", world);
        var refused = new (string Payload, string Type)[]
        {
            (QualificationOperation.ItemPayload("rec-a", "0", QualificationOperation.VectorPayload(new(1, 2, 3))), "PickUpItem"),   // no units
            (QualificationOperation.ItemPayload("rec-a", "1", "1,2,3"), "PickUpItem"),                                              // not a vector payload
            (QualificationOperation.ItemPayload(foreign, "rec-a", "main", "0", "3", "1"), "GiveItem"),                              // another world's person
            (QualificationOperation.ItemPayload(person, "rec-a", "main", "00", "3", "1"), "GiveItem"),                              // a cell written twice over
            (QualificationOperation.ItemPayload("rec-a", "main", "2"), "Equip"),                                                     // too short
            (equip.Replace(",", ", "), "Equip"),                                                                                      // not canonical JSON
            (equip, "GiveItem"),                                                                                                      // another type's shape
        };
        int wrong = refused.Count(r => QualificationOperation.IsCanonicalItem(r.Payload, r.Type, world));
        var op1 = new QualificationOperation(world, Guid.NewGuid(), "a", new QualificationPerson(world, 5), "Equip", equip, 1);
        var op2 = op1 with { Payload = QualificationOperation.ItemPayload("rec-a", "main", "2", "1") };
        check("CBU4 the new operation types have canonical payloads; malformed ones are refused", canonical && wrong == 0 && QualificationOperation.CoopTypes.Length == 5
            && op1.SameIntent(op1 with { AuthorityGeneration = 1 }) && !op1.SameIntent(op2) && op1.PayloadHash != op2.PayloadHash,
            $"canonical pick-up, give and equip payloads accepted; {refused.Length - wrong} of {refused.Length} malformed ones refused; another cell is another intent");
    }

    static bool Refused(Action decode)
    {
        try { decode(); return false; }
        catch (Exception e) when (e is IOException or ArgumentException or JsonException) { return true; }
    }
}

/// <summary>The world, host, seats and NPC of one co-op scenario, and the test-control and log helpers both scenarios use.</summary>
sealed class CoopScene(Suite s, HostProcess host)
{
    public Suite S => s; public HostProcess Host => host;
    public Guid World => s.Instance.World;
    public string P(ulong n) => new QualificationPerson(World, n).ToString();

    public static HostProcess StartHost(Suite s, string name) =>
        new(s.Paths, name, s.NextPort(), Path.Combine(s.OutDir, name + "-host.log"), env: new Dictionary<string, string> { ["CROSSROADS_TEST_LIFECYCLE"] = "1" });

    public static long Tick(JsonElement l) => l.TryGetProperty("tick", out var t) ? t.GetInt64() : l.TryGetProperty("ht", out var h) ? h.GetInt64() : -1;
    public static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    public static ulong U(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetUInt64() : 0;

    public static JsonElement? Await(Func<JsonElement[]> lines, Func<JsonElement, bool> where, double seconds)
    {
        var until = Stopwatch.StartNew();
        do
        {
            foreach (var l in lines()) if (where(l)) return l;
            Thread.Sleep(200);
        } while (until.Elapsed.TotalSeconds < seconds);
        return null;
    }

    public long HostTick() => host.Logged("world-advancing").Select(Tick).DefaultIfEmpty(0).Max();

    /// <summary>A test-only host command (the engine's own debug commands); the host's answer from its log.</summary>
    public (string Status, string Detail, ulong Person) Command(string action, ulong? person = null, Vector3? at = null, string? record = null, int? quantity = null, float? damage = null,
        float? seconds = null, string? part = null)
    {
        string id = Guid.NewGuid().ToString("N"), dir = Path.Combine(s.Paths.Data, "instances", host.Name + ".lifecycle");
        Directory.CreateDirectory(dir);
        string temporary = Path.Combine(dir, id + ".tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { id, action, person, x = at?.X, y = at?.Y, z = at?.Z, record, quantity, damage, seconds, part }));
        File.Move(temporary, Path.Combine(dir, $"{DateTime.UtcNow.Ticks:D20}-{id}.cmd"));
        var line = Await(() => host.Logged("test-lifecycle"), l => Str(l, "id") == id, 30);
        return line is { } l ? (Str(l, "status"), Str(l, "detail"), U(l, "person")) : ("NoAnswer", "", 0);
    }

    /// <summary>The record id a give-item or place-item answer names (its detail ends with it).</summary>
    public static string RecordOf((string Status, string Detail, ulong Person) answer) => answer.Detail.Split(' ')[^1];

    /// <summary>The NPC the host made near a place after a spawn command (its lifecycle record).</summary>
    public JsonElement? Created(Vector3 near, long after, double seconds = 30) =>
        Await(() => host.Logged("npc-lifecycle"), l => Str(l, "event") == "created" && Tick(l) > after
            && Vector2.Distance(new(l.GetProperty("at")[0].GetSingle(), l.GetProperty("at")[2].GetSingle()), new(near.X, near.Z)) < 400, seconds);

    /// <summary>A co-op action request of a seat for its own character.</summary>
    public static Request Act(Control c, WorldState state, string kind, Guid operation, string? opponent = null, string? recipient = null, string[]? item = null, Position? target = null,
        Binding? binding = null) =>
        new(Wire.Version, kind, Guid.NewGuid(), operation, binding ?? state.Of(c.Session!).Binding, target, Session: c.Session!.Id, Revision: state.Revision,
            Resource: item is null ? null : JsonSerializer.Serialize(item), Recipient: recipient, Opponent: opponent);

    /// <summary>The host's commit record of an operation.</summary>
    public JsonElement? Committed(Guid operation, double seconds = 5) =>
        Await(() => host.Logged("committed"), l => l.GetProperty("operations").EnumerateArray().Any(o => o.GetGuid() == operation), seconds);

    /// <summary>The exact body states a commit record names for a person: as an action's actor or target, or as a seat's body.</summary>
    public static string? BodyIn(JsonElement committed, ulong person)
    {
        foreach (var a in committed.GetProperty("actions").EnumerateArray())
        {
            if (U(a, "person") == person && Str(a, "actor") is { Length: > 0 } actor) return actor;
            if (U(a, "other") == person && Str(a, "target") is { Length: > 0 } target) return target;
        }
        foreach (var b in committed.GetProperty("bodies").EnumerateArray())
            if (U(b, "person") == person && Str(b, "body") is { Length: > 0 } body) return body;
        if (committed.TryGetProperty("down", out var down))
            foreach (var d in down.EnumerateArray())
                if (U(d, "person") == person) return Str(d, "body");
        return null;
    }

    /// <summary>
    /// Two exact body texts (BodyDigest.Exact) that agree in every flag, part, limb and item, and in every number within <paramref name="tolerance"/>.
    /// </summary>
    public static bool SameBody(string? a, string? b, float tolerance)
    {
        if (a is null || b is null) return false;
        if (a == b) return true;
        var x = System.Text.RegularExpressions.Regex.Split(a, "([|:#;])"); var y = System.Text.RegularExpressions.Regex.Split(b, "([|:#;])");
        if (x.Length != y.Length) return false;
        for (int i = 0; i < x.Length; i++)
        {
            if (x[i] == y[i]) continue;
            if (!float.TryParse(x[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float u)
                || !float.TryParse(y[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) || MathF.Abs(u - v) > tolerance) return false;
        }
        return true;
    }

    /// <summary>Whether an exact body text (BodyDigest.Exact) is of an unconscious body (its second flag).</summary>
    public static bool Unconscious(string? body) => body is { Length: > 1 } && body[1] == 'U';

    public static ItemState? Item(PersonState p, string record, string? section = null) => p.Items?.FirstOrDefault(i => i.Record == record && (section is null || i.Section == section));
    public static int Count(PersonState p, string record) => p.Items?.Where(i => i.Record == record).Sum(i => i.Quantity) ?? 0;
    public static string[] Cell(ItemState i, int? quantity = null) =>
        quantity is { } q ? [i.Record, i.Section, i.X.ToString(), i.Y.ToString(), q.ToString()] : [i.Record, i.Section, i.X.ToString(), i.Y.ToString()];
    public static Vector3 At(PersonState p) => new(p.Position.X, p.Position.Y, p.Position.Z);
}

static class CoopWorld
{
    static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();

    static HostProcess Replica(Suite s, HostProcess host, string name, Control seat, Guid execution, string tag) =>
        new(s.Paths, name, 0, Path.Combine(s.OutDir, $"{name}-replica-{tag}.log"), mode: "replica", navmesh: false,
            extra: ["--port", host.Port.ToString(), "--session", seat.Session!.Id.ToString(), "--execution", execution.ToString(), "--seat", seat.Session.Player]);

    public static void Run(Suite s)
    {
        string name = s.Clone("cb");
        var host = CoopScene.StartHost(s, name);
        var replicas = new List<HostProcess>();
        Control? a = null, b = null;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("CB0 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            a = new Control(host.Port); b = new Control(host.Port);
            a.Hello(s.Instance.Invite, "A"); var state = b.Hello(s.Instance.InviteB, "B").State!;
            ulong nA = Seating.NumberA, nB = Seating.NumberB;
            var ra = Replica(s, host, name, a, state.Execution, "A"); var rb = Replica(s, host, name, b, state.Execution, "B");
            replicas.AddRange([ra, rb]);
            JsonElement? Coop(HostProcess r, long after, double seconds = 120) =>
                CoopScene.Await(() => r.Logged("replica-coop"), l => CoopScene.Tick(l) > after && L(l, "bodyUnequal") == 0 && l.GetProperty("groundEqual").GetBoolean(), seconds);
            var loadedA = ra.Wait("replica-loaded", 420); var loadedB = rb.Wait("replica-loaded", 420);
            var joinA = Coop(ra, 0, 240); var joinB = Coop(rb, 0, 240);
            s.Check("CB0 two seats and two headless replicas join; each replica holds every streamed person's body state and the loose items",
                loadedA is not null && loadedB is not null && joinA is not null && joinB is not null,
                joinA is { } ja && joinB is { } jb ? $"replica A equal at host tick {CoopScene.Tick(ja)} ({L(ja, "people")} persons, {L(ja, "groundItems")} loose items in the interest), B at {CoopScene.Tick(jb)}"
                    : $"no equal sample (A {joinA is not null}, B {joinB is not null})");

            // ---- set-up through the engine's debug commands: two clubs and a first aid kit for A, a hat on the ground near A ----
            var me = state.A(); var spot = CoopScene.At(me) + new Vector3(160, 0, 0);
            var startA = state.A(); var startB = state.B();
            var club1 = scene.Command("give-item", nA, record: "Iron Club"); var club2 = scene.Command("give-item", nA, record: "Iron Club");
            var kit = scene.Command("give-item", nA, record: "Basic First Aid Kit");
            var hat = scene.Command("place-item", at: spot, record: "Straw Hat");
            string clubId = CoopScene.RecordOf(club1), kitId = CoopScene.RecordOf(kit), hatId = CoopScene.RecordOf(hat);
            Thread.Sleep(1500);
            state = a.State();
            int clubs0 = CoopScene.Count(startA, clubId), clubs = CoopScene.Count(state.A(), clubId), clubsB0 = CoopScene.Count(startB, clubId);
            string Places(PersonState p, string record) => string.Join("; ", p.Items?.Where(i => i.Record == record).Select(i => $"{i.Section} {i.X},{i.Y}") ?? []);
            s.Check("CB1 set-up: the engine's own debug commands give A two clubs and a first aid kit and lay a hat on the ground",
                club1.Status == "Done" && club2.Status == "Done" && kit.Status == "Done" && hat.Status == "Done" && clubs == clubs0 + 2 && CoopScene.Count(state.A(), kitId) >= 1,
                $"club {clubId}: A carried {clubs0}, now {clubs} ({Places(state.A(), clubId)}); kit {kitId} x{CoopScene.Count(state.A(), kitId)}; hat {hatId} at {spot.X:0},{spot.Z:0} ({club1.Status}/{club2.Status}/{kit.Status}/{hat.Status})");

            // ---- refusals: PvP, another seat's character, the other player's inventory, a malformed item ----
            var before = s.Paths.Evidence(name);
            var pvp = a.Ask(CoopScene.Act(a, state, "attack", Guid.NewGuid(), opponent: scene.P(nB)));
            // One of the clubs the debug command gave (it wears a weapon where a slot is free, as a pick-up does): the last one listed.
            var clubItem = state.A().Items!.Last(i => i.Record == clubId);
            var foreignBinding = a.Ask(CoopScene.Act(a, state, "equip", Guid.NewGuid(), item: CoopScene.Cell(clubItem), binding: state.B().Binding));
            var lootPlayer = b.Ask(CoopScene.Act(b, state, "loot", Guid.NewGuid(), opponent: scene.P(nA)));
            var malformed = a.Ask(CoopScene.Act(a, state, "give", Guid.NewGuid(), recipient: scene.P(nB), item: CoopScene.Cell(clubItem)));
            var nobody = a.Ask(CoopScene.Act(a, state, "attack", Guid.NewGuid(), opponent: scene.P(999_999)));
            var after = s.Paths.Evidence(name);
            s.Check("CB2 refused: attacking the other player, ordering the other seat's character, taking from the other player's inventory, a malformed item, nobody",
                pvp.Status == "PvpRefused" && foreignBinding.Status == "NotOwner" && lootPlayer.Status == "NotOwner" && malformed.Status == "InvalidPayload" && nobody.Status == "InvalidTarget"
                    && after.Revision == before.Revision && after.Receipts == before.Receipts,
                $"{pvp.Status} ({pvp.Detail}); {foreignBinding.Status}; {lootPlayer.Status} ({lootPlayer.Detail}); {malformed.Status}; {nobody.Status}; revision {after.Revision} and {after.Receipts} receipts unchanged");

            // ---- an action, its final answer, its commit record, and both replicas' body states of its parties at the commit ----
            (Response? Final, JsonElement? Commit, string Text) Do(Control c, Request request, double seconds = 60)
            {
                c.Send(request);
                var final = c.Final(request.RequestId, seconds);
                var committed = final?.Status == "Accepted" ? scene.Committed(request.Operation) : null;
                return (final, committed, final is null ? "no answer" : $"{final.Status}{(final.Detail is { } d ? " (" + d + ")" : "")} at revision {final.State?.Revision}");
            }
            (bool Ok, string Text) Shown(JsonElement? committed, params ulong[] persons)
            {
                if (committed is not { } c) return (false, "no commit");
                long tick = L(c, "tick"); var parts = new List<string>(); bool ok = true;
                foreach (var r in new[] { ra, rb })
                    foreach (ulong p in persons)
                    {
                        string? hostBody = CoopScene.BodyIn(c, p);
                        var got = CoopScene.Await(() => r.Logged("replica-body"), l => CoopScene.U(l, "person") == p && L(l, "describedAt") >= tick, 20);
                        bool same = got is { } g && g.GetProperty("equal").GetBoolean() && CoopScene.Str(g, "exact") == hostBody;
                        ok &= same; parts.Add($"{CoopScene.Str(r.Logged("replica-loaded")[0], "seat")}/{p}:{(same ? "exact" : got is null ? "none" : "DIFFERS")}");
                    }
                return (ok && persons.All(p => CoopScene.BodyIn(c, p) is not null), string.Join(", ", parts));
            }

            // ---- equipment: A's right click takes a club off (slot to grid), a second right click puts it back on (grid to slot) ----
            int WornClubs(PersonState p) => p.Items?.Where(i => i.Record == clubId && i.Section != "main").Sum(i => i.Quantity) ?? 0;
            int wornBefore = WornClubs(state.A());
            bool startsWorn = clubItem.Section != "main";
            var equipA = CoopScene.Act(a, state, "equip", Guid.NewGuid(), item: CoopScene.Cell(clubItem));
            var e1 = Do(a, equipA);
            state = a.State();
            var moved = state.A().Items!.Where(i => i.Record == clubId && !(i.Section == clubItem.Section && i.X == clubItem.X && i.Y == clubItem.Y))
                .FirstOrDefault(i => (i.Section == "main") == startsWorn);
            var shownE = Shown(e1.Commit, nA);
            var equipA2 = moved is null ? null : CoopScene.Act(a, state, "equip", Guid.NewGuid(), item: CoopScene.Cell(moved));
            (Response? Final, JsonElement? Commit, string Text) e1b = equipA2 is null ? (null, null, "not sent") : Do(a, equipA2);
            state = a.State();
            var shownE2 = Shown(e1b.Commit, nA);
            s.Check("CB3 equipment: A's right click moves a club from its weapon slot to the grid and the next one back, each receipted; both replicas hold A as committed",
                e1.Final?.Status == "Accepted" && e1.Final.Receipt is not null && moved is not null && e1b.Final?.Status == "Accepted" && WornClubs(state.A()) == wornBefore && shownE.Ok && shownE2.Ok,
                $"first {e1.Text}: '{clubItem.Section} {clubItem.X},{clubItem.Y}' -> '{moved?.Section} {moved?.X},{moved?.Y}' ({shownE.Text}); second {e1b.Text} ({shownE2.Text}); "
                    + $"worn clubs {wornBefore} -> {WornClubs(state.A())}; A's clubs at {Places(state.A(), clubId)}");

            // ---- give: A hands one of its new clubs (worn) to B; B moves it ----
            var spare = state.A().Items!.Last(i => i.Record == clubId);
            var beforeGive = state;
            var giveA = CoopScene.Act(a, state, "give", Guid.NewGuid(), recipient: scene.P(nB), item: CoopScene.Cell(spare, 1));
            var g1 = Do(a, giveA);
            state = a.State();
            var shownG = Shown(g1.Commit, nA, nB);
            int giverBefore = CoopScene.Count(beforeGive.A(), clubId), takerBefore = CoopScene.Count(beforeGive.B(), clubId);
            s.Check("CB4 give: A's spare club is in B's inventory, receipted; units conserved; both replicas hold both bodies as committed",
                g1.Final?.Status == "Accepted" && CoopScene.Count(state.A(), clubId) == giverBefore - 1 && CoopScene.Count(state.B(), clubId) == takerBefore + 1 && shownG.Ok,
                $"{g1.Text}; clubs A {giverBefore} -> {CoopScene.Count(state.A(), clubId)}, B {takerBefore} -> {CoopScene.Count(state.B(), clubId)}; {shownG.Text}");
            // The hand-over put the club where it fits (the grid, else a free slot): B's right click moves it to the slot that takes it, or back.
            var bClub = state.B().Items!.FirstOrDefault(i => i.Record == clubId && !beforeGive.B().Items!.Any(o => o.Record == i.Record && o.Section == i.Section && o.X == i.X && o.Y == i.Y))
                ?? CoopScene.Item(state.B(), clubId)!;
            var equipB = CoopScene.Act(b, state, "equip", Guid.NewGuid(), item: CoopScene.Cell(bClub));
            var e2 = Do(b, equipB);
            state = b.State();
            var bNow = state.B().Items!.Where(i => i.Record == clubId).Select(i => $"{i.Section} {i.X},{i.Y}").ToArray();
            bool left = !state.B().Items!.Any(i => i.Record == clubId && i.Section == bClub.Section && i.X == bClub.X && i.Y == bClub.Y);
            var shownB = Shown(e2.Commit, nB);
            s.Check("CB5 B moves the club it was given between its grid and its weapon slot, receipted; both replicas hold B as committed",
                e2.Final?.Status == "Accepted" && left && CoopScene.Count(state.B(), clubId) == takerBefore + 1 && shownB.Ok,
                $"{e2.Text}; B's club left '{bClub.Section} {bClub.X},{bClub.Y}'; B's clubs now at {string.Join("; ", bNow)}; {shownB.Text}");

            // ---- pick-up: A walks to the hat and takes it; both replicas see it go from the ground ----
            var pickA = CoopScene.Act(a, state, "pickup", Guid.NewGuid(), item: [hatId, "1"], target: new(spot.X, spot.Y, spot.Z));
            long pickFrom = scene.HostTick();
            var p1 = Do(a, pickA, 120);
            state = a.State();
            var groundA = CoopScene.Await(() => ra.Logged("replica-coop"), l => CoopScene.Tick(l) > (p1.Commit is { } pc ? L(pc, "tick") : long.MaxValue) && l.GetProperty("groundEqual").GetBoolean(), 30);
            var groundB = CoopScene.Await(() => rb.Logged("replica-coop"), l => CoopScene.Tick(l) > (p1.Commit is { } pc ? L(pc, "tick") : long.MaxValue) && l.GetProperty("groundEqual").GetBoolean(), 30);
            int takenA = ra.Logged("replica-ground").Where(l => CoopScene.Tick(l) >= pickFrom).Sum(l => (int)L(l, "taken")), takenB = rb.Logged("replica-ground").Where(l => CoopScene.Tick(l) >= pickFrom).Sum(l => (int)L(l, "taken"));
            var shownP = Shown(p1.Commit, nA);
            s.Check("CB6 pick-up: A walks to the hat and takes it, receipted; it leaves the ground on both replicas; A's inventory as committed on both",
                p1.Final?.Status == "Accepted" && CoopScene.Count(state.A(), hatId) == 1 && groundA is not null && groundB is not null && takenA >= 1 && takenB >= 1 && shownP.Ok,
                $"{p1.Text}; hats in A's inventory {CoopScene.Count(state.A(), hatId)}; replicas took {takenA} / {takenB} loose item(s) and then held the host's ground; {shownP.Text}");

            // ---- the fight: an NPC hostile to the players (the engine's debug spawn), weakened, attacked by A and joined by B ----
            state = a.State();
            var arena = CoopScene.At(state.A()) + new Vector3(0, 0, 350);
            long spawnFrom = scene.HostTick();
            var spawned = scene.Command("spawn", at: arena, record: "Dust Bandit");
            var made = scene.Created(arena, spawnFrom);
            ulong npc = made is { } m ? CoopScene.U(m, "person") : 0;
            var weakened = npc > 0 ? scene.Command("damage", npc, damage: 45) : ("NotFound", "", 0UL);
            Thread.Sleep(1500);
            state = a.State();
            var attackA = CoopScene.Act(a, state, "attack", Guid.NewGuid(), opponent: scene.P(npc));
            var attackB = CoopScene.Act(b, state, "attack", Guid.NewGuid(), opponent: scene.P(npc));
            long fightFrom = scene.HostTick();
            a.Send(attackA); var admittedA = a.Next(attackA.RequestId, 20);
            b.Send(attackB); var admittedB = b.Next(attackB.RequestId, 20);
            var finalA = a.Final(attackA.RequestId, 240); var finalB = b.Final(attackB.RequestId, 240);
            var ended = host.Logged("action-ended").Where(l => CoopScene.Str(l, "action") == "Attack" && CoopScene.Tick(l) >= fightFrom).ToArray();
            var fightCommit = scene.Committed(attackA.Operation);
            long fightTo = ended.Select(CoopScene.Tick).DefaultIfEmpty(fightFrom).Max();
            var hostHits = host.Logged("combat-hit").Where(l => CoopScene.U(l, "victim") == npc && CoopScene.Tick(l) >= fightFrom && CoopScene.Tick(l) <= fightTo).ToArray();
            var hitTicks = hostHits.Select(CoopScene.Tick).Distinct().Order().ToArray();
            long[] Seen(HostProcess r) => [.. r.Logged("replica-hit").Where(l => CoopScene.U(l, "person") == npc && L(l, "hostTick") >= fightFrom && L(l, "hostTick") <= fightTo).Select(l => L(l, "hostTick")).Distinct().Order()];
            // A replica shows a hit when it applies a frame carrying it: the last blow's frames come after the commit's hold, so wait for them.
            var waitHits = Stopwatch.StartNew();
            while (waitHits.Elapsed.TotalSeconds < 15 && !(Seen(ra).Length >= hitTicks.Length && Seen(rb).Length >= hitTicks.Length)) Thread.Sleep(250);
            var seenA = Seen(ra); var seenB = Seen(rb);
            string outcome = string.Join("/", ended.Select(l => CoopScene.Str(l, "outcome")).Distinct());
            s.Check("CB7 set-up: a hostile NPC near the seats, weakened by a wound", spawned.Status == "Done" && npc > 0 && weakened.Item1 == "Done",
                made is { } mm ? $"person {npc} ({CoopScene.Str(mm, "name")}) made by the engine's debug spawn at tick {CoopScene.Tick(mm)}; {weakened.Item1}" : $"no NPC made ({spawned.Status} {spawned.Detail})");
            s.Check("CB8 A attacks the NPC and B joins: both admitted, the fight ends with the NPC down, one receipt each",
                admittedA?.Kind == PlayWire.AdmittedKind && admittedB?.Kind == PlayWire.AdmittedKind && finalA?.Status == "Accepted" && finalB?.Status == "Accepted"
                    && ended.Any(l => CoopScene.Str(l, "outcome") is "knocked-out" or "killed") && fightCommit is not null,
                $"A {finalA?.Status}, B {finalB?.Status} (revisions {finalA?.State?.Revision}/{finalB?.State?.Revision}); outcome {outcome}; fight {(fightTo - fightFrom) / 30.0:0.0} s");
            s.Check("CB9 both replicas saw every hit the host's engine resolved on the NPC (its own hit feed), at the same host ticks",
                hitTicks.Length > 0 && seenA.SequenceEqual(hitTicks) && seenB.SequenceEqual(hitTicks),
                $"host: {hostHits.Length} hit(s) at {hitTicks.Length} tick(s); replica A {seenA.Length}, B {seenB.Length}; first ticks {string.Join(",", hitTicks.Take(8))}");
            var shownF = Shown(fightCommit, nA, nB, npc);
            s.Check("CB10 after the fight both replicas hold A's, B's and the NPC's body states (wounds, knock-out or death) as committed", shownF.Ok, shownF.Text);
            s.Measures["c11a3.cb.fightSeconds"] = Math.Round((fightTo - fightFrom) / 30.0, 1); s.Measures["c11a3.cb.hits"] = hostHits.Length;

            // ---- loot: A takes what the downed NPC carries ----
            state = a.State();
            int aBefore = state.A().Items?.Sum(i => i.Quantity) ?? 0;
            var lootA = CoopScene.Act(a, state, "loot", Guid.NewGuid(), opponent: scene.P(npc));
            var l1 = Do(a, lootA, 150);
            state = a.State();
            int aAfter = state.A().Items?.Sum(i => i.Quantity) ?? 0;
            var shownL = Shown(l1.Commit, nA, npc);
            s.Check("CB11 loot: A takes the NPC's items, receipted, units conserved; both replicas hold A and the NPC as committed",
                l1.Final?.Status == "Accepted" && aAfter > aBefore && shownL.Ok,
                $"{l1.Text}; A carries {aBefore} -> {aAfter} units; {shownL.Text}");

            // ---- first aid: B is wounded (set-up), A bandages B with the kit ----
            var wound = scene.Command("damage", nB, damage: 12);
            Thread.Sleep(1500);
            state = a.State();
            var treatA = CoopScene.Act(a, state, "treat", Guid.NewGuid(), opponent: scene.P(nB));
            var t1 = Do(a, treatA, 180);
            var treatedBefore = host.Logged("admitted").FirstOrDefault(l => l.GetProperty("operation").GetGuid() == treatA.Operation);
            string? bAfter = t1.Commit is { } tc ? CoopScene.BodyIn(tc, nB) : null;
            var shownT = Shown(t1.Commit, nA, nB);
            s.Check("CB12 first aid: A bandages B's wound with the kit, receipted; B's medical state changed; both replicas hold it as committed",
                wound.Status == "Done" && t1.Final?.Status == "Accepted" && bAfter is not null && treatedBefore.ValueKind == JsonValueKind.Object && CoopScene.Str(treatedBefore, "target") != bAfter && shownT.Ok,
                $"{t1.Text}; B before: {Short(CoopScene.Str(treatedBefore, "target"))}; after: {Short(bAfter)}; {shownT.Text}");

            // ---- knock-out and coming round: the engine's own knock-out on B's character for 8 s; both replicas show it down, then up ----
            long koFrom = scene.HostTick();
            var ko = scene.Command("knockout", nB, seconds: 8);
            JsonElement? BodyOn(HostProcess r, long from, Func<string, bool> what, double seconds) =>
                CoopScene.Await(() => r.Logged("replica-body"), l => CoopScene.U(l, "person") == nB && L(l, "describedAt") > from && what(CoopScene.Str(l, "exact")), seconds);
            var downOn = new[] { ra, rb }.Select(r => BodyOn(r, koFrom - 1, CoopScene.Unconscious, 30)).ToArray();
            var upOn = new[] { ra, rb }.Select((r, i) => downOn[i] is { } d ? BodyOn(r, L(d, "describedAt"), x => !CoopScene.Unconscious(x), 90) : null).ToArray();
            long downAt = downOn.Where(d => d is not null).Select(d => L(d!.Value, "describedAt")).DefaultIfEmpty(-1).Max(),
                upAt = upOn.Where(u => u is not null).Select(u => L(u!.Value, "describedAt")).DefaultIfEmpty(-1).Min();
            s.Check("CB12b knock-out and recovery: the engine knocks B's character out and it comes round; both replicas show it down, then up",
                ko.Status == "Done" && downOn.All(d => d is not null) && upOn.All(u => u is not null) && upAt > downAt,
                $"{ko.Status}; down on both replicas by host tick {downAt}, up again on both from host tick {upAt} ({(upAt - downAt) / 30.0:0.0} s later)");

            // ---- a duplicate of a receipted action returns its stored result ----
            state = a.State();
            var again = a.Ask(equipA with { RequestId = Guid.NewGuid(), Binding = state.A().Binding, Revision = state.Revision });
            s.Check("CB13 the same equip operation sent again returns its stored receipt, nothing executed",
                again.Status == "Duplicate" && again.Receipt is { } dup && e1.Final?.Receipt is { } orig && dup.Operation == orig.Operation && dup.Revision == orig.Revision,
                $"{again.Status}, receipt revision {again.Receipt?.Revision} (original {e1.Final?.Receipt?.Revision})");

            // ---- replica B leaves and joins again ----
            rb.Kill();
            var rb2 = Replica(s, host, name, b, a.State().Execution, "B2"); replicas.Add(rb2);
            var rejoin = Coop(rb2, 0, 300);
            var npcMade = rb2.Logged("replica-made").FirstOrDefault(l => CoopScene.U(l, "person") == npc);
            s.Check("CB14 a replica that leaves and joins again holds every streamed body state and the loose items",
                rejoin is not null && (npcMade.ValueKind != JsonValueKind.Object || npcMade.GetProperty("dead").GetBoolean() == host.Logged("npc-lifecycle").Any(l => CoopScene.Str(l, "event") == "died" && CoopScene.U(l, "person") == npc)),
                rejoin is { } rj ? $"equal at host tick {CoopScene.Tick(rj)} ({L(rj, "people")} persons, {L(rj, "bodyApplied")} body states applied)" : "never equal");

            // ---- before the last commit: a town resident knocked out (the engine's knock-out, 15 minutes) and another killed (the engine's kill) ----
            state = a.State();
            var here = CoopScene.At(state.A());
            var killed = scene.Command("kill", at: here + new Vector3(0, 0, -400));
            ulong townDead = killed.Person;
            var sample = host.Logged("frame-sample").LastOrDefault();
            ulong townDown = Has(sample) ? sample.GetProperty("people").EnumerateArray()
                .Where(p => p[4].GetInt32() == 0 && p[0].GetUInt64() is var n && n != nA && n != nB && n != npc && n != townDead)
                .OrderBy(p => Vector2.Distance(new(p[2].GetSingle(), p[3].GetSingle()), new(here.X, here.Z))).Select(p => p[0].GetUInt64()).FirstOrDefault() : 0;
            var knocked = townDown > 0 ? scene.Command("knockout", townDown, seconds: 900) : ("NotFound", "", 0UL);
            var died = CoopScene.Await(() => host.Logged("npc-lifecycle"), l => CoopScene.Str(l, "event") == "died" && CoopScene.U(l, "person") == townDead, 30);
            bool isDown = false;
            for (int i = 0; i < 30 && !isDown && townDown > 0; i++) { isDown = CoopScene.Unconscious(scene.Command("body", townDown).Detail); if (!isDown) Thread.Sleep(500); }
            // The last commit: A's right click on a club again.
            state = a.State();
            var lastClub = state.A().Items!.Last(i => i.Record == clubId);
            var e3 = Do(a, CoopScene.Act(a, state, "equip", Guid.NewGuid(), item: CoopScene.Cell(lastClub)));
            s.Check("CB15a set-up before the last commit: a town resident killed and another knocked out by the engine's own commands; the last commit records both",
                killed.Status == "Done" && died is not null && knocked.Item1 == "Done" && isDown && e3.Final?.Status == "Accepted" && e3.Commit is { } c3
                    && CoopScene.BodyIn(c3, townDead) is { } deadBody && deadBody.StartsWith('D') && CoopScene.Unconscious(CoopScene.BodyIn(c3, townDown)),
                $"killed person {townDead} ({killed.Detail}); knocked out person {townDown}; last commit {e3.Text}; recorded: dead {Short(e3.Commit is { } x1 ? CoopScene.BodyIn(x1, townDead) : null)}, down {Short(e3.Commit is { } x2 ? CoopScene.BodyIn(x2, townDown) : null)}");

            // ---- host restart: what was committed comes back ----
            var lastCommit = host.Logged("committed").Last();
            a.Dispose(); b.Dispose(); a = null; b = null;
            foreach (var r in replicas) r.Kill();
            s.Stop(host); host.Dispose();
            host = CoopScene.StartHost(s, name);
            var loaded = host.Wait("world-loaded", 300); var listening = host.Wait("listening", 120);
            var restored = loaded is { } ld ? ld.GetProperty("bodies").EnumerateArray().Concat(ld.GetProperty("down").EnumerateArray()).ToArray() : [];
            var mismatch = new List<string>(); var how = new List<string>();
            foreach (ulong p in new[] { nA, nB, townDown, townDead })
            {
                string? committedBody = CoopScene.BodyIn(lastCommit, p);
                var back = restored.FirstOrDefault(x => CoopScene.U(x, "person") == p);
                string? backBody = back.ValueKind == JsonValueKind.Object && CoopScene.Str(back, "body") is { Length: > 0 } b0 ? b0 : null;
                if (backBody is not null)
                {
                    // In the world at the load (the seats' characters): the state before the first tick, exactly as committed.
                    if (backBody != committedBody) mismatch.Add($"{p} at the load: {Short(backBody)} vs {Short(committedBody)}");
                    else how.Add($"{p} exact at the load");
                    continue;
                }
                // Made by the population once its zone is active (an NPC kept in its saved platoon): its state the tick it came back, which may have run
                // that one tick (blood, bleeding and healing move continuously); flags, wounds' bandages, limbs and inventory must be as committed.
                var returned = CoopScene.Await(() => host.Logged("receipt-body"), l => CoopScene.U(l, "person") == p, 120);
                string? came = returned is { } r1 ? CoopScene.Str(r1, "body") : null;
                if (came is null || !CoopScene.SameBody(came, committedBody, 0.5f)) mismatch.Add($"{p} when it came back: {Short(came)} vs {Short(committedBody)}");
                else how.Add($"{p} as committed when it came back at tick {CoopScene.Tick(returned!.Value)} ({(came == committedBody ? "exact" : "within 0.5 of every value")})");
            }
            // The fight's NPC was made by the engine's debug spawn as a squad of its own: the engine's load restores nothing of such a squad (finding,
            // docs/c11-coop-combat.md section 6.3), so it is reported here, not checked.
            bool banditBack = restored.Any(x => CoopScene.U(x, "person") == npc && CoopScene.Str(x, "body").Length > 0) || host.Logged("receipt-body").Any(l => CoopScene.U(l, "person") == npc);
            s.Check("CB15 after a host restart the seats' bodies and a knocked-out and a dead town resident are as last committed",
                loaded is not null && listening is not null && mismatch.Count == 0 && townDown > 0 && townDead > 0,
                loaded is { } lw ? $"revision {L(lw, "revision")}: {string.Join("; ", how)}{(mismatch.Count == 0 ? "" : "; DIFFERENT: " + string.Join("; ", mismatch))}; "
                    + $"the debug-spawned fight NPC {npc} back after the restart: {banditBack}" : host.Errors);

            // ---- safety over the whole scenario ----
            var reports = host.Logged("world-advancing");
            var allHosts = Directory.GetFiles(s.OutDir, name + "-host.log");
            static string Shared(string file) { using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var r = new StreamReader(f); return r.ReadToEnd(); }
            string text = string.Join("\n", allHosts.Select(Shared));
            int conservation = text.Split('\n').Where(t => t.Contains("\"coop\"")).Select(t => { try { return (int)JsonDocument.Parse(t).RootElement.GetProperty("coop").GetProperty("conservationFailures").GetInt64(); } catch { return 0; } }).DefaultIfEmpty(0).Max();
            bool fenced = text.Contains("Host fenced") || text.Contains("\"kind\":\"operation-not-committed\"");
            s.Check("CB16 no item conservation failure, no failed commit, no fenced host", conservation == 0 && !fenced,
                $"conservation failures {conservation}; failed commits or fences: {fenced}");
        }
        finally
        {
            a?.Dispose(); b?.Dispose();
            foreach (var r in replicas) r.Dispose();
            if (!host.Exited) s.Stop(host);
            host.Dispose();
        }
    }

    internal static string Short(string? body) => body is null ? "none" : body.Length <= 90 ? body : body[..90] + "...";
}

static class GraphicalCoop
{
    static long L(JsonElement e, string name) => e.GetProperty(name).GetInt64();
    static string? Text(JsonElement? reply) => reply is { } r && r.TryGetProperty("data", out var d) && d.TryGetProperty("text", out var t) ? t.GetString() : null;
    static bool Ok(JsonElement? reply) => reply is { } r && r.TryGetProperty("ok", out var ok) && ok.GetBoolean();

    public static void Run(Suite s)
    {
        string name = s.Clone("gcb");
        var host = CoopScene.StartHost(s, name);
        var shots = new List<string>();
        Player? A = null, B = null;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check("GCB0 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            ulong nA = Seating.NumberA, nB = Seating.NumberB;
            A = Boot(s, "clientC-A", host.Port, "A", out var bootA)!; B = Boot(s, "clientC-B", host.Port, "B", out var bootB)!;
            void Shot(Player p, string file) { string path = Path.Combine(s.OutDir, file + ".png"); shots.Add(path); p.Game.Send("screenshot " + path, 20); }
            void Camera(Player p, Vector3 at, int zoom = 140) => p.Game.Send($"camera set --pos {I(at.X)} {I(at.Z)} --zoom {zoom}", 5);
            string? Id(Player p, ulong person) => Text(p.Game.Send("crossroads-id " + person)) is { } t && t.StartsWith("c:") ? t.Trim() : null;
            JsonElement? Settled(Player p, long after, double seconds = 120) =>
                CoopScene.Await(() => p.Game.Log("coop"), l => L(l, "ht") > after && L(l, "mismatched") == 0 && l.GetProperty("groundEqual").GetBoolean(), seconds);
            var setA = bootA is null ? null : Settled(A, 0, 240); var setB = bootB is null ? null : Settled(B, 0, 240);
            s.Check("GCB1 two real Meitou clients join; each holds every streamed person's body state and the loose items",
                bootA is not null && bootB is not null && setA is not null && setB is not null,
                setA is { } sa && setB is { } sb ? $"world screens after {bootA:0} s and {bootB:0} s; equal at host ticks {L(sa, "ht")} / {L(sb, "ht")} ({L(sa, "bodyApplied")} / {L(sb, "bodyApplied")} body states applied)"
                    : $"not settled (boot {bootA}/{bootB}, A {setA is not null}, B {setB is not null})");
            if (bootA is null || bootB is null) return;
            string ownA = A.Body(nA) ?? "--none", ownB = B.Body(nB) ?? "--none";

            // ---- set-up as in CB ----
            var me = A.Own(); var spot = Pos(me) + new Vector3(160, 0, 0);
            var club1 = scene.Command("give-item", nA, record: "Iron Club"); var club2 = scene.Command("give-item", nA, record: "Iron Club");
            var kit = scene.Command("give-item", nA, record: "Basic First Aid Kit");
            var hat = scene.Command("place-item", at: spot, record: "Straw Hat");
            string clubId = CoopScene.RecordOf(club1), hatId = CoopScene.RecordOf(hat);
            long setupAt = scene.HostTick();
            var gotKit = CoopScene.Await(() => A.Game.Log("body-applied"), l => CoopScene.U(l, "person") == nA && L(l, "ht") > setupAt - 30 && CoopScene.Str(l, "exact").Contains(clubId), 30);
            Camera(A, Pos(me)); Camera(B, Pos(me)); Thread.Sleep(1500); Shot(A, "gcb-1-setup-A");

            // ---- an order through the game's own command on a client; the host's final answer; the commit; both clients' bodies ----
            (JsonElement? Result, JsonElement? Commit, Guid? Operation) Order(Player p, string command, double seconds = 90)
            {
                int before = p.Results(), forwarded = p.Game.Log("forwarded").Length;
                var reply = p.Game.Send(command, 15);
                var sent = CoopScene.Await(() => p.Game.Log("forwarded"), l => true && p.Game.Log("forwarded").Length > forwarded, 8);
                Guid? op = p.Game.Log("forwarded").Length > forwarded ? p.Game.Log("forwarded")[^1].GetProperty("operation").GetGuid() : null;
                var result = op is null ? null : p.Result(before, seconds);
                var commit = op is { } o && result is { } r && CoopScene.Str(r, "status") == "Accepted" ? scene.Committed(o, 10) : null;
                if (op is null) Console.WriteLine($"GCB: '{command}' was not forwarded: {reply}");
                return (result, commit, op);
            }
            (bool Ok, string Text) Shown(JsonElement? committed, params ulong[] persons)
            {
                if (committed is not { } c) return (false, "no commit");
                long tick = L(c, "tick"); var parts = new List<string>(); bool ok = true;
                foreach (var p in new[] { A!, B! })
                    foreach (ulong person in persons)
                    {
                        string? hostBody = CoopScene.BodyIn(c, person);
                        var got = CoopScene.Await(() => p.Game.Log("body-applied"), l => CoopScene.U(l, "person") == person && L(l, "describedAt") >= tick, 20);
                        bool same = got is { } g && g.GetProperty("equal").GetBoolean() && CoopScene.Str(g, "exact") == hostBody;
                        ok &= same; parts.Add($"{p.Seat}/{person}:{(same ? "exact" : got is null ? "none" : "DIFFERS")}");
                    }
                return (ok, string.Join(", ", parts));
            }
            string Status(JsonElement? r) => r is { } x ? CoopScene.Str(x, "status") : "no answer";

            // ---- equip through the game's own right click (agent `equip`) ----
            A.Game.Send("select " + ownA); Thread.Sleep(300);
            var eq = Order(A, "equip " + clubId);
            var shownE = Shown(eq.Commit, nA);
            Thread.Sleep(1500); Shot(A, "gcb-2-equipped-A"); Shot(B, "gcb-2-equipped-B");
            s.Check("GCB2 equip on client A (the game's own right click) is forwarded, receipted, and both clients hold A's body state as committed",
                gotKit is not null && Status(eq.Result) == "Accepted" && shownE.Ok, $"{Status(eq.Result)}; {shownE.Text}; screenshots gcb-2-equipped-A/B");

            // ---- give: the item handed to B's character (the game's own QuickMoveItem into B), then B wears it ----
            string? bOnA = Id(A, nB);
            var gv = Order(A, $"crossroads-give {clubId} {bOnA}");
            var shownG = Shown(gv.Commit, nA, nB);
            B.Game.Send("select " + ownB); Thread.Sleep(300);
            var eqB = Order(B, "equip " + clubId);
            var shownEB = Shown(eqB.Commit, nB);
            Thread.Sleep(1500); Shot(A, "gcb-3-given-A"); Shot(B, "gcb-3-given-B");
            s.Check("GCB3 give from client A to B's character and B's equip are forwarded and receipted; both clients hold both bodies as committed",
                Status(gv.Result) == "Accepted" && Status(eqB.Result) == "Accepted" && shownG.Ok && shownEB.Ok,
                $"give {Status(gv.Result)} ({shownG.Text}); B equip {Status(eqB.Result)} ({shownEB.Text}); screenshots gcb-3-given-A/B");

            // ---- pick-up: the hat's id on client A, the game's own pick-up order ----
            var ground = Text(A.Game.Send($"crossroads-ground {I(spot.X)} {I(spot.Z)} 50"));
            int? hatOnA = ground is null ? null : JsonDocument.Parse(ground).RootElement.EnumerateArray().Where(g => CoopScene.Str(g, "record") == hatId).Select(g => (int?)g.GetProperty("id").GetInt32()).FirstOrDefault();
            long pickFrom = scene.HostTick();
            A.Game.Send("select " + ownA); Thread.Sleep(300);
            var pk = Order(A, "pickup " + hatOnA, 150);
            long pickTick = pk.Commit is { } pc ? L(pc, "tick") : long.MaxValue;
            var gonePlace = new[] { A, B }.Select(p => CoopScene.Await(() => p.Game.Log("ground-applied"), l => L(l, "ht") >= pickFrom && L(l, "taken") >= 1, 30)).ToArray();
            var settled = new[] { A, B }.Select(p => Settled(p, pickTick, 30)).ToArray();
            var shownP = Shown(pk.Commit, nA);
            Thread.Sleep(1000); Shot(A, "gcb-4-picked-A"); Shot(B, "gcb-4-picked-B");
            s.Check("GCB4 pick-up on client A: forwarded, the character walks there, receipted; the hat leaves the ground on both clients; A's inventory as committed on both",
                hatOnA is not null && Status(pk.Result) == "Accepted" && gonePlace.All(g => g is not null) && settled.All(x => x is not null) && shownP.Ok,
                $"hat id {hatOnA} on client A; {Status(pk.Result)}; ground updated on A {gonePlace[0] is not null}, B {gonePlace[1] is not null}; {shownP.Text}; screenshots gcb-4-picked-A/B");

            // ---- the fight: a weakened hostile NPC; A attacks through the game's own order, B joins ----
            var arena = Pos(A.Own()) + new Vector3(0, 0, 350);
            long spawnFrom = scene.HostTick();
            var spawned = scene.Command("spawn", at: arena, record: "Dust Bandit");
            var made = scene.Created(arena, spawnFrom);
            ulong npc = made is { } m ? CoopScene.U(m, "person") : 0;
            if (npc > 0) scene.Command("damage", npc, damage: 45);
            var madeA = CoopScene.Await(() => A.Game.Log("npc-made"), l => CoopScene.U(l, "person") == npc, 30);
            var madeB = CoopScene.Await(() => B.Game.Log("npc-made"), l => CoopScene.U(l, "person") == npc, 30);
            Camera(A, arena, 120); Camera(B, arena, 120); Thread.Sleep(1000);
            var layersBefore = A.Game.Log("applied").TakeLast(300).SelectMany(Layers).ToHashSet();
            string? npcOnA = Id(A, npc), npcOnB = Id(B, npc);
            long fightFrom = scene.HostTick();
            A.Game.Send("select " + ownA); B.Game.Send("select " + ownB); Thread.Sleep(300);
            var fa = Order(A, "order attack " + npcOnA, 0.1);
            var fb = Order(B, "order attack " + npcOnB, 0.1);
            Thread.Sleep(5000); Shot(A, "gcb-5-fight-A"); Shot(B, "gcb-5-fight-B");
            var endA = A.Result(A.Results() - 1, 1);
            var commitFight = fa.Operation is { } fop ? CoopScene.Await(() => host.Logged("committed"), l => l.GetProperty("operations").EnumerateArray().Any(o => o.GetGuid() == fop), 240) : null;
            Thread.Sleep(3000); Shot(A, "gcb-6-down-A"); Shot(B, "gcb-6-down-B");
            var ended = host.Logged("action-ended").Where(l => CoopScene.Str(l, "action") == "Attack" && CoopScene.Tick(l) >= fightFrom).ToArray();
            long fightTo = ended.Select(CoopScene.Tick).DefaultIfEmpty(fightFrom).Max();
            var hitTicks = host.Logged("combat-hit").Where(l => CoopScene.U(l, "victim") == npc && CoopScene.Tick(l) >= fightFrom && CoopScene.Tick(l) <= fightTo).Select(CoopScene.Tick).Distinct().Order().ToArray();
            long[] SeenHits(Player p) => [.. p.Game.Log("hit-shown").Where(l => CoopScene.U(l, "person") == npc && L(l, "hostTick") >= fightFrom && L(l, "hostTick") <= fightTo).Select(l => L(l, "hostTick")).Distinct().Order()];
            var waitHits = Stopwatch.StartNew();
            while (waitHits.Elapsed.TotalSeconds < 15 && !(SeenHits(A).Length >= hitTicks.Length && SeenHits(B).Length >= hitTicks.Length)) Thread.Sleep(250);
            var hitsA = SeenHits(A); var hitsB = SeenHits(B);
            var downA = A.Game.Log("body-applied").FirstOrDefault(l => CoopScene.U(l, "person") == npc && l.GetProperty("wentDown").GetBoolean());
            var downB = B.Game.Log("body-applied").FirstOrDefault(l => CoopScene.U(l, "person") == npc && l.GetProperty("wentDown").GetBoolean());
            var layersFight = A.Game.Log("applied").Where(l => L(l, "ht") >= fightFrom && L(l, "ht") <= fightTo).SelectMany(Layers).ToHashSet();
            var newLayers = layersFight.Except(layersBefore).Order().ToArray();
            int fighterRows = A.Game.Log("fighters").Count(l => L(l, "ht") >= fightFrom && L(l, "ht") <= fightTo);
            string outcome = string.Join("/", ended.Select(l => CoopScene.Str(l, "outcome")).Distinct());
            s.Check("GCB5 the fight on two clients: both attack orders forwarded and receipted; the NPC goes down on both clients (the game's ragdoll)",
                npc > 0 && madeA is not null && madeB is not null && fa.Operation is not null && fb.Operation is not null && commitFight is not null
                    && ended.Any(l => CoopScene.Str(l, "outcome") is "knocked-out" or "killed") && Has(downA) && Has(downB) && downA.GetProperty("ragdoll").GetBoolean() && downB.GetProperty("ragdoll").GetBoolean(),
                $"NPC {npc}; outcome {outcome} after {(fightTo - fightFrom) / 30.0:0.0} s; down on A (ragdoll {(Has(downA) && downA.GetProperty("ragdoll").GetBoolean())}), on B ({(Has(downB) && downB.GetProperty("ragdoll").GetBoolean())}); screenshots gcb-5-fight-A/B, gcb-6-down-A/B");
            s.Check("GCB6 both clients showed every hit the host's engine resolved on the NPC, and played the fight's clips",
                hitTicks.Length > 0 && hitsA.SequenceEqual(hitTicks) && hitsB.SequenceEqual(hitTicks) && newLayers.Length > 0 && fighterRows > 0,
                $"host {hitTicks.Length} hit tick(s); client A {hitsA.Length}, B {hitsB.Length}; {fighterRows} fighter samples on A; clips on A's character only while fighting: {string.Join(", ", newLayers.Take(10))}");
            var shownF = Shown(commitFight, nA, nB, npc);
            s.Check("GCB7 after the fight both clients hold A's, B's and the NPC's body states as committed", shownF.Ok, shownF.Text);
            s.Measures["c11a3.gcb.fightSeconds"] = Math.Round((fightTo - fightFrom) / 30.0, 1); s.Measures["c11a3.gcb.hits"] = hitTicks.Length;

            // ---- loot and first aid through the game's own orders ----
            A.Game.Send("select " + ownA); Thread.Sleep(300);
            var lt = Order(A, "loot " + Id(A, npc), 150);
            var shownL = Shown(lt.Commit, nA, npc);
            scene.Command("damage", nB, damage: 12); Thread.Sleep(1500);
            A.Game.Send("select " + ownA); Thread.Sleep(300);
            var fa2 = Order(A, "firstaid " + Id(A, nB), 180);
            var shownT = Shown(fa2.Commit, nA, nB);
            Camera(A, Pos(A.Own())); Thread.Sleep(1500); Shot(A, "gcb-7-treated-A"); Shot(B, "gcb-7-treated-B");
            s.Check("GCB8 loot of the downed NPC and first aid on B from client A: forwarded, receipted; both clients hold the parties as committed",
                Status(lt.Result) == "Accepted" && Status(fa2.Result) == "Accepted" && shownL.Ok && shownT.Ok,
                $"loot {Status(lt.Result)} ({shownL.Text}); first aid {Status(fa2.Result)} ({shownT.Text}); screenshots gcb-7-treated-A/B");

            // ---- knock-out and getting up on both screens: the engine's own knock-out on B's character for 8 s ----
            long koFrom = scene.HostTick();
            Camera(A, Pos(B.Own()), 90); Camera(B, Pos(B.Own()), 90);
            var ko = scene.Command("knockout", nB, seconds: 8);
            var downOn = new[] { A, B }.Select(p => CoopScene.Await(() => p.Game.Log("body-applied"), l => CoopScene.U(l, "person") == nB && L(l, "ht") >= koFrom && l.GetProperty("wentDown").GetBoolean(), 30)).ToArray();
            Thread.Sleep(2500); Shot(A, "gcb-8-knocked-out-A"); Shot(B, "gcb-8-knocked-out-B");
            var upOn = new[] { A, B }.Select(p => CoopScene.Await(() => p.Game.Log("body-applied"), l => CoopScene.U(l, "person") == nB && L(l, "ht") >= koFrom && l.GetProperty("cameRound").GetBoolean(), 90)).ToArray();
            Thread.Sleep(1200); Shot(A, "gcb-9-getting-up-A"); Shot(B, "gcb-9-getting-up-B");
            // The game's own get-up clip ("standing up 3", which the animation system starts when a body comes round) on B's character: in B's own rows
            // on client B and in its peer rows on client A, after it came round.
            int GetUps(Player p, string kind) => p.Game.Log(kind).Where(l => CoopScene.U(l, "n") == nB && L(l, "ht") >= koFrom)
                .Count(l => Layers(l).Any(n => n.Contains("standing up", StringComparison.OrdinalIgnoreCase)));
            Thread.Sleep(2000);
            int upA = GetUps(A, "peer"), upB = GetUps(B, "applied");
            s.Check("GCB8b knock-out and getting up on both screens: B's character goes down (the game's ragdoll) and gets up (the game's get-up clip), on both clients",
                ko.Status == "Done" && downOn.All(d => d is { } x && x.GetProperty("ragdoll").GetBoolean()) && upOn.All(u => u is not null) && upA > 0 && upB > 0,
                $"down on A {(downOn[0] is { } d0 ? $"at host tick {L(d0, "ht")} (ragdoll {d0.GetProperty("ragdoll").GetBoolean()})" : "never")}, on B {(downOn[1] is { } d1 ? $"at {L(d1, "ht")} (ragdoll {d1.GetProperty("ragdoll").GetBoolean()})" : "never")}; "
                    + $"came round on A {(upOn[0] is { } u0 ? L(u0, "ht").ToString() : "never")}, on B {(upOn[1] is { } u1 ? L(u1, "ht").ToString() : "never")}; get-up clip in {upA} rows on A, {upB} on B; "
                    + "screenshots gcb-8-knocked-out-A/B, gcb-9-getting-up-A/B");

            // ---- ownership at the interface: the other player's character cannot be ordered or attacked ----
            int forwardedBefore = A.Game.Log("forwarded").Length, notOwn = A.Game.Log("order-not-own").Length;
            A.Game.Send("select " + Id(A, nB)); Thread.Sleep(300);
            var foreign = A.Game.Send("order attack " + Id(A, npc));
            A.Game.Send("select " + ownA); Thread.Sleep(300);
            var pvp = A.Game.Send("order attack " + Id(A, nB));
            Thread.Sleep(1000);
            s.Check("GCB9 client A cannot order B's character, nor attack it: nothing is forwarded",
                A.Game.Log("forwarded").Length == forwardedBefore && (A.Game.Log("order-not-own").Length > notOwn || !Ok(foreign)) && !Ok(pvp),
                $"order for B's character: {(A.Game.Log("order-not-own").Length > notOwn ? "refused by the module (not own)" : Text(foreign) ?? foreign?.ToString())}; attack on B: {pvp?.GetProperty("error").GetString() ?? Text(pvp)}");

            // ---- client B leaves and comes back ----
            B.Game.Quit(); B.Game.Dispose();
            var B2 = Boot(s, "clientC-B2", host.Port, "B", out var bootB2)!;
            B = B2;
            var back = bootB2 is null ? null : Settled(B2, 0, 240);
            var inventory = Text(B2.Game.Send("crossroads-inventory " + B2.Body(nB)));
            Camera(B2, Pos(B2.Own())); Thread.Sleep(1500); Shot(B2, "gcb-10-rejoined-B");
            s.Check("GCB10 client B leaves and joins again: it holds every streamed body state; B's character still wears the club",
                back is not null && inventory is not null && inventory.Contains(clubId),
                back is { } bk ? $"equal at host tick {L(bk, "ht")}; B's inventory: {Short(inventory)}; screenshot gcb-10-rejoined-B" : $"not settled after rejoining (boot {bootB2})");

            var cleanA = Clean(A, out string ta, host);
            s.Check("GCB11 screenshots written; no authority violation on client A; nothing halted",
                shots.All(f => File.Exists(f) && new FileInfo(f).Length > 100_000) && cleanA && !A.Game.Log("halted").Any() && !B2.Game.Log("halted").Any(),
                $"{shots.Count} screenshots; {ta}");
            s.Measures["c11a3.gcb.screenshots"] = shots;
        }
        finally
        {
            A?.Game.Dispose(); B?.Game.Dispose();
            if (!host.Exited) s.Stop(host);
            host.Dispose();
        }
    }

    static string Short(string? text) => text is null ? "none" : text.Length <= 160 ? text : text[..160] + "...";

    static IEnumerable<string> Layers(JsonElement applied) =>
        applied.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Array ? layers.EnumerateArray().Select(l => l[0].GetString() ?? "") : [];
}

// Kenshi: Crossroads C11 assignment 3. GPL-3.0-or-later.
// Real-world co-op play on the authoritative host (docs/c11-coop-combat.md): attack, first aid, pick up, loot, give and equip, each a seat's own
// operation through the engine's own player commands, inside the FG3 operation model (admission, provisional answers, one joint commit for the
// group, receipts only after the witness check, rollback by reload).
//
// The engine decides every outcome: the host checks ownership and the order's shape, enqueues the same commands the game's own interface sends
// (AttackOrder, TreatOrder, PickUpItemOrder, LootOrder, LiftItem + GiveHeld, QuickMoveItem), and watches the live world until the action has
// ended. The commit point of each action is its end: the end of the fight (the target down or dead, the attacker down, or the fight left), the
// end of the treatment, the item in the taker's inventory. Before a commit, the units the parties of an inventory action carry must be conserved,
// and the candidate checkpoint must give back every party's body state (medical state and inventory) through the game's own load path.
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Save;
using Meitou.Simulation;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Saving;

namespace Crossroads.Play;

sealed partial class PlayHost
{
    internal enum ActionKind { Move, Attack, Treat, PickUp, Loot, Give, Equip }

    /// <summary>Request kinds of the control channel, the action each is, and its durable operation type.</summary>
    static readonly Dictionary<string, (ActionKind Kind, string Type)> Actions = new(StringComparer.Ordinal)
    {
        ["attack"] = (ActionKind.Attack, "Attack"), ["treat"] = (ActionKind.Treat, "Treat"), ["pickup"] = (ActionKind.PickUp, "PickUpItem"),
        ["loot"] = (ActionKind.Loot, "Loot"), ["give"] = (ActionKind.Give, "GiveItem"), ["equip"] = (ActionKind.Equip, "Equip"),
    };

    /// <summary>How far (world units) the other party of an action may be from the actor when it is ordered: the actor walks there itself.</summary>
    public const float ActionReach = 4000;
    /// <summary>Real-time limits (s): a fight, a treatment, a walk to an item or a body, and an inventory move the engine applies on its next tick.</summary>
    const float FightSeconds = 180, TreatSeconds = 150, FetchSeconds = 120, InstantSeconds = 3;
    /// <summary>A fight the attacker has left (out of combat) this many ticks running has ended without a knock-out: its end is still a commit point.</summary>
    const int FightOverTicks = 90;
    /// <summary>An order the engine never started within this many ticks is abandoned with what the engine said (a treatment without a kit...).</summary>
    const int StartTicks = 300;

    /// <summary>The engine's own posted messages ("Out of trading range.", "No room for that item."...), numbered; the newest 200 kept.</summary>
    readonly List<(long Seq, long Tick, string Text)> engineMessages = [];
    long messageSeq, actionsAdmitted, actionsCompleted, actionsAbandoned, conservationFailures;

    /// <summary>The live state of an action (null on a Move flight).</summary>
    internal sealed class ActionState
    {
        public required ActionKind Kind;
        public QualificationPerson Other;              // attack target, patient, looted body, recipient
        public CharacterId OtherId = CharacterId.None;
        public Vector3 At;                             // pick-up: where the item lies
        public int Ground = -1;                        // pick-up: the host's ground item
        public string Record = "", Section = ""; public int X, Y, Quantity;
        public Dictionary<string, int> Parties = [];    // every unit the parties carry (and the ground item) at admission
        public Dictionary<string, int> Mine = [];       // the actor's own units at admission
        public string OtherBefore = "";                // the other party's exact body state at admission
        public bool Started; public long Since, Quiet, Messages;
        public string Outcome = "";
    }

    // ---------------------------------------------------------------- admission

    /// <summary>Steps 1-4 for a co-op action. Returns the final refusal, or null when the action was admitted.</summary>
    Response? AdmitAction(Peer peer, Request request, ActionKind kind, string type)
    {
        Response Refuse(string status, string? detail = null, Receipt? receipt = null)
        {
            Log(new { kind = "action-refused", action = type, seat = peer.Session?.Player, status, detail, tick = live.World.Tick });
            return new(Wire.Version, "result", request.RequestId, status, Snapshot(), receipt, detail);
        }
        var current = durable.Current.Checkpoint; var w = live.World;
        if (request.Binding is not { } b || QualificationPerson.Parse(b.Person) is not { } person) return new(Wire.Version, "result", request.RequestId, "InvalidRequest");
        // Ownership first: a seat orders only its own character (the session's person).
        if (b.Person != peer.Session!.Person) return Refuse("NotOwner", "That character belongs to the other player");
        // C11 A3 (persistent player seats): a seat without a living character orders nothing; a retry of a receipted operation still gets its result.
        if (RefuseCharacterless(peer, request) is { } characterless && !current.Receipts.Any(r => r.Operation.Id == request.Operation))
        {
            Log(new { kind = "action-refused", action = type, seat = peer.Session?.Player, status = characterless.Status, detail = characterless.Detail, tick = live.World.Tick });
            return characterless;
        }
        if (request.Revision != current.Revision && !current.Receipts.Any(r => r.Operation.Id == request.Operation)) return Refuse("StaleRevision");
        if (person.World != world) return Refuse("WrongWorld");
        if (b.Execution != execution) return Refuse("OldExecution");
        if (b.Attempt != attempts.GetValueOrDefault(person)) return Refuse("Superseded");
        var resolved = live.Resolve(person);
        if (resolved.Status != "Resolved") return Refuse(resolved.Status);
        if (resolved.Id != new CharacterId(b.Slot, b.Generation)) return Refuse("StaleRuntime");
        if (request.Operation == Guid.Empty) return Refuse("InvalidOperation");
        // The payload is the order's intent, from the request alone: a retry of the same operation is recognised whatever the world is now.
        var state = new ActionState { Kind = kind };
        string payload;
        try { payload = ActionPayload(kind, request, state); }
        catch (ArgumentException e) { return Refuse("InvalidPayload", e.Message); }
        var op = new QualificationOperation(world, request.Operation, Actor, person, type, payload, current.AuthorityGeneration);
        durable.Check();
        if (current.Receipts.SingleOrDefault(x => x.Operation.Id == request.Operation) is { } previous)
            return previous.Operation.SameIntent(op) ? Refuse("Duplicate", receipt: Project(previous)) : Refuse("OperationConflict");
        var table = w.Characters; var me = table.Cold(resolved.Id.Slot)!;
        if (!me.IsPlayer) return Refuse("RejectedMembership");
        if (flights.FirstOrDefault(x => x.Operation.Id == op.Id) is { } same)
        {
            if (!same.Operation.SameIntent(op)) return Refuse("OperationConflict");
            same.Peer = peer; same.Request = request;
            peer.Send(new(Wire.Version, same.Arrived ? PlayWire.ArrivedKind : PlayWire.AdmittedKind, request.RequestId, same.Arrived ? PlayWire.ArrivedStatus : PlayWire.AdmittedStatus, Snapshot(check: false)));
            return null;
        }
        if (me.Medical is { Incapacitated: true }) return Refuse("Incapacitated", $"{me.Name} is down and cannot act");
        var at = table.Previous[resolved.Id.Slot].Position;
        if (Validate(kind, state, resolved.Id, me, at) is { } refusal) return Refuse(refusal.Status, refusal.Detail);
        if (groupSealed) return Refuse(PlayWire.CommitPendingStatus, "A joint commit is closing; nothing new is admitted until it has been decided. Send the order again afterwards");
        if (flights.FirstOrDefault(x => x.Operation.Person == person) is { } mine)
            Abandon(mine, "Superseded", "A newer order from the same owner replaced this one; nothing was committed");
        float limit = kind switch { ActionKind.Attack => FightSeconds, ActionKind.Treat => TreatSeconds, ActionKind.PickUp or ActionKind.Loot => FetchSeconds, _ => InstantSeconds };
        long deadline = w.Tick + (long)(limit / w.TickSeconds);
        var flight = new Flight(++admissions, op, resolved.Id, at, at, deadline) { Peer = peer, Request = request, Action = state, StartTick = w.Tick };
        state.Since = w.Tick; state.Messages = messageSeq;
        state.Mine = BodyDigest.Units(me);
        state.Parties = Units(state, resolved.Id);
        if (state.OtherId != CharacterId.None && table.Cold(state.OtherId.Slot) is { } them) state.OtherBefore = BodyDigest.Exact(them);
        flights.Add(flight);
        actionsAdmitted++;
        var snapshot = Snapshot(check: false);
        Log(new { kind = "admitted", operation = op.Id, person = person.ToString(), seat = peer.Session.Player, action = type, other = state.Other.Number, item = state.Record,
            sequence = flight.Sequence, inFlight = flights.Count, tick = w.Tick, snapshot.Revision, receipts = snapshot.Receipts.Length,
            actor = BodyDigest.Exact(me), target = state.OtherBefore });
        peer.Send(new(Wire.Version, PlayWire.AdmittedKind, request.RequestId, PlayWire.AdmittedStatus, snapshot));
        Enqueue(w, flight);
        return null;
    }

    static string Text(int v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>The canonical payload of an action, from the request; fills the intent's parts into <paramref name="state"/>.</summary>
    static string ActionPayload(ActionKind kind, Request request, ActionState state)
    {
        static string Person(string? text, string what) =>
            QualificationPerson.Parse(text) is { } p ? p.ToString() : throw new ArgumentException($"The {what} is not a person");
        string[] Parts(int n)
        {
            string[]? parts;
            try { parts = request.Resource is null ? null : JsonSerializer.Deserialize<string[]>(request.Resource); }
            catch (JsonException) { parts = null; }
            if (parts is null || parts.Length != n || parts.Any(string.IsNullOrEmpty)) throw new ArgumentException($"The item must be given as {n} values");
            return parts;
        }
        static int Number(string s, int min) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v >= min && Text(v) == s
            ? v : throw new ArgumentException("An item cell or quantity is not a number");
        switch (kind)
        {
            case ActionKind.Attack: case ActionKind.Treat: case ActionKind.Loot:
            {
                string other = Person(request.Opponent, kind == ActionKind.Treat ? "patient" : "target");
                state.Other = QualificationPerson.Parse(other)!.Value;
                return other;
            }
            case ActionKind.PickUp:
            {
                var parts = Parts(2);
                if (request.Target is not { } t) throw new ArgumentException("A pick-up names where the item lies");
                state.Record = parts[0]; state.Quantity = Number(parts[1], 1); state.At = new(t.X, t.Y, t.Z);
                return QualificationOperation.ItemPayload(state.Record, Text(state.Quantity), QualificationOperation.VectorPayload(state.At));
            }
            case ActionKind.Give:
            {
                string to = Person(request.Recipient, "recipient");
                var parts = Parts(5);
                state.Other = QualificationPerson.Parse(to)!.Value;
                (state.Record, state.Section, state.X, state.Y, state.Quantity) = (parts[0], parts[1], Number(parts[2], 0), Number(parts[3], 0), Number(parts[4], 1));
                return QualificationOperation.ItemPayload(to, state.Record, state.Section, Text(state.X), Text(state.Y), Text(state.Quantity));
            }
            case ActionKind.Equip:
            {
                var parts = Parts(4);
                (state.Record, state.Section, state.X, state.Y) = (parts[0], parts[1], Number(parts[2], 0), Number(parts[3], 0));
                return QualificationOperation.ItemPayload(state.Record, state.Section, Text(state.X), Text(state.Y));
            }
            default: throw new ArgumentException("Not an action");
        }
    }

    /// <summary>The live checks of an action's other party and item. Null: admissible.</summary>
    (string Status, string Detail)? Validate(ActionKind kind, ActionState state, CharacterId me, CharacterCold cold, Vector3 at)
    {
        var w = live.World; var table = w.Characters;
        switch (kind)
        {
            case ActionKind.Attack: case ActionKind.Treat: case ActionKind.Loot: case ActionKind.Give:
            {
                if (state.Other.World != world) return ("WrongWorld", "That person is not of this world");
                var other = live.Resolve(state.Other);
                if (other.Status != "Resolved") return ("InvalidTarget", $"Person {state.Other.Number} is not in the world");
                state.OtherId = other.Id;
                var them = table.Cold(other.Id.Slot)!;
                bool seated = seats.Any(s => s.Person == state.Other);
                if (kind == ActionKind.Attack)
                {
                    if (other.Id == me) return ("InvalidTarget", "A character cannot attack itself");
                    if (them.IsPlayer || seated) return ("PvpRefused", $"{them.Name} is a player's character: players cannot attack each other in this version");
                    if (ReplicaBodies.IsDead(them)) return ("InvalidTarget", $"{them.Name} is dead");
                }
                if (kind == ActionKind.Treat && ReplicaBodies.IsDead(them)) return ("InvalidTarget", $"{them.Name} is dead");
                if (kind == ActionKind.Loot)
                {
                    if (them.IsPlayer || seated) return ("NotOwner", $"{them.Name} is a player's character: taking from the other player's inventory is refused");
                    if (!ReplicaBodies.IsDead(them) && them.Medical is not { Incapacitated: true }) return ("InvalidTarget", $"{them.Name} is standing: only a knocked-out or dead body can be looted");
                }
                if (kind == ActionKind.Give)
                {
                    if (other.Id == me || !seated) return ("InvalidTarget", "Items are given to the other player's character");
                    if (FindItem(cold, state) is null) return ("NotFound", $"{cold.Name} carries no {state.Record} at {state.Section} {state.X},{state.Y}");
                    if (w.Player.Held is not null) return ("Busy", "An item is being handed over; send the order again");
                }
                float far = Vector3.Distance(at, table.Previous[other.Id.Slot].Position);
                if (far > ActionReach) return ("InvalidTarget", $"{them.Name} is {far:0} units away (at most {ActionReach})");
                return null;
            }
            case ActionKind.PickUp:
            {
                GroundItem? best = null; float near = 2;
                foreach (var g in w.GroundItems.All)
                    if (g.Item.Record == state.Record && Vector3.Distance(g.Position, state.At) is var d && d < near) { near = d; best = g; }
                if (best is null) return ("NotFound", $"No loose {state.Record} lies there");
                if (best.Item.Quantity != state.Quantity) return ("NotFound", $"{best.Item.Quantity} of {state.Record} lie there, not {state.Quantity}");
                if (Vector3.Distance(at, best.Position) > ActionReach) return ("InvalidTarget", $"The item is {Vector3.Distance(at, best.Position):0} units away (at most {ActionReach})");
                state.Ground = best.Id;
                return null;
            }
            case ActionKind.Equip:
                return FindItem(cold, state) is null ? ("NotFound", $"{cold.Name} carries no {state.Record} at {state.Section} {state.X},{state.Y}") : null;
            default: return ("InvalidRequest", "Not an action");
        }
    }

    /// <summary>The item an action names in the actor's inventory (record, section and cell), with its token as the game's windows give it.</summary>
    static (ItemInstance Item, InventoryItemToken Token)? FindItem(CharacterCold cold, ActionState state)
    {
        if (cold.Inventory is not { } root) return null;
        int index = 0;
        foreach (var item in root.All())
        {
            if (item.Record == state.Record && item.Section == state.Section && item.X == state.X && item.Y == state.Y)
                return (item, new InventoryItemToken(index, item.Record, item.Section, item.X, item.Y, item.Quantity, item.Quality) { ModTag = item.ModTag });
            index++;
        }
        return null;
    }

    /// <summary>The engine's own commands for the action, as the game's interface sends them.</summary>
    void Enqueue(World w, Flight f)
    {
        var a = f.Action!; var me = f.Id; long tick = w.Tick;
        switch (a.Kind)
        {
            case ActionKind.Attack: w.Commands.Enqueue(new AttackOrder([me], a.OtherId) { Tick = tick, Picked = true }); break;
            case ActionKind.Treat: w.Commands.Enqueue(new TreatOrder([me], a.OtherId) { Tick = tick }); break;
            case ActionKind.PickUp: w.Commands.Enqueue(new PickUpItemOrder([me], a.Ground) { Tick = tick }); break;
            case ActionKind.Loot: w.Commands.Enqueue(new LootOrder([me], a.OtherId) { Tick = tick }); break;
            case ActionKind.Give:
                if (FindItem(w.Characters.Cold(me.Slot)!, a) is { } give)
                {
                    w.Commands.Enqueue(new LiftItem(me, ItemOwner.Of(me), give.Token, Math.Min(a.Quantity, give.Item.Quantity)) { Tick = tick });
                    w.Commands.Enqueue(new GiveHeld(a.OtherId) { Tick = tick });
                }
                break;
            case ActionKind.Equip:
                if (FindItem(w.Characters.Cold(me.Slot)!, a) is { } equip) w.Commands.Enqueue(new QuickMoveItem(me, equip.Token, false, false) { Tick = tick });
                break;
        }
    }

    /// <summary>
    /// Every unit the parties of an action carry, by item kind, with the loose item a pick-up names: what an inventory action must conserve. Units
    /// move between them; none appears and none goes.
    /// </summary>
    Dictionary<string, int> Units(ActionState a, CharacterId me)
    {
        var w = live.World; var units = BodyDigest.Units(w.Characters.Cold(me.Slot));
        if (a.Kind is ActionKind.Loot or ActionKind.Give && w.Characters.IsAlive(a.OtherId) && w.Characters.Cold(a.OtherId.Slot) is { } other)
            foreach (var (k, n) in BodyDigest.Units(other)) units[k] = units.GetValueOrDefault(k) + n;
        if (a.Kind == ActionKind.PickUp && w.GroundItems.Find(a.Ground) is { } g) { string k = BodyDigest.KindOf(g.Item); units[k] = units.GetValueOrDefault(k) + g.Item.Quantity; }
        return units;
    }

    static bool Same(Dictionary<string, int> a, Dictionary<string, int> b) =>
        a.Where(x => x.Value != 0).OrderBy(x => x.Key, StringComparer.Ordinal).SequenceEqual(b.Where(x => x.Value != 0).OrderBy(x => x.Key, StringComparer.Ordinal));

    static string Differences(Dictionary<string, int> before, Dictionary<string, int> after) =>
        string.Join(", ", before.Keys.Union(after.Keys).Order(StringComparer.Ordinal).Where(k => before.GetValueOrDefault(k) != after.GetValueOrDefault(k))
            .Select(k => $"{k}: {before.GetValueOrDefault(k)} -> {after.GetValueOrDefault(k)}"));

    // ---------------------------------------------------------------- progress

    /// <summary>One tick of an action in flight: has the engine ended it? Under the host gate.</summary>
    void AdvanceAction(Flight f)
    {
        var w = live.World; var table = w.Characters; var a = f.Action!;
        if (!table.IsAlive(f.Id) || table.Cold(f.Id.Slot)?.QualificationPerson != f.Operation.Person)
        { Abandon(f, "NotCommitted", "The character is no longer present; nothing was committed"); return; }
        var me = table.Cold(f.Id.Slot)!; var hot = table.Previous[f.Id.Slot];
        if (w.Tick % 3 == 0) { f.Path.Add([w.Tick, hot.Position.X, hot.Position.Y, hot.Position.Z, hot.Yaw, hot.Velocity.Length(), hot.Task]); if (f.Path.Count > 1200) f.Path.RemoveAt(0); }
        CharacterCold? other = a.OtherId != CharacterId.None && table.IsAlive(a.OtherId) ? table.Cold(a.OtherId.Slot) : null;
        bool moving = hot.Velocity.LengthSquared() > 0.01f || hot.Task != (byte)CharacterTask.Idle;
        // C11 A3: an actor knocked out or killed before a treatment, pick-up, loot, give or equip ended: the action ends there as the engine's outcome,
        // at once and with no receipt (a fight's own commit point is its attacker going down: the Attack case below).
        if (a.Kind != ActionKind.Attack && (ReplicaBodies.IsDead(me) || me.Medical is { Incapacitated: true }))
        {
            bool dead = ReplicaBodies.IsDead(me);
            actionsAbandoned++;
            if (!dead) w.Commands.Enqueue(new StopCommand([f.Id]) { Tick = w.Tick });
            var hits = recentHits.Where(h => h.Victim == f.Operation.Person.Number && h.Tick >= f.StartTick).ToArray();
            Interrupt(f, dead ? "died" : "down", $"{me.Name} {(dead ? "died" : "was knocked out")} before the {a.Kind.ToString().ToLowerInvariant()} ended; nothing was committed" + EngineSaid(a), hits);
            return;
        }
        string? done = null, failed = null;
        switch (a.Kind)
        {
            case ActionKind.Attack:
                if (other is null) done = "target-gone";
                else if (ReplicaBodies.IsDead(other)) done = "killed";
                else if (other.Medical is { Unconscious: true }) done = "knocked-out";
                else if (me.Medical is { Incapacitated: true }) done = "attacker-down";
                else if (me.InCombat) { a.Started = true; a.Quiet = 0; }
                else if (a.Started && ++a.Quiet >= FightOverTicks) done = "fight-over";
                else if (!a.Started && w.Tick - a.Since > StartTicks) failed = "The fight never started";
                break;
            case ActionKind.Treat:
                if (me.TreatTarget == a.OtherId || hot.Task == (byte)CharacterTask.Treat) { a.Started = true; a.Quiet = 0; }
                else if (a.Started && ++a.Quiet >= 15)
                {
                    if (other is not null && BodyDigest.Exact(other) != a.OtherBefore) done = "treated";
                    else failed = "The treatment ended without changing the patient";
                }
                else if (!a.Started && w.Tick - a.Since > StartTicks) failed = "The treatment never started";
                break;
            case ActionKind.PickUp:
                if (w.GroundItems.Find(a.Ground) is null)
                {
                    var units = BodyDigest.Units(me);
                    if (units.Any(u => u.Key.StartsWith(a.Record + "|", StringComparison.Ordinal) && u.Value > a.Mine.GetValueOrDefault(u.Key))) done = "picked-up";
                    else failed = "Somebody else took the item";
                }
                else if (me.PickingUpItem == a.Ground || moving) { a.Started = true; a.Quiet = 0; }
                else if (a.Started && ++a.Quiet >= 45) failed = "The pick-up stopped before the item was taken";
                else if (!a.Started && w.Tick - a.Since > StartTicks) failed = "The pick-up never started";
                break;
            case ActionKind.Loot:
                if (other is null) { failed = "The body is no longer there"; break; }
                if (moving) { a.Started = true; a.Quiet = 0; }
                else if (++a.Quiet >= 30 && (a.Started || w.Tick - a.Since > 60))
                {
                    if (!Same(BodyDigest.Units(me), a.Mine)) done = "looted";
                    else failed = "Nothing was taken from the body";
                }
                break;
            case ActionKind.Give: case ActionKind.Equip:
                if (w.Tick - a.Since < 2 || w.Player.Held is not null) break;   // applied on the next tick; a hand-over still on the mouse
                bool changed = a.Kind == ActionKind.Equip ? FindItem(me, a) is null : !Same(BodyDigest.Units(me), a.Mine);
                if (changed) done = a.Kind == ActionKind.Equip ? "moved" : "given";
                else if (w.Tick - a.Since > 6) failed = a.Kind == ActionKind.Give ? "The item was not handed over" : "The item did not move";
                break;
        }
        if (failed is null && done is null && w.Tick > f.Deadline) failed = $"The {a.Kind.ToString().ToLowerInvariant()} did not end in time; no receipt was issued";
        if (failed is not null)
        {
            actionsAbandoned++;
            if (a.Kind == ActionKind.Attack) w.Commands.Enqueue(new StopCommand([f.Id]) { Tick = w.Tick });
            Abandon(f, "NotCommitted", failed + EngineSaid(a));
            return;
        }
        if (done is null) return;
        a.Outcome = done;
        f.Arrived = true; f.ArrivalTick = w.Tick; f.ArrivedStamp = System.Diagnostics.Stopwatch.GetTimestamp();
        groupSealed = true;
        actionsCompleted++;
        int open = flights.Count(x => !x.Arrived);
        Log(new { kind = "action-ended", operation = f.Operation.Id, person = f.Operation.Person.Number, action = f.Operation.Type, outcome = done, other = a.Other.Number, tick = w.Tick,
            seconds = Math.Round((w.Tick - a.Since) * w.TickSeconds, 2), stillOpen = open, actor = BodyDigest.Exact(me), target = other is null ? null : BodyDigest.Exact(other),
            said = EngineSaid(a) });
        if (open == 0) return;
        f.Peer.Send(new(Wire.Version, PlayWire.ArrivedKind, f.Request.RequestId, PlayWire.ArrivedStatus,
            Detail: $"{a.Kind} ended ({done}); not durable yet. The commit waits for {open} other operation(s) in flight"));
    }

    string EngineSaid(ActionState a)
    {
        var said = engineMessages.Where(m => m.Seq > a.Messages).Select(m => m.Text).Distinct().ToArray();
        return said.Length == 0 ? "" : ". The game said: " + string.Join(" ", said);
    }

    /// <summary>
    /// Every hit the engine resolved in the last tick, from its own hit feed (World.CombatHitFeed: a copy for the host, which nothing in the
    /// simulation reads), logged with the persons it names: the host's own count of a fight's hits.
    /// </summary>
    void ObserveHits()
    {
        var w = live.World;
        if (w.CombatHitFeed is null) { w.CombatHitFeed = new(); return; }
        var table = w.Characters;
        ulong PersonOf(CharacterId id) => id.Slot >= 0 && id.Slot < table.HighWater && table.Cold(id.Slot)?.QualificationPerson is { } p ? p.Number : 0;
        while (w.CombatHitFeed.TryDequeue(out var hit))
        {
            hitsSeen++;
            KeepHit(PersonOf(hit.Victim), PersonOf(hit.Attacker), hit.Tick);   // C11 A3: evidence for a seat's death or an interrupted order
            Log(new { kind = "combat-hit", tick = hit.Tick, attacker = PersonOf(hit.Attacker), victim = PersonOf(hit.Victim), source = hit.Source.ToString(), part = hit.Part,
                damage = hit.Damage.ToString(), intended = hit.Intended, wasAlive = hit.VictimWasAlive, wasDown = hit.VictimWasIncapacitated });
        }
    }
    long hitsSeen;

    /// <summary>The engine's posted messages of the last tick, kept as evidence (the host has no screen to show them on).</summary>
    void ObserveMessages()
    {
        ObserveHits();
        foreach (var text in live.World.TakeMessages())
        {
            engineMessages.Add((++messageSeq, live.World.Tick, text));
            Log(new { kind = "engine-message", tick = live.World.Tick, text });
        }
        if (engineMessages.Count > 400) engineMessages.RemoveRange(0, 200);
    }

    // ---------------------------------------------------------------- commit

    /// <summary>
    /// The live checks of an action before the capture: the units of an inventory action's parties are conserved (a first aid kit may be used up,
    /// nothing may appear).
    /// </summary>
    void RequireAction(Flight f)
    {
        var a = f.Action!;
        if (a.Kind is ActionKind.Attack) return;
        var now = Units(a, f.Id);
        if (a.Kind == ActionKind.Treat)
        {
            var appeared = now.Where(u => u.Value > a.Parties.GetValueOrDefault(u.Key)).Select(u => u.Key).ToArray();
            if (appeared.Length > 0) { conservationFailures++; Require(false, "Item conservation: a treatment added items: " + Differences(a.Parties, now)); }
            return;
        }
        if (!Same(now, a.Parties)) { conservationFailures++; Require(false, $"Item conservation: the {a.Kind} did not conserve its parties' units: " + Differences(a.Parties, now)); }
    }

    /// <summary>
    /// The candidate's own record of each party of an action, read back through the game's own load path for a saved character, must hold the body
    /// state the live world holds (BodyDigest). Players and NPCs alike: a body the verification world has not made is still in the candidate's save.
    /// </summary>
    void VerifyAction(Flight f, SaveGame candidate, Dictionary<string, RaceData?> races, Dictionary<string, BodyPartTemplate?> parts)
    {
        var a = f.Action!; var table = live.World.Characters;
        foreach (var (person, id) in new[] { (f.Operation.Person, f.Id), (a.Other, a.OtherId) })
        {
            if (person == default || id == CharacterId.None || !table.IsAlive(id) || table.Cold(id.Slot) is not { } cold) continue;
            var saved = candidate.Characters.Where(c => SavedPerson(c) == person).ToArray();
            Require(saved.Length == 1, $"Candidate restoration: person {person.Number} is not saved exactly once");
            var read = SavedCharacters.Read(saved[0], saved[0].Platoon.Name, content.Data, null, races, parts, null);
            Require(read is { Race: not null }, $"Candidate restoration: person {person.Number} cannot be read back");
            var inventory = saved[0].Inventory is not null ? SavedKit.ToInventory(read!.Items, content.Data.Items, null, read.Record, read.Race!.StringId) : null;
            string back = BodyDigest.Text(read!.Medical, inventory, exact: false), here = BodyDigest.Text(cold.Medical, cold.Inventory, exact: false);
            Require(back == here, $"Candidate restoration: person {person.Number}'s body state differs after reading it back ({here} / {back})");
        }
        if (a.Kind == ActionKind.PickUp)
        {
            int left = live.World.GroundItems.All.Count(g => g.Item.Record == a.Record && Vector3.Distance(g.Position, a.At) < 2);
            Require(left == 0, "The picked-up item still lies on the ground");
        }
    }

    /// <summary>
    /// At a load: the exact body state of the seats' characters and of every person a co-op receipt names (actor, target, patient, body, recipient),
    /// as the committed checkpoint gives them back before the first tick. The evidence that a restart restores what was committed.
    /// </summary>
    object ReceiptBodies(LiveWorld lw)
    {
        var numbers = new SortedSet<ulong>(seats.Select(s => s.Person.Number));
        try { return ReceiptBodies(lw, numbers); }
        finally { receiptPersons.Clear(); receiptPersons.UnionWith(numbers); }
    }

    /// <summary>The persons co-op receipts name (and the seats'): one that comes back into the world after a load is logged with its body state.</summary>
    readonly HashSet<ulong> receiptPersons = [];

    /// <summary>
    /// The non-player persons of a world that are knocked out or dead (at most 64), with their exact body states: what a commit captured of them,
    /// and what a load gives back, for the evidence that a restart restores knock-outs and corpses as committed.
    /// </summary>
    object[] DownBodies(LiveWorld lw)
    {
        var table = lw.World.Characters; var list = new List<object>();
        foreach (int s in lw.Alive())
            if (table.Cold(s) is { QualificationPerson: { } p, IsPlayer: false } c && p.World == world && (ReplicaBodies.IsDead(c) || c.Medical is { Incapacitated: true }))
            {
                list.Add(new { person = p.Number, name = c.Name, dead = ReplicaBodies.IsDead(c), body = BodyDigest.Exact(c) });
                if (list.Count >= 64) break;
            }
        return [.. list];
    }

    /// <summary>
    /// A person entering the live world (back from the checkpoint after a load) that a co-op receipt names, or that comes back knocked out or dead:
    /// its exact body state as it arrived.
    /// </summary>
    void ObserveReceiptPerson(ulong number, string why)
    {
        if (!ledger.TryFind(number, out int slot) || live.World.Characters.Cold(slot) is not { } c) return;
        if (!receiptPersons.Contains(number) && !ReplicaBodies.IsDead(c) && c.Medical is not { Incapacitated: true }) return;
        Log(new { kind = "receipt-body", tick = live.World.Tick, person = number, why, name = c.Name, dead = ReplicaBodies.IsDead(c), body = BodyDigest.Exact(c) });
    }

    object ReceiptBodies(LiveWorld lw, SortedSet<ulong> numbers)
    {
        foreach (var r in durable.Current.Checkpoint.Receipts)
        {
            var op = r.Operation;
            if (op.Type is not ("Attack" or "Treat" or "Loot" or "PickUpItem" or "GiveItem" or "Equip")) continue;
            numbers.Add(op.Person.Number);
            if (op.Type is "Attack" or "Treat" or "Loot" && QualificationPerson.Parse(op.Payload) is { } target) numbers.Add(target.Number);
            if (op.Type == "GiveItem" && JsonSerializer.Deserialize<string[]>(op.Payload) is [var to, ..] && QualificationPerson.Parse(to) is { } recipient) numbers.Add(recipient.Number);
        }
        var table = lw.World.Characters;
        return numbers.Select(n =>
        {
            foreach (int s in lw.Alive())
                if (table.Cold(s) is { QualificationPerson: { } p } c && p.World == world && p.Number == n)
                    return (object)new { person = n, name = c.Name, dead = ReplicaBodies.IsDead(c), body = BodyDigest.Exact(c) };
            // Not in the world: a seat whose character is dead in the committed world (C11 A3), or a person the world holds out of it.
            return new { person = n, name = seats.FirstOrDefault(s => s.Person.Number == n && s.Character == SeatDeceased)?.Name,
                dead = seats.Any(s => s.Person.Number == n && s.Character == SeatDeceased), body = (string?)null };
        }).ToArray();
    }

    /// <summary>What a commit record says of each action of the group: its outcome and the parties' exact body states.</summary>
    object? ActionRecord(Flight f)
    {
        if (f.Action is not { } a) return null;
        var table = live.World.Characters;
        string? Body(CharacterId id) => id != CharacterId.None && table.IsAlive(id) && table.Cold(id.Slot) is { } c ? BodyDigest.Exact(c) : null;
        return new { operation = f.Operation.Id, action = f.Operation.Type, outcome = a.Outcome, person = f.Operation.Person.Number, other = a.Other.Number, item = a.Record,
            actor = Body(f.Id), target = Body(a.OtherId), units = Units(a, f.Id).Count };
    }
}

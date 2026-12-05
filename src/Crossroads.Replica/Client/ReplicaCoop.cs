// Kenshi: Crossroads C11 assignment 3. GPL-3.0-or-later. Compiled into the unmodified MeitouClient game project at build time.
// Real-world co-op play on a running replica (docs/c11-coop-combat.md):
//   - the game's own orders for an attack (AttackOrder), first aid (TreatOrder), a pick-up (PickUpItemOrder), a loot (LootOrder), an item handed to
//     the other player (QuickMoveItem into the other player's window, or LiftItem then GiveHeld) and an item equipped (QuickMoveItem) are
//     forwarded to the host for this seat's own character, naming persons and items as the host knows them; none runs here;
//   - each applied frame's fighters are written where the game's own animation system reads them (CoopBodies.ApplyFighter): swings, hits, hit
//     reactions, get-ups, drawn weapons;
//   - a person whose body-state digest differs from the frame's gets the host's body state (medical state and inventory through the game's own
//     load path, then the engine's equipment refresh): wounds, bleeding, knock-outs (the game's ragdoll puts an unconscious body down), worn gear;
//   - the loose items of the interest are made equal to the host's list when the frame's ground digest differs.
// Nothing here is durable and nothing decides an outcome: the host's frames and body states are the only source.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Numerics;
using Crossroads.Protocol;
using HarmonyLib;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    static readonly ConcurrentQueue<BodyState> BodyStates = new();
    static readonly ConcurrentQueue<GroundList> GroundLists = new();
    static CoopBodies.Names? coopNames; static World? coopNamesOf;
    // Per person: since when (real seconds) its digest differs from the frame's, and when it was last asked for.
    static readonly Dictionary<ulong, (double Since, double Asked)> bodyMismatch = [];
    static readonly Dictionary<ulong, uint> bodyGivenUp = [];   // a host digest this replica's copy cannot reach (logged once, not asked again)
    static readonly HashSet<int> fighterSlots = [];
    static readonly List<BodyState> heldBodies = [];   // tick thread only: body states waiting for the frame of their host tick
    static readonly Dictionary<ulong, long> hitShown = [];
    static long hitsShown;
    static double groundMismatchSince = -1, groundAskedAt = -10;
    static PlayFrame? coopFrame; static long coopFrameClientTick = -1;
    static (CharacterId From, InventoryItemToken Item, int Count)? pendingLift;
    static long bodyApplied, bodyRefused, bodyAsks, bodyDiffers, groundApplied, groundAsks, groundTaken, groundMade, fighterApplied, actionsForwarded, actionsBlocked;
    const double MismatchSeconds = 1.0, AskAgainSeconds = 2.0;

    static void PatchCoop(Harmony harmony)
    {
        CoopBodies.CheckReplica();
        var register = AccessTools.Method(typeof(Meitou.Game.DevTools.DevConsoleHost), "RegisterConsoleCommands")
            ?? throw new InvalidOperationException("DevConsoleHost.RegisterConsoleCommands not found at this pin");
        harmony.Patch(register, postfix: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterRegisterConsole)));
    }

    /// <summary>A new replica world (the join, a resync): nothing received for the old one applies.</summary>
    static void CoopWorldArrived()
    {
        while (BodyStates.TryDequeue(out _)) { }
        while (GroundLists.TryDequeue(out _)) { }
        bodyMismatch.Clear(); bodyGivenUp.Clear(); fighterSlots.Clear(); heldBodies.Clear(); groundMismatchSince = -1; coopFrame = null; coopFrameClientTick = -1; pendingLift = null;
    }

    // ---------------------------------------------------------------- orders

    /// <summary>
    /// C11 A3: the game's own co-op orders, forwarded for this seat's own character. True: handled here (forwarded or refused); false: not a
    /// co-op order.
    /// </summary>
    static bool ForwardCoop(SimCommand command)
    {
        var world = replicaWorld; if (world is null) return false;
        int slot = Volatile.Read(ref ownSlot), generation = Volatile.Read(ref ownGeneration);
        var own = new CharacterId(slot, generation);
        bool Mine(IReadOnlyList<CharacterId> who)
        {
            CharacterId[] list;
            try { list = who.Count > 0 ? [.. who] : [.. world.Player.Selection]; }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { list = []; }
            return slot >= 0 && list.Contains(own);
        }
        string? PersonOf(CharacterId id) => id.Slot >= 0 && id.Slot < world.Characters.HighWater && world.Characters.Cold(id.Slot)?.QualificationPerson is { } p && p.World == worldId ? p.ToString() : null;
        (string Kind, string? Opponent, string? Recipient, string[]? Item, Position? Target, string What)? request = command switch
        {
            AttackOrder a when Mine(a.Attackers) => ("attack", PersonOf(a.Target), null, null, null, "attack"),
            TreatOrder t when Mine(t.Medics) => ("treat", PersonOf(t.Patient), null, null, null, "first aid"),
            LootOrder l when Mine(l.Looters) => ("loot", PersonOf(l.Target), null, null, null, "loot"),
            PickUpItemOrder p when Mine(p.Characters) && world.GroundItems.Find(p.Item) is { } g =>
                ("pickup", null, null, [g.Item.Record, g.Item.Quantity.ToString(CultureInfo.InvariantCulture)], new Position(g.Position.X, g.Position.Y, g.Position.Z), "pick-up"),
            QuickMoveItem q when q.Character == own && ItemOf(world, own, q.Item) is { } item => q.Into == CharacterId.None
                ? ("equip", null, null, [item.Record, item.Section, Text(item.X), Text(item.Y)], null, "equip")
                : ("give", null, PersonOf(q.Into), [item.Record, item.Section, Text(item.X), Text(item.Y), Text(q.All ? item.Quantity : 1)], null, "give"),
            GiveHeld h when pendingLift is { } lift && lift.From == own && ItemOf(world, own, lift.Item) is { } lifted =>
                ("give", null, PersonOf(h.Target), [lifted.Record, lifted.Section, Text(lifted.X), Text(lifted.Y), Text(Math.Max(1, Math.Min(lift.Count, lifted.Quantity)))], null, "give"),
            _ => null,
        };
        if (command is LiftItem lift2)
        {
            // The first half of a hand-over: kept until the game says where the item goes (GiveHeld). Nothing moves here.
            pendingLift = lift2.From.Holder == ItemHolder.Character && lift2.From.Character == own ? (own, lift2.Item, lift2.Count) : null;
            Log(new { k = "order-held", type = command.GetType().Name, own = pendingLift is not null });
            if (pendingLift is null) Notice("Crossroads: that item belongs to the other player");
            return true;
        }
        if (command is GiveHeld or ReturnHeld or DropHeld or PlaceHeld) pendingLift = null;
        if (request is not { } r)
        {
            if (command is AttackOrder or TreatOrder or LootOrder or PickUpItemOrder or QuickMoveItem or GiveHeld)
            {
                Interlocked.Increment(ref foreignOrders);
                Log(new { k = "order-not-own", type = command.GetType().Name, ownSlot = slot });
                Notice(command is GiveHeld or QuickMoveItem ? "Crossroads: hand over an item of your own character" : "Crossroads: that character belongs to the other player");
                return true;
            }
            return false;
        }
        if ((r.Kind is "attack" or "treat" or "loot" && r.Opponent is null) || (r.Kind == "give" && r.Recipient is null))
        {
            actionsBlocked++;
            Notice($"Crossroads: the {r.What} target is not a person the host knows");
            return true;
        }
        WorldState? now; lock (Gate) now = state;
        var me = now?.People.FirstOrDefault(p => p.Person == session!.Person);
        if (now is null || me is null) { Notice("Crossroads: no current binding for your character"); return true; }
        var send = new Request(Wire.Version, r.Kind, Guid.NewGuid(), Guid.NewGuid(), me.Binding, r.Target, Session: session!.Id, Revision: now.Revision,
            Resource: r.Item is null ? null : System.Text.Json.JsonSerializer.Serialize(r.Item), Recipient: r.Recipient, Opponent: r.Opponent);
        Interlocked.Increment(ref forwarded); actionsForwarded++;
        lock (Gate) PendingOperations[send.RequestId] = send.Operation;
        Log(new { k = "forwarded", action = r.Kind, operation = send.Operation, request = send.RequestId, opponent = r.Opponent, recipient = r.Recipient, item = r.Item, revision = now.Revision });
        Notice($"Crossroads: {r.What} sent to the host");
        try { Send(send); }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { Notice("Crossroads: the order could not be sent"); }
        return true;
    }

    static string Text(int v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>The item a window's token names in a character's inventory here (index in the game's own order, fields checked).</summary>
    static ItemInstance? ItemOf(World world, CharacterId who, InventoryItemToken token)
    {
        if (who.Slot < 0 || who.Slot >= world.Characters.HighWater || world.Characters.Cold(who.Slot)?.Inventory is not { } root) return null;
        var item = root.All().ElementAtOrDefault(token.Index);
        return item is not null && item.Record == token.Record && item.Section == token.Section && item.X == token.X && item.Y == token.Y ? item : null;
    }

    // ---------------------------------------------------------------- frames

    /// <summary>The frame this tick applied: its fighters onto the bodies here (after the movement, before Act).</summary>
    static void CoopFrameApplied(World world, PlayFrame frame)
    {
        coopFrame = frame; coopFrameClientTick = world.Tick;
        var combat = world.Systems.OfType<CombatSystem>().FirstOrDefault();
        if (!ReferenceEquals(coopNamesOf, world)) { coopNamesOf = world; coopNames = new(combat, world.Systems.OfType<AnimationSystem>().FirstOrDefault()); }
        var table = world.Characters;
        var shown = new HashSet<int>();
        foreach (var f in frame.FighterList)
        {
            if (!Slots.TryGetValue(f.Number, out int slot) || slot >= table.HighWater || !table.Next[slot].Alive) continue;
            (int, int) target = f.Target != 0 && Slots.TryGetValue(f.Target, out int t) && t < table.HighWater && table.Next[t].Alive ? (t, table.Next[t].Generation) : (-1, 0);
            CoopBodies.ApplyFighter(world, combat, coopNames!, slot, f, world.Tick, target);
            shown.Add(slot); fighterApplied++;
            // Each hit the host's frame shows on this person, once (the host's tick of the hit), for the hit count against the host's own.
            if (f.HitAge >= 0 && hitShown.GetValueOrDefault(f.Number, -1) != frame.Tick - f.HitAge)
            {
                hitShown[f.Number] = frame.Tick - f.HitAge; hitsShown++;
                Log(new { k = "hit-shown", person = f.Number, hostTick = frame.Tick - f.HitAge, ht = frame.Tick, ct = world.Tick, part = f.HitPart, stumble = f.Stumble, heavy = f.Flags.HasFlag(FighterFlags.HitHeavy) });
            }
        }
        foreach (int slot in fighterSlots)
            if (!shown.Contains(slot) && slot < table.HighWater && table.Next[slot].Alive) CoopBodies.ApplyFighter(world, combat, coopNames!, slot, null, world.Tick, (-1, 0));
        fighterSlots.Clear(); fighterSlots.UnionWith(shown);
        if (trace && frame.FighterList.Length > 0 && frame.Tick % 10 == 0)
            Log(new { k = "fighters", ht = frame.Tick, ct = world.Tick, fighters = frame.FighterList.Select(f => new object[] { f.Number, (int)f.Flags, f.Attack, f.AttackAge, f.React, f.HitAge, f.Stumble, f.GettingUpLeft, f.Target }),
                unknownNames = coopNames!.Unknown });
    }

    /// <summary>
    /// Slow-world phase of a tick that applied a frame (after the lifecycle step): the body states and the ground list that arrived, then the
    /// persons whose body here differs from the frame's digest, and the ground digest.
    /// </summary>
    static void CoopSlowWorld(World world)
    {
        if (coopFrame is not { } frame || coopFrameClientTick != world.Tick || !Live) return;
        double now = lifeClock.Elapsed.TotalSeconds;
        var table = world.Characters;
        var population = world.Systems.OfType<PopulationSystem>().FirstOrDefault();
        var notes = new List<string>();
        var listed = frame.People.ToDictionary(p => p.Number);
        // A body state is applied once this replica has played the frame of its host tick: frames are played a few ticks behind their arrival, and a
        // state from ahead of the frame shown (a death, say) would contradict it. The lifecycle step of that frame has then run first, so a death is
        // still made by the engine's own death function (ReplicaLifecycle), and the body state only completes it.
        while (BodyStates.TryDequeue(out var arrived)) heldBodies.Add(arrived);
        var due = heldBodies.Where(b => b.Person.Execution == frame.Execution && b.Person.Tick <= frame.Tick).ToList();
        heldBodies.RemoveAll(b => b.Person.Execution != frame.Execution || b.Person.Tick <= frame.Tick);
        if (heldBodies.Count > 512) heldBodies.RemoveRange(0, heldBodies.Count - 512);
        foreach (var body in due)
        {
            if (population is null || !Slots.TryGetValue(body.Person.Number, out int slot) || slot >= table.HighWater || !table.Next[slot].Alive) continue;
            bool wasDown = table.Cold(slot)?.Medical is { Incapacitated: true };
            if (!CoopBodies.ApplyBody(world, population.Data, AssemblyOf(population), worldId, slot, body, lifeRaces, lifeParts, notes, out string? refusal))
            {
                bodyRefused++; if (bodyRefused <= 30) Log(new { k = "body-refused", ht = frame.Tick, person = body.Person.Number, refusal });
                continue;
            }
            bodyApplied++;
            var cold = table.Cold(slot)!;
            uint mine = BodyDigest.Of(cold);
            bool down = cold.Medical is { Incapacitated: true };
            if (mine != body.Digest)
            {
                bodyDiffers++;
                if (bodyDiffers <= 30) Log(new { k = "body-digest-differs", ht = frame.Tick, person = body.Person.Number, host = body.Digest, mine, exact = BodyDigest.Exact(cold) });
                bodyGivenUp[body.Person.Number] = body.Digest;
            }
            else { bodyGivenUp.Remove(body.Person.Number); bodyMismatch.Remove(body.Person.Number); }
            Log(new { k = "body-applied", ht = frame.Tick, ct = world.Tick, describedAt = body.Person.Tick, person = body.Person.Number, digest = body.Digest, equal = mine == body.Digest,
                down, wentDown = down && !wasDown, cameRound = wasDown && !down, ragdoll = Meitou.Simulation.Ragdolls.RagdollSystem.IsRagdoll(cold), exact = BodyDigest.Exact(cold) });
        }
        // Persons whose body here differs from the frame's digest for a while: asked for (again after a while).
        var ask = new List<ulong>();
        foreach (var p in frame.People)
        {
            if (p.Body == 0 || !Slots.TryGetValue(p.Number, out int slot) || slot >= table.HighWater || !table.Next[slot].Alive) { bodyMismatch.Remove(p.Number); continue; }
            uint mine = BodyDigest.Of(table.Cold(slot));
            if (mine == p.Body || bodyGivenUp.GetValueOrDefault(p.Number) == p.Body) { bodyMismatch.Remove(p.Number); continue; }
            var m = bodyMismatch.TryGetValue(p.Number, out var seen) ? seen : (Since: now, Asked: -10.0);
            if (now - m.Since >= MismatchSeconds && now - m.Asked >= AskAgainSeconds && ask.Count < PlayWire.MaxDescribe) { ask.Add(p.Number); m.Asked = now; }
            bodyMismatch[p.Number] = m;
        }
        foreach (ulong gone in bodyMismatch.Keys.Where(n => !listed.ContainsKey(n)).ToArray()) bodyMismatch.Remove(gone);
        if (ask.Count > 0)
        {
            bodyAsks++;
            SendState(PlayWire.BodyAskMessage, new DescribeRequest([.. ask]).Encode());
        }
        // The loose items: a list that arrived is applied; a digest that still differs is asked for again after a while.
        while (GroundLists.TryDequeue(out var list))
        {
            if (list.Execution != frame.Execution || population is null) continue;
            var (taken, made, refused) = CoopBodies.ReconcileGround(world, population.Data, list, (at, margin) => frame.Inside(at, margin), 200);
            groundApplied++; groundTaken += taken; groundMade += made;
            Log(new { k = "ground-applied", ht = frame.Tick, listedAt = list.Tick, items = list.Items.Length, taken, made, refused, digest = list.Digest,
                equal = GroundList.DigestOf(CoopBodies.GroundOf(world, at => frame.Inside(at))) == frame.Ground });
        }
        uint ground = GroundList.DigestOf(CoopBodies.GroundOf(world, at => frame.Inside(at)));
        if (ground == frame.Ground) groundMismatchSince = -1;
        else
        {
            if (groundMismatchSince < 0) groundMismatchSince = now;
            if (now - groundMismatchSince >= MismatchSeconds && now - groundAskedAt >= AskAgainSeconds)
            {
                groundAskedAt = now; groundAsks++;
                SendState(PlayWire.GroundAskMessage, []);
            }
        }
        if (frames % 150 == 3)
            Log(new { k = "coop", ht = frame.Tick, ct = world.Tick, bodyApplied, bodyRefused, bodyAsks, bodyDiffers, mismatched = bodyMismatch.Count, groundApplied, groundAsks, groundTaken, groundMade,
                groundEqual = ground == frame.Ground, groundCount = frame.GroundCount, fighterApplied, fighters = frame.FighterList.Length, actionsForwarded, actionsBlocked,
                unknownNames = coopNames?.Unknown ?? 0 });
    }

    // ---------------------------------------------------------------- test control

    /// <summary>
    /// The control channel's `crossroads-give &lt;item name or record&gt; &lt;c:slot.gen&gt; [--all]`: this seat's character hands an item of its
    /// inventory to another character through the game's own command (QuickMoveItem into that character, as a right click into its open window);
    /// the module forwards it like any order. And `crossroads-inventory [c:slot.gen]`: a character's items as this client holds them (JSON).
    /// </summary>
    static void AfterRegisterConsole(Meitou.Game.DevTools.DevConsoleHost __instance)
    {
        // C11 A4: a client that starts on the main menu joins later; its commands are there from the start (they look at the world when used).
        if (!active) return;
        var console = __instance.DevConsole;
        RegisterSessionCommands(console);
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-give", "crossroads-give <item name or record> <c:slot.gen> [--all]",
            "Crossroads: this seat's character hands one unit (or the stack) of an item to another character (forwarded to the host)", (args, con) =>
            {
                var world = replicaWorld; int slot = Volatile.Read(ref ownSlot), generation = Volatile.Read(ref ownGeneration);
                if (world is null || slot < 0 || args.Count < 2 || !TryCharacter(args[1], out var to)) { con.Error("usage: crossroads-give <item> <c:slot.gen> [--all]"); return; }
                if (world.Characters.Cold(slot)?.Inventory is not { } root) { con.Error("no inventory"); return; }
                int index = 0; ItemInstance? found = null;
                foreach (var i in root.All()) { if (i.Name.Equals(args[0], StringComparison.OrdinalIgnoreCase) || i.Record.Equals(args[0], StringComparison.OrdinalIgnoreCase)) { found = i; break; } index++; }
                if (found is null) { con.Error($"no item '{args[0]}'"); return; }
                var token = new InventoryItemToken(index, found.Record, found.Section, found.X, found.Y, found.Quantity, found.Quality) { ModTag = found.ModTag };
                world.Commands.Enqueue(new QuickMoveItem(new CharacterId(slot, generation), token, args.Contains("--all"), false) { Into = to, Tick = world.Tick });
                con.Print($"give {found.Name} [{found.Section} {found.X},{found.Y}] to {args[1]}");
            }));
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-id", "crossroads-id <person number>",
            "Crossroads: this client's id (c:slot.gen) of a person's body", (args, con) =>
            {
                var world = replicaWorld;
                if (world is null || args.Count != 1 || !ulong.TryParse(args[0], out ulong number)) { con.Error("usage: crossroads-id <person number>"); return; }
                var table = world.Characters;
                for (int s = 0; s < table.HighWater; s++)
                    if (table.Previous[s].Alive && table.Cold(s)?.QualificationPerson is { } p && p.World == worldId && p.Number == number)
                    { con.Print($"c:{s}.{table.Previous[s].Generation}"); return; }
                con.Error($"no body of person {number}");
            }));
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-ground", "crossroads-ground <x> <z> <radius>",
            "Crossroads: the loose items this client holds within radius of X Z (JSON: id, record, quantity, place)", (args, con) =>
            {
                var world = replicaWorld;
                if (world is null || args.Count != 3 || !float.TryParse(args[0], CultureInfo.InvariantCulture, out float x) || !float.TryParse(args[1], CultureInfo.InvariantCulture, out float z)
                    || !float.TryParse(args[2], CultureInfo.InvariantCulture, out float r)) { con.Error("usage: crossroads-ground <x> <z> <radius>"); return; }
                var near = world.GroundItems.All.Where(g => Vector2.Distance(new(g.Position.X, g.Position.Z), new(x, z)) <= r)
                    .Select(g => new { id = g.Id, record = g.Item.Record, name = g.Item.Name, quantity = g.Item.Quantity, x = g.Position.X, y = g.Position.Y, z = g.Position.Z }).ToArray();
                con.Print(System.Text.Json.JsonSerializer.Serialize(near));
            }));
        console.Register(new Meitou.Game.DevTools.ConsoleCommand("crossroads-inventory", "crossroads-inventory [c:slot.gen]",
            "Crossroads: a character's items and body state as this client holds them", (args, con) =>
            {
                var world = replicaWorld; int slot = Volatile.Read(ref ownSlot);
                if (args.Count > 0 && TryCharacter(args[0], out var who)) slot = who.Slot;
                if (world is null || slot < 0 || slot >= world.Characters.HighWater || world.Characters.Cold(slot) is not { } cold) { con.Error("no such character"); return; }
                int index = 0;
                var items = (cold.Inventory?.All() ?? []).Select(i => new { index = index++, i.Name, i.Record, i.Section, i.X, i.Y, i.Quantity }).ToArray();
                con.Print(System.Text.Json.JsonSerializer.Serialize(new { person = cold.QualificationPerson?.Number, cold.Name, body = BodyDigest.Exact(cold), items }));
            }));
    }

    static bool TryCharacter(string text, out CharacterId id)
    {
        id = CharacterId.None;
        if (!text.StartsWith("c:", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = text[2..].Split('.');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int s) || !int.TryParse(parts[1], out int g)) return false;
        id = new CharacterId(s, g);
        return true;
    }
}

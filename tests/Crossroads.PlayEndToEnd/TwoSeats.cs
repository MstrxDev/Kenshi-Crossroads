// Kenshi: Crossroads FG3 slice. GPL-3.0-or-later.
// Two invitation-bound seats on one host, headless: ownership, overlapping movement, the joint commit and its acknowledgment rule,
// disconnection and reconnection, restart, kills and failures inside a commit group, the format 2 container rules, and worlds made by FG1/FG2.
// Real host processes, real TCP, and independent reads of the container and witness files (Harness.cs).
using System.Numerics;
using System.Text.Json;
using Crossroads.Protocol;
using Meitou.Simulation.Saving;

namespace Crossroads.Play.Tests;

sealed class Suite(Paths paths, string run, string outDir, string baseName, InstanceFile instance, Func<int> nextPort, Action<string, bool, string> check,
    Dictionary<string, object?> measures, Func<string, bool> wanted)
{
    public Paths Paths => paths; public string RunId => run; public string OutDir => outDir; public string BaseName => baseName; public InstanceFile Instance => instance;
    public Dictionary<string, object?> Measures => measures;
    public Position OffsetA = new(120, 0, 0), OffsetB = new(-120, 0, 0);
    public void Check(string id, bool ok, string detail) => check(id, ok, detail);
    public bool Wanted(string scenario) => wanted(scenario);
    public int NextPort() => nextPort();
    public HostProcess Start(string name, string? fault = null) => new(paths, name, nextPort(), Path.Combine(outDir, name + "-host.log"), fault);
    public static JsonElement Listening(HostProcess host) => host.Wait("listening", 180) ?? throw new IOException($"Host {host.Name} did not start: {host.Errors}");
    public void Stop(HostProcess host) { File.WriteAllText(paths.StopFile(host.Name), ""); host.WaitExit(30); }
    public string Clone(string prefix) { string name = prefix + "-" + run; paths.Clone(baseName, name); return name; }
}

static class TwoSeats
{
    static Vector3 At(PersonState p) => new(p.Position.X, p.Position.Y, p.Position.Z);
    static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
    static Position Toward(PersonState p, Position offset, float scale = 1) => new(p.Position.X + offset.X * scale, p.Position.Y, p.Position.Z + offset.Z * scale);
    static readonly Position[] Directions = [new(120, 0, 0), new(0, 0, 120), new(-120, 0, 0), new(0, 0, -120), new(85, 0, 85), new(-85, 0, -85), new(85, 0, -85), new(-85, 0, 85)];
    const float Short = 1f / 3;   // seat A's walk in the overlapping cases: a third of seat B's, so A arrives first

    static (Control A, Control B, WorldState State) Join(Suite s, HostProcess host)
    {
        var a = new Control(host.Port); var b = new Control(host.Port);
        a.Hello(s.Instance.Invite, "A"); var state = b.Hello(s.Instance.InviteB, "B").State!;
        return (a, b, state);
    }

    /// <summary>Seat A's short walk and seat B's long one, B admitted while A is in flight. Returns the two requests.</summary>
    static (Request A, Request B, Response? AdmittedA, Response? AdmittedB) Overlap(Suite s, Control a, Control b, WorldState state, Guid opA, Guid opB)
    {
        var ra = a.Move(state, opA, Toward(state.A(), s.OffsetA, Short)); var rb = b.Move(state, opB, Toward(state.B(), s.OffsetB));
        b.Send(rb); var admittedB = b.Next(rb.RequestId, 20);
        a.Send(ra); var admittedA = a.Next(ra.RequestId, 20);
        return (ra, rb, admittedA, admittedB);
    }

    public static void Run(Suite s)
    {
        var paths = s.Paths; var instance = s.Instance;
        if (instance.Seats is not { Length: 2 }) { s.Check("T0 two seats", false, "the base instance has no two seats"); return; }

        // ---- T1: seats, ownership, one player moving while the other stands, reconnection ----
        if (s.Wanted("T1"))
        {
            string name = s.Clone("t1");
            using var host = s.Start(name);
            Suite.Listening(host);
            using (var wrong = new Control(host.Port))
            {
                string[] denied = [wrong.Hello(instance.InviteB, "A").Status, wrong.Hello(instance.Invite, "B").Status, wrong.Hello(instance.Invite, "C").Status, wrong.Hello("00000000000000000000000000000000", "B").Status];
                s.Check("T1.1 an invitation opens only its own seat", denied.All(d => d == "JoinDenied") && host.Logged("player-joined").Length == 0,
                    "seat A with B's invitation, seat B with A's invitation, an unknown seat, a wrong code: JoinDenied each time; nobody was seated");
            }
            using var a = new Control(host.Port); using var b = new Control(host.Port);
            var helloA = a.Hello(instance.Invite, "A"); var helloB = b.Hello(instance.InviteB, "B");
            using (var second = new Control(host.Port))
            {
                string again = second.Hello(instance.Invite, "A").Status, againB = second.Hello(instance.InviteB, "B").Status;
                s.Check("T1.2 two seats, two sessions, two persons; an occupied seat is not taken over", helloA.Status == "Current" && helloB.Status == "Current" && a.Session!.Id != b.Session!.Id
                    && a.Session.Person.EndsWith(":" + instance.Seats[0].Person) && b.Session.Person.EndsWith(":" + instance.Seats[1].Person) && a.Session.Person != b.Session.Person
                    && again == "PlayerAlreadyConnected" && againB == "PlayerAlreadyConnected" && helloB.State!.People.Length == 2 && helloA.State!.Digest == helloB.State.Digest,
                    $"seat A is {helloA.State!.A().Name} (person {instance.Seats[0].Person}), seat B is {helloB.State!.B().Name} (person {instance.Seats[1].Person}); a second connection for either seat: {again}; both see the same committed digest");
            }
            var state = a.State(); var startA = At(state.A()); var startB = At(state.B());
            var asB = a.Ask(a.Move(state, Guid.NewGuid(), Toward(state.B(), s.OffsetB), state.B().Binding));
            var asA = b.Ask(b.Move(state, Guid.NewGuid(), Toward(state.A(), s.OffsetA), state.A().Binding));
            s.Check("T1.3 each seat is refused the other's character", asB.Status == "NotOwner" && asA.Status == "NotOwner" && host.Logged("admitted").Length == 0 && paths.Evidence(name) is { Revision: 0, Receipts: 0 },
                "seat A ordering B's character: NotOwner; seat B ordering A's character: NotOwner; nothing admitted, revision 0");

            // Seat A moves, seat B stands. The first direction the stock engine completes is used from here on.
            Response? result = null; Guid opA = default; Position targetA = new(0, 0, 0);
            foreach (var dir in new[] { s.OffsetA }.Concat(Directions))
            {
                state = a.State(); opA = Guid.NewGuid(); targetA = Toward(state.A(), dir);
                var request = a.Move(state, opA, targetA); a.Send(request);
                if (a.Next(request.RequestId, 20)?.Kind != PlayWire.AdmittedKind) continue;
                result = a.Final(request.RequestId, 120);
                if (result?.Status == "Accepted") { s.OffsetA = dir; break; }
            }
            var afterA = b.State(); var disk = paths.Evidence(name); var group = paths.Group(name);
            bool told = b.Seen().Any(t => t.Kind == "accepted");
            s.Check("T1.4 seat A moves while seat B stands", result is { Status: "Accepted", Receipt: not null } && result.Receipt.Operation == opA && disk is { Revision: 1, Receipts: 1, Head: 1, Pending: null }
                && group is { Format: 2, HeadGroup.Length: 1 } && group.HeadGroup[0].Version == 2 && Flat(At(afterA.A()), new(targetA.X, 0, targetA.Z)) <= 10.01f
                && Vector3.Distance(At(afterA.B()), startB) <= 0.05f && told && afterA.Revision == 1,
                $"{result?.Status} at revision {disk.Revision}; A rests {Flat(At(afterA.A()), new(targetA.X, 0, targetA.Z)):0.00} from its target; B is {Vector3.Distance(At(afterA.B()), startB):0.0000} units from where it stood; seat B was told of the commit");

            // Seat B moves, seat A stands.
            result = null; Guid opB = default; Position targetB = new(0, 0, 0); var restA = At(afterA.A());
            // Away from seat A's direction first: two bodies walking the same line push each other (the engine's own collision).
            foreach (var dir in new[] { new Position(-s.OffsetA.X, 0, -s.OffsetA.Z) }.Concat(Directions.Where(d => d != s.OffsetA)))
            {
                state = b.State(); opB = Guid.NewGuid(); targetB = Toward(state.B(), dir);
                var request = b.Move(state, opB, targetB); b.Send(request);
                if (b.Next(request.RequestId, 20)?.Kind != PlayWire.AdmittedKind) continue;
                result = b.Final(request.RequestId, 120);
                if (result?.Status == "Accepted") { s.OffsetB = dir; break; }
            }
            var afterB = a.State(); disk = paths.Evidence(name); group = paths.Group(name);
            s.Check("T1.5 seat B moves while seat A stands", result is { Status: "Accepted", Receipt: not null } && result.Receipt.Operation == opB && disk is { Revision: 2, Receipts: 2, Head: 2, Pending: null }
                && group.All.Select(r => r.AcceptedRevision).SequenceEqual([1L, 2L]) && group.All[0].Operation.Person.Number == instance.Seats[0].Person && group.All[1].Operation.Person.Number == instance.Seats[1].Person
                && Flat(At(afterB.B()), new(targetB.X, 0, targetB.Z)) <= 10.01f && Vector3.Distance(At(afterB.A()), restA) <= 0.05f && a.Seen().Count(t => t.Kind == "accepted") >= 2,
                $"{result?.Status} at revision {disk.Revision}; B rests {Flat(At(afterB.B()), new(targetB.X, 0, targetB.Z)):0.00} from its target; A is {Vector3.Distance(At(afterB.A()), restA):0.0000} units from where it stood; receipts: A's at revision 1, B's at revision 2");

            // Reconnection: the seat keeps its person; the other seat's invitation cannot claim it while it is empty.
            string personA = a.Session!.Person; Guid oldSession = a.Session.Id;
            a.Dispose();
            host.Wait("player-left", 10);
            using var thief = new Control(host.Port);
            string stolen = thief.Hello(instance.InviteB, "A").Status;
            using var a2 = new Control(host.Port);
            var back = a2.Hello(instance.Invite, "A");
            var old = a2.Ask(new Request(Wire.Version, "state", Guid.NewGuid(), Session: oldSession));
            var dup = a2.Ask(a2.Move(back.State!, opA, targetA));
            s.Check("T1.6 reconnection keeps the seat's person; ownership does not move", stolen == "JoinDenied" && back.Status == "Current" && a2.Session!.Person == personA && a2.Session.Id != oldSession
                && old.Status == "StaleSession" && dup.Status == "Duplicate" && dup.Receipt?.Operation == opA && Vector3.Distance(At(back.State!.A()), restA) <= 0.05f && b.State().B().Person == b.Session!.Person,
                $"while seat A was empty, B's invitation for seat A: {stolen}; seat A rejoined as the same person with a new session; the old session id: {old.Status}; its committed order: {dup.Status}");
            s.Stop(host);
        }

        // ---- T2: overlapping movement, the joint commit, supersession before the seal, restart ----
        if (s.Wanted("T2"))
        {
            string name = s.Clone("t2");
            Guid opA = Guid.NewGuid(), opB = Guid.NewGuid(); Vector3 restA = default, restB = default; int receiptsAtStop = 0; string digestAtStop = ""; Position targetB0 = new(0, 0, 0);
            using (var host = s.Start(name))
            {
                Suite.Listening(host);
                var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
                var startA = At(state.A()); var startB = At(state.B());
                var (ra, rb, admittedA, admittedB) = Overlap(s, a, b, state, opA, opB); targetB0 = rb.Target!;
                var during = paths.Evidence(name);
                var admitLines = host.Logged("admitted");
                s.Check("T2.1 both seats have a movement in flight at once", admittedA?.Kind == PlayWire.AdmittedKind && admittedB?.Kind == PlayWire.AdmittedKind && admittedA.Receipt is null && admittedB.Receipt is null
                    && admitLines.Length == 2 && admitLines[1].GetProperty("inFlight").GetInt32() == 2 && admitLines[0].GetProperty("sequence").GetInt64() < admitLines[1].GetProperty("sequence").GetInt64()
                    && during is { Revision: 0, Receipts: 0, Head: 0, Pending: null },
                    $"B admitted with host sequence {admitLines[0].GetProperty("sequence")}, then A with sequence {admitLines[1].GetProperty("sequence")} while B was walking ({admitLines[1].GetProperty("inFlight")} in flight); both provisional; on disk revision 0, no receipt");
                // A's walk is shorter: it arrives while B is still walking.
                var arrived = a.Next(ra.RequestId, 60);
                var atArrival = paths.Evidence(name);
                var pending = a.Ask(a.Move(a.State(), Guid.NewGuid(), Toward(state.A(), s.OffsetA)));
                var conflict = a.Ask(a.Move(state, opB, Toward(state.A(), s.OffsetA)));
                var again = b.Move(state, opB, rb.Target!); b.Send(again);
                var readmitted = b.Next(again.RequestId, 20);
                var stillDuring = paths.Evidence(name);
                s.Check("T2.2 the first to arrive is not acknowledged as durable", arrived is { Kind: PlayWire.ArrivedKind, Status: PlayWire.ArrivedStatus, Receipt: null, State: null }
                    && atArrival is { Revision: 0, Receipts: 0, Head: 0, Pending: null } && stillDuring is { Revision: 0, Receipts: 0 },
                    $"seat A got `{arrived?.Kind}` with no receipt and no durable state while B was walking; on disk at that moment: revision {atArrival.Revision}, {atArrival.Receipts} receipts, nothing pending");
                s.Check("T2.3 a sealed group admits nothing new; identities stay unique", pending is { Status: PlayWire.CommitPendingStatus, Receipt: null } && conflict.Status == "OperationConflict"
                    && readmitted is { Kind: PlayWire.AdmittedKind, Receipt: null } && host.Logged("admitted").Length == 2,
                    $"a new order from the arrived seat: {pending.Status}; seat A using seat B's operation id: {conflict.Status}; seat B repeating its own in-flight order: `{readmitted?.Kind}` again; the host admitted two operations in all");
                var finalA = a.Final(ra.RequestId, 120); var finalB = b.Final(again.RequestId, 120);
                var disk = paths.Evidence(name); var group = paths.Group(name); var committed = host.Logged("committed").LastOrDefault();
                s.Check("T2.4 one joint commit: both Accepted at the same revision, in host order", finalA is { Status: "Accepted", Receipt: not null } && finalB is { Status: "Accepted", Receipt: not null }
                    && finalA.Receipt.Operation == opA && finalB.Receipt.Operation == opB && finalA.Receipt.Revision == 1 && finalB.Receipt.Revision == 1 && finalA.State!.Digest == disk.Digest && finalB.State!.Digest == disk.Digest
                    && disk is { Revision: 1, Receipts: 2, Head: 1, Pending: null } && disk.Digest == disk.HeadDigest && group is { Format: 2, HeadGroup.Length: 2 }
                    && group.HeadGroup[0].Operation.Id == opB && group.HeadGroup[1].Operation.Id == opA && group.HeadGroup.All(r => r.Version == 2) && host.Logged("committed").Length == 1,
                    $"A: {finalA?.Status}, B: {finalB?.Status}, both with a receipt at revision 1; on disk revision {disk.Revision} with {disk.Receipts} receipts (B's first, as admitted), witness head {disk.Head}, digests equal; one commit");
                lock (a.Trace) s.Check("T2.5 message order for the seat that waited", a.Trace.FindIndex(t => t.Kind == PlayWire.AdmittedKind) is >= 0 and var i1 && a.Trace.FindIndex(t => t.Kind == PlayWire.ArrivedKind) is var i2 && i2 > i1
                    && a.Trace.FindIndex(t => t.Status == "Accepted" && t.Kind == "result") > i2, "admitted, then arrived (both provisional), then result Accepted");
                if (committed.ValueKind == JsonValueKind.Object)
                {
                    s.Measures["group.holdMs"] = committed.GetProperty("holdMs").ToString(); s.Measures["group.waitedMs"] = committed.GetProperty("waitedMs").ToString();
                    s.Measures["group.containerBytes"] = committed.GetProperty("containerBytes").ToString();
                }
                var now = a.State(); restA = At(now.A()); restB = At(now.B());
                var dupA = a.Ask(a.Move(now, opA, ra.Target!)); var dupB = b.Ask(b.Move(now, opB, rb.Target!)); var cross = a.Ask(a.Move(now, opB, ra.Target!));
                var stale = b.Ask(b.Move(state, Guid.NewGuid(), Toward(now.B(), s.OffsetB, -Short)));
                s.Check("T2.6 duplicate, conflicting and stale commands after the commit", dupA.Status == "Duplicate" && dupA.Receipt == finalA!.Receipt && dupB.Status == "Duplicate" && dupB.Receipt == finalB!.Receipt
                    && cross.Status == "OperationConflict" && stale.Status == "StaleRevision" && paths.Evidence(name) is { Revision: 1, Receipts: 2 } && host.Logged("admitted").Length == 2
                    && Flat(restA, new(ra.Target!.X, 0, ra.Target.Z)) <= 10.01f && Flat(restB, new(rb.Target!.X, 0, rb.Target.Z)) <= 10.01f,
                    $"each seat's own order again: Duplicate with its own receipt; A with B's operation id: {cross.Status}; an order based on revision 0: {stale.Status}; nothing executed twice, revision stays 1");

                // Before the seal a seat may replace its own order. The other seat's walk is not touched.
                Guid op4 = Guid.NewGuid(), op5 = Guid.NewGuid(), op6 = Guid.NewGuid();
                var r5 = b.Move(now, op5, new(startB.X, startB.Y, startB.Z)); var r4 = a.Move(now, op4, new(startA.X, startA.Y, startA.Z));
                b.Send(r5); b.Next(r5.RequestId, 20);
                a.Send(r4); a.Next(r4.RequestId, 20);
                var r6 = a.Move(now, op6, Toward(now.A(), s.OffsetA, Short)); a.Send(r6);
                var superseded = a.Final(r4.RequestId, 20); var final6 = a.Final(r6.RequestId, 120); var final5 = b.Final(r5.RequestId, 120);
                disk = paths.Evidence(name); group = paths.Group(name);
                s.Check("T2.7 a seat replaces its own order; the other seat's movement continues", superseded is { Status: "Superseded", Receipt: null } && final6?.Status == "Accepted" && final5?.Status == "Accepted"
                    && disk is { Revision: 2, Receipts: 4, Head: 2 } && group.All.All(r => r.Operation.Id != op4) && group.HeadGroup.Select(r => r.Operation.Id).SequenceEqual([op5, op6])
                    && host.Logged("operation-abandoned").Length == 1,
                    $"A's replaced order: {superseded?.Status}, no receipt; A's new order and B's order: {final6?.Status}, {final5?.Status} together at revision {disk.Revision}; {disk.Receipts} receipts in all, none for the replaced order");
                now = a.State(); restA = At(now.A()); restB = At(now.B()); receiptsAtStop = now.Receipts.Length; digestAtStop = now.Digest;
                s.Stop(host);
            }
            using (var host = s.Start(name))
            {
                Suite.Listening(host);
                var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
                var disk = paths.Evidence(name);
                var dupB = b.Ask(b.Move(state, opB, targetB0));
                s.Check("T2.8 host restart restores both characters and every receipt", state.Revision == 2 && state.Digest == digestAtStop && disk.Digest == disk.HeadDigest && state.Receipts.Length == receiptsAtStop
                    && Vector3.Distance(At(state.A()), restA) <= 0.05f && Vector3.Distance(At(state.B()), restB) <= 0.05f && dupB.Status == "Duplicate" && host.Logged("admitted").Length == 0,
                    $"fresh process at revision {state.Revision}, digest equals the witness head; A {Vector3.Distance(At(state.A()), restA):0.0000} and B {Vector3.Distance(At(state.B()), restB):0.0000} units from their committed positions; "
                    + $"{state.Receipts.Length} receipts; B's first order again: {dupB.Status}");
                s.Stop(host);
            }
        }

        // ---- T3: one seat leaves while the other continues; re-attachment to an operation in flight ----
        if (s.Wanted("T3"))
        {
            string name = s.Clone("t3");
            using var host = s.Start(name);
            Suite.Listening(host);
            var (a, b, state) = Join(s, host); using var _a = a;
            Guid opA = Guid.NewGuid(), opB = Guid.NewGuid();
            string personB = b.Session!.Person;
            var rb = b.Move(state, opB, Toward(state.B(), s.OffsetB)); b.Send(rb); var admittedB = b.Next(rb.RequestId, 20);
            var ra = a.Move(state, opA, Toward(state.A(), s.OffsetA, Short)); a.Send(ra); a.Next(ra.RequestId, 20);
            b.Dispose();   // seat B's connection ends in the middle of its walk
            var left = host.Wait("player-left", 10);
            var finalA = a.Final(ra.RequestId, 120);
            var disk = paths.Evidence(name); var group = paths.Group(name);
            s.Check("T3.1 a seat that disconnects in mid-walk does not stop the other, and its operation is still decided", admittedB?.Kind == PlayWire.AdmittedKind && left is { } l && l.GetProperty("inFlight").GetInt32() == 1
                && finalA is { Status: "Accepted" } && disk is { Revision: 1, Receipts: 2, Head: 1, Pending: null } && group.HeadGroup.Select(r => r.Operation.Id).SequenceEqual([opB, opA]),
                $"seat B left with its movement in flight; seat A: {finalA?.Status}; on disk revision {disk.Revision} with both receipts (the absent seat's operation was committed with the group)");
            var now = a.State(); var restB = At(now.B());
            var solo = a.Move(now, Guid.NewGuid(), Toward(now.A(), s.OffsetA, -Short)); a.Send(solo);
            var soloFinal = a.Final(solo.RequestId, 120);
            s.Check("T3.2 the remaining seat plays on alone", soloFinal?.Status == "Accepted" && paths.Evidence(name) is { Revision: 2, Receipts: 3, Head: 2 } && Vector3.Distance(At(a.State().B()), restB) <= 0.05f,
                $"seat A alone: {soloFinal?.Status} at revision 2; seat B's character stands where its committed walk ended");
            using var b2 = new Control(host.Port);
            var back = b2.Hello(instance.InviteB, "B");
            var dup = b2.Ask(b2.Move(back.State!, opB, rb.Target!));
            s.Check("T3.3 the returning seat has its person and learns its result", back.Status == "Current" && b2.Session!.Person == personB && back.State!.Receipts.Any(r => r.Operation == opB)
                && dup.Status == "Duplicate" && dup.Receipt?.Operation == opB && Vector3.Distance(At(back.State.B()), restB) <= 0.05f && paths.Evidence(name).Receipts == 3,
                $"seat B rejoined as the same person at revision {back.State?.Revision}; its interrupted order: {dup.Status} with the receipt; nothing was executed again");
            // Leave in mid-walk and come back before the walk ends: the same operation id is re-attached, not run twice.
            now = b2.State(); Guid opC = Guid.NewGuid();
            var rc = b2.Move(now, opC, Toward(now.B(), s.OffsetB, -1)); b2.Send(rc); b2.Next(rc.RequestId, 20);
            b2.Dispose();
            using var b3 = new Control(host.Port);
            Response? hello3 = null;
            for (int i = 0; i < 40 && (hello3 = b3.Hello(instance.InviteB, "B")).Status != "Current"; i++) Thread.Sleep(50);
            var retry = b3.Move(hello3!.State ?? now, opC, rc.Target!); b3.Send(retry);
            var reattached = b3.Next(retry.RequestId, 20); var finalC = PlayWire.Provisional(reattached?.Kind ?? "") ? b3.Final(retry.RequestId, 120) : reattached;
            disk = paths.Evidence(name);
            s.Check("T3.4 reconnecting during the walk re-attaches the operation; it runs once", reattached is not null && (PlayWire.Provisional(reattached.Kind) || reattached.Status == "Duplicate")
                && finalC is { Receipt: not null } && finalC.Status is "Accepted" or "Duplicate" && finalC.Receipt.Operation == opC && disk is { Revision: 3, Receipts: 4, Head: 3 }
                && host.Logged("admitted").Count(x => x.GetProperty("operation").GetGuid() == opC) == 1,
                $"the same order from the new connection: `{reattached?.Kind}` {reattached?.Status}, then {finalC?.Status} with its receipt; the host admitted that operation once; revision {disk.Revision}, {disk.Receipts} receipts");
            s.Stop(host);
        }

        // ---- T4: the host process dies inside a commit group, or a commit fails ----
        void GroupKill(string id, string point, long worldAfter, long headAfter, int pendingReceipts, bool recovered, string what)
        {
            if (!s.Wanted(id)) return;
            string name = s.Clone(id.ToLowerInvariant());
            Guid opA = Guid.NewGuid(), opB = Guid.NewGuid(); Vector3 startA, startB; Request ra, rb;
            using (var host = s.Start(name, "kill:" + point))
            {
                Suite.Listening(host);
                var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
                startA = At(state.A()); startB = At(state.B());
                (ra, rb, var admittedA, var admittedB) = Overlap(s, a, b, state, opA, opB);
                var finalA = a.Final(ra.RequestId, 90); var finalB = b.Final(rb.RequestId, 5);
                bool died = host.WaitExit(60) && host.Logged("fault").Length == 1;
                var disk = paths.Evidence(name); var group = paths.Group(name);
                s.Check($"{id}.1 killed at {point} ({what})", admittedA?.Kind == PlayWire.AdmittedKind && admittedB?.Kind == PlayWire.AdmittedKind && finalA is null && finalB is null && died
                    && disk.Revision == worldAfter && disk.Head == headAfter && (disk.Pending is not null) == (pendingReceipts > 0) && group.PendingReceipts == (disk.Revision == disk.Head ? pendingReceipts : 0)
                    && (worldAfter == 0 ? disk.Receipts == 0 : disk.Receipts == 2),
                    $"both admitted, neither got a final answer; on disk: world revision {disk.Revision} with {disk.Receipts} receipts, witness head {disk.Head}, pending {(disk.Pending is { } p ? $"revision {p}" : "none")}");
            }
            using (var host = s.Start(name))
            {
                Suite.Listening(host);
                var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
                var disk = paths.Evidence(name); var group = paths.Group(name);
                if (recovered)
                {
                    s.Check($"{id}.2 the whole group recovered, nothing executed", state.Revision == 1 && disk is { Revision: 1, Head: 1, Pending: null, Receipts: 2 } && disk.Digest == disk.HeadDigest
                        && host.Logged("admitted").Length == 0 && group.HeadGroup.Select(r => r.Operation.Id).SequenceEqual([opB, opA]),
                        $"fresh host at revision {state.Revision}, witness head {disk.Head}, pending cleared; both receipts of the group present, in host order");
                    var againA = a.Ask(a.Move(state, opA, ra.Target!)); var againB = b.Ask(b.Move(state, opB, rb.Target!));
                    s.Check($"{id}.3 both retries return Duplicate", againA.Status == "Duplicate" && againB.Status == "Duplicate" && againA.Receipt?.Operation == opA && againB.Receipt?.Operation == opB
                        && paths.Evidence(name) is { Revision: 1, Receipts: 2 } && host.Logged("admitted").Length == 0, "Duplicate with each seat's own receipt; two receipts in total");
                }
                else
                {
                    s.Check($"{id}.2 nothing of the group was durable", state.Revision == 0 && disk is { Revision: 0, Head: 0, Pending: null, Receipts: 0 } && state.Receipts.Length == 0
                        && Vector3.Distance(At(state.A()), startA) <= 0.05f && Vector3.Distance(At(state.B()), startB) <= 0.05f,
                        $"fresh host at revision 0, no receipt; A {Vector3.Distance(At(state.A()), startA):0.0000} and B {Vector3.Distance(At(state.B()), startB):0.0000} units from their committed positions (the arrived walk and the partial walk are both gone)");
                    var (ra2, rb2, _, _) = Overlap(s, a, b, state, opA, opB);
                    var finalA = a.Final(ra2.RequestId, 120); var finalB = b.Final(rb2.RequestId, 120);
                    var after = paths.Evidence(name);
                    s.Check($"{id}.3 both retries execute once", finalA?.Status == "Accepted" && finalB?.Status == "Accepted" && after is { Revision: 1, Receipts: 2, Head: 1, Pending: null },
                        $"the same operation ids: {finalA?.Status}, {finalB?.Status}; exactly {after.Receipts} receipts at revision {after.Revision}");
                }
                s.Stop(host);
            }
        }
        GroupKill("T4A", "mid-walk-overlap", 0, 0, 0, false, "both walking");
        GroupKill("T4B", "first-arrival", 0, 0, 0, false, "A arrived, B still walking");
        GroupKill("T4C", "after-prepare", 0, 0, 2, true, "pending entry durable, world file not yet replaced");
        GroupKill("T4D", "world-after-publish", 1, 0, 2, true, "world file replaced, witness not yet advanced");
        GroupKill("T4E", "after-witness-advance", 1, 1, 0, true, "fully durable, neither acknowledgment sent");

        void GroupThrow(string id, string point, string expected)
        {
            if (!s.Wanted(id)) return;
            string name = s.Clone(id.ToLowerInvariant());
            using var host = s.Start(name, "throw:" + point);
            Suite.Listening(host);
            var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
            Guid opA = Guid.NewGuid(), opB = Guid.NewGuid(); var startA = At(state.A()); var startB = At(state.B());
            var (ra, rb, _, _) = Overlap(s, a, b, state, opA, opB);
            var finalA = a.Final(ra.RequestId, 120); var finalB = b.Final(rb.RequestId, 120);
            var disk = paths.Evidence(name);
            if (expected == "NotCommitted")
            {
                var now = a.State();
                s.Check($"{id}.1 failure at {point}: the whole group is NotCommitted and rolled back", finalA is { Status: "NotCommitted", Receipt: null } && finalB is { Status: "NotCommitted", Receipt: null }
                    && disk is { Revision: 0, Receipts: 0, Head: 0, Pending: null } && now.Execution != state.Execution && Vector3.Distance(At(now.A()), startA) <= 0.05f && Vector3.Distance(At(now.B()), startB) <= 0.05f
                    && host.Logged("resync-sent").Length == 1,
                    $"A: {finalA?.Status}, B: {finalB?.Status}; revision 0, no receipt; live world reloaded (new execution); A {Vector3.Distance(At(now.A()), startA):0.0000} and B {Vector3.Distance(At(now.B()), startB):0.0000} units from their committed positions");
                var old = a.Ask(a.Move(state, opA, ra.Target!));
                var (ra2, rb2, _, _) = Overlap(s, a, b, now, opA, opB);
                var againA = a.Final(ra2.RequestId, 120); var againB = b.Final(rb2.RequestId, 120);
                s.Check($"{id}.2 old binding refused; both retries execute once", old.Status == "OldExecution" && againA?.Status == "Accepted" && againB?.Status == "Accepted" && paths.Evidence(name) is { Revision: 1, Receipts: 2, Head: 1 },
                    $"old binding: {old.Status}; retries: {againA?.Status}, {againB?.Status}; two receipts at revision 1");
            }
            else
            {
                var group = paths.Group(name);
                s.Check($"{id}.1 failure at {point}: the whole group is {expected}", finalA is { Receipt: not null } && finalB is { Receipt: not null } && finalA.Status == expected && finalB.Status == expected
                    && finalA.Receipt.Operation == opA && finalB.Receipt.Operation == opB && disk is { Revision: 1, Receipts: 2, Head: 1, Pending: null } && disk.Digest == disk.HeadDigest && finalA.State!.Digest == disk.Digest
                    && group.HeadGroup.Length == 2,
                    $"A: {finalA?.Status}, B: {finalB?.Status}, each with its receipt; world revision {disk.Revision}, witness head {disk.Head}, digests equal");
                var now = a.State();
                var againA = a.Ask(a.Move(now, opA, ra.Target!)); var againB = b.Ask(b.Move(now, opB, rb.Target!));
                s.Check($"{id}.2 both retries return Duplicate", againA.Status == "Duplicate" && againB.Status == "Duplicate" && paths.Evidence(name) is { Revision: 1, Receipts: 2 }, "Duplicate twice; two receipts in total");
            }
            s.Stop(host);
        }
        GroupThrow("T4F", "after-capture", "NotCommitted");
        GroupThrow("T4G", "prepare-mid-write", "NotCommitted");
        GroupThrow("T4H", "world-before-publish", "RecoveredAccepted");
        GroupThrow("T4I", "advance-mid-write", "RecoveredAccepted");

        // A committed movement, then the other seat's movement interrupted by a kill: the committed one survives, the partial one leaves no trace.
        if (s.Wanted("T4J"))
        {
            string name = s.Clone("t4j"); Guid opA = Guid.NewGuid(), opB = Guid.NewGuid(); Vector3 restA, startB; Request rb; Receipt? receiptA;
            using (var host = s.Start(name, "kill:mid-walk-later"))
            {
                Suite.Listening(host);
                var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
                startB = At(state.B());
                var ra = a.Move(state, opA, Toward(state.A(), s.OffsetA, Short)); a.Send(ra);
                var finalA = a.Final(ra.RequestId, 120); receiptA = finalA?.Receipt;
                var now = b.State(); restA = At(now.A());
                rb = b.Move(now, opB, Toward(now.B(), s.OffsetB)); b.Send(rb);
                var admittedB = b.Next(rb.RequestId, 20); var finalB = b.Final(rb.RequestId, 60);
                bool died = host.WaitExit(60) && host.Logged("fault").Length == 1;
                var disk = paths.Evidence(name);
                s.Check("T4J.1 killed during B's walk after A's commit", finalA?.Status == "Accepted" && admittedB?.Kind == PlayWire.AdmittedKind && finalB is null && died && disk is { Revision: 1, Receipts: 1, Head: 1, Pending: null },
                    $"A: {finalA?.Status} at revision 1; B admitted, then the host died in the middle of B's walk; on disk revision {disk.Revision}, {disk.Receipts} receipt");
            }
            using (var host = s.Start(name))
            {
                Suite.Listening(host);
                var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
                var dupA = a.Ask(a.Move(state, opA, Toward(state.A(), s.OffsetA)));
                var retry = b.Move(state, opB, rb.Target!); b.Send(retry);
                var finalB = b.Final(retry.RequestId, 120); var disk = paths.Evidence(name);
                s.Check("T4J.2 the accepted operation is restored once, the partial one not at all", state.Revision == 1 && state.Receipts.Length == 1 && state.Receipts[0] == receiptA && Vector3.Distance(At(state.A()), restA) <= 0.05f
                    && Vector3.Distance(At(state.B()), startB) <= 0.05f && dupA.Status is "Duplicate" or "OperationConflict" && finalB?.Status == "Accepted" && disk is { Revision: 2, Receipts: 2, Head: 2 },
                    $"fresh host at revision 1 with A's receipt; A {Vector3.Distance(At(state.A()), restA):0.0000} units from its committed position, B {Vector3.Distance(At(state.B()), startB):0.0000} units from where it stood before its unfinished walk; "
                    + $"B's retry: {finalB?.Status}, revision {disk.Revision}, {disk.Receipts} receipts");
                s.Stop(host);
            }
        }

        // ---- T5: the format 2 rules, checked on a real committed group (decode only, nothing is published) ----
        if (s.Wanted("T5"))
        {
            string name = s.Clone("t5");
            using (var host = s.Start(name))
            {
                Suite.Listening(host);
                var (a, b, state) = Join(s, host); using var _a = a; using var _b = b;
                var (ra, rb, _, _) = Overlap(s, a, b, state, Guid.NewGuid(), Guid.NewGuid());
                a.Final(ra.RequestId, 120); b.Final(rb.RequestId, 120);
                s.Stop(host);
            }
            var (real, witness) = paths.Read(name); var c = real.Checkpoint; var zero = paths.Read(s.BaseName).Container.Checkpoint;
            string Refused(QualificationCheckpoint bad)
            {
                try { QualificationContainer.Decode(QualificationContainer.Encode(bad), c.World); return ""; }
                catch (QualificationRecoveryRequired e) { return e.Message; }
            }
            if (c.Receipts.Length != 2) s.Check("T5.1 format 2 container rules", false, "the group did not commit");
            else
            {
                var first = c.Receipts[0]; var second = c.Receipts[1];
                string samePerson = Refused(c with { Receipts = [first, second with { Operation = second.Operation with { Person = first.Operation.Person }, Result = second.Result with { Person = first.Operation.Person.ToString() } }] });
                string gap = Refused(c with { Revision = 3, Receipts = [first, second with { AcceptedRevision = 3 }] });
                string behind = Refused(c with { Revision = 2 });
                string oldShared = Refused(c with { Receipts = [first with { Version = 1 }, second] });
                string asOne = Refused(c with { Version = 1 });
                string sameId = Refused(c with { Receipts = [first, second with { Operation = second.Operation with { Id = first.Operation.Id } }] });
                bool ok = QualificationContainer.Extends(zero, c);
                bool rewrite = QualificationContainer.Extends(zero, c with { Receipts = [first, second with { AcceptedRevision = 0 }] });
                bool addToOld = QualificationContainer.Extends(c, c with { Revision = 2, Receipts = [.. c.Receipts, second with { Operation = second.Operation with { Id = Guid.NewGuid() }, AcceptedRevision = 1 }] });
                bool empty = QualificationContainer.Extends(c, c with { Revision = 2 });
                bool downgrade = QualificationContainer.Extends(c, c with { Version = 1, Revision = 2, Receipts = [.. c.Receipts, second with { Operation = second.Operation with { Id = Guid.NewGuid() }, AcceptedRevision = 2 }] });
                s.Check("T5.1 format 2 container rules", real.Checkpoint.Version == 2 && Refused(c) == "" && samePerson.Contains("one person") && gap.Contains("sequence") && behind.Contains("sequence")
                    && oldShared.Contains("sequence") && asOne.Length > 0 && sameId.Contains("Duplicate"),
                    $"the committed group decodes; refused: two receipts of one person in a revision; a skipped revision; a revision without a receipt; a version 1 receipt sharing a revision; the same container declared format 1; one operation id twice");
                s.Check("T5.2 publication step rules", ok && !rewrite && !addToOld && !empty && !downgrade && witness.Version == 1 && witness.Committed.Length == 2 && witness.Committed[1].ParentDigest == witness.Committed[0].Digest,
                    "revision 0 to the two-receipt revision 1 is a valid step; refused: a new receipt not accepted at the new revision, a receipt added to an old revision, a revision with no new receipt, a step back to format 1; the witness chain links the two revisions");
            }
        }
    }

    // ---- M: worlds made by FG1/FG2 (container format 1, one seat) under the FG3 host ----
    public static void Legacy(Suite s)
    {
        var paths = s.Paths;
        // A world as the FG2 build of 2026-11-11 left it, when that run's data is still on this machine; otherwise a format 1 world made now.
        bool Fg2(string name)
        {
            string one = "s5-" + name["base-".Length..];
            try
            {
                return File.Exists(paths.Manifest(name)) && paths.Instance(name) is { Version: 1, Seats: null } && Directory.Exists(paths.World(one)) && File.Exists(paths.Manifest(one))
                    && paths.Read(name).Container.Checkpoint is { Version: 1, Revision: 0 } && paths.Read(one) is var r && r.Container.Checkpoint is { Version: 1, Revision: 1 } && r.Witness.Pending is null;
            }
            catch (IOException) { return false; }
        }
        string? fixtureZero = Directory.GetDirectories(Path.Combine(paths.Data, "worlds"), "base-*").Select(d => Path.GetFileName(d)!).Where(Fg2).Order().LastOrDefault();
        string? fixtureOne = fixtureZero is null ? null : "s5-" + fixtureZero["base-".Length..];
        bool real = fixtureZero is not null;
        string origin = real ? $"written by the FG2 build (run {fixtureZero!["base-".Length..]})" : "format 1, made by this build with --seats 1 --format 1";
        string zeroName = "m0-" + s.RunId;
        if (real) paths.Clone(fixtureZero!, zeroName);
        else
        {
            using var genesis = new HostProcess(paths, zeroName, 0, Path.Combine(s.OutDir, "legacy-genesis.log"), mode: "genesis", extra: ["--seats", "1", "--format", "1"]);
            if (genesis.Wait("initialized", 600) is null || !genesis.WaitExit(30)) { s.Check("M0 legacy world", false, genesis.Errors); return; }
        }
        var legacy = paths.Instance(zeroName);
        Seating.NumberA = 0; Seating.NumberB = 0;
        try
        {
            string name = real ? "m1-" + s.RunId : zeroName;
            if (real) paths.Clone(fixtureOne!, name);
            var before = paths.Read(name).Container; byte[] bytesBefore = File.ReadAllBytes(Path.Combine(paths.World(name), "committed.q3"));
            Guid op = Guid.NewGuid(); Position target = new(0, 0, 0); string v1Digest = before.Digest; Vector3 rest = default;
            using (var host = s.Start(name))
            {
                Suite.Listening(host);
                using var b = new Control(host.Port);
                string seatB = b.Hello(legacy.Invite, "B").Status;
                using var a = new Control(host.Port);
                var hello = a.Hello(legacy.Invite, "A"); var state = hello.State!;
                bool untouched = File.ReadAllBytes(Path.Combine(paths.World(name), "committed.q3")).AsSpan().SequenceEqual(bytesBefore);
                Response? old = before.Checkpoint.Receipts.Length == 0 ? null
                    : a.Ask(new Request(Wire.Version, "move", Guid.NewGuid(), before.Checkpoint.Receipts[0].Operation.Id, state.A().Binding, new(0, 0, 0), Session: a.Session!.Id, Revision: state.Revision));
                s.Check("M1 an FG1/FG2 world is opened and served as it is", before.Checkpoint.Version == 1 && legacy is { Version: 1, Seats: null } && hello.Status == "Current" && state.Revision == before.Checkpoint.Revision
                    && state.Digest == before.Digest && state.Receipts.Length == before.Checkpoint.Receipts.Length && state.People.Length == 1 && seatB == "JoinDenied" && untouched
                    && (old is null || old.Status is "Duplicate" or "OperationConflict"),
                    $"world {origin}: container format 1 at revision {before.Checkpoint.Revision} with {before.Checkpoint.Receipts.Length} receipt(s); the FG3 host serves it with the same digest and did not rewrite the file; "
                    + $"seat A joins with the old invitation, seat B does not exist ({seatB})" + (old is null ? "" : $"; its FG2 operation id again: {old.Status}"));
                Response? result = null; var start = At(state.A());
                foreach (var dir in new[] { s.OffsetA }.Concat(Directions))
                {
                    state = a.State(); op = Guid.NewGuid(); target = Toward(state.A(), dir);
                    var request = a.Move(state, op, target); a.Send(request);
                    if (a.Next(request.RequestId, 20)?.Kind != PlayWire.AdmittedKind) continue;
                    result = a.Final(request.RequestId, 120);
                    if (result?.Status == "Accepted") break;
                }
                var (after, witness) = paths.Read(name); long r = before.Checkpoint.Revision;
                rest = result?.State is { } rs ? At(rs.A()) : default;
                s.Check("M2 its first FG3 commit upgrades it to format 2 through the ordinary publication", result is { Status: "Accepted" } && after.Checkpoint is { Version: 2 } && after.Checkpoint.Revision == r + 1
                    && after.Checkpoint.Receipts.Length == before.Checkpoint.Receipts.Length + 1 && after.Checkpoint.Receipts.Take(before.Checkpoint.Receipts.Length).SequenceEqual(before.Checkpoint.Receipts)
                    && after.Checkpoint.Receipts.Take(before.Checkpoint.Receipts.Length).All(x => x.Version == 1) && after.Checkpoint.Receipts[^1] is { Version: 2 } && witness.Version == 1 && witness.Pending is null
                    && witness.Committed[^1].Digest == after.Digest && witness.Committed[^1].ParentDigest == v1Digest && witness.Committed[^2].Digest == v1Digest,
                    $"{result?.Status}: revision {r} (format 1) -> revision {after.Checkpoint.Revision} (format {after.Checkpoint.Version}); the {before.Checkpoint.Receipts.Length} version 1 receipt(s) are kept unchanged in front of the new version 2 receipt; "
                    + "the witness entry of the new revision names the format 1 digest as its parent");
                s.Stop(host);
            }
            using (var host = s.Start(name))
            {
                Suite.Listening(host);
                using var a = new Control(host.Port);
                var state = a.Hello(legacy.Invite, "A").State!;
                var dup = a.Ask(a.Move(state, op, target));
                s.Check("M3 the upgraded world restarts", state.Revision == before.Checkpoint.Revision + 1 && Vector3.Distance(At(state.A()), rest) <= 0.05f && dup.Status == "Duplicate" && host.Logged("world-loaded").Last().GetProperty("format").GetInt32() == 2,
                    $"fresh host at revision {state.Revision}, format 2; the character is {Vector3.Distance(At(state.A()), rest):0.0000} units from its committed position; the order again: {dup.Status}");
                s.Stop(host);
            }

            // A format 1 pending candidate, as an FG2 host killed after its witness prepare would leave it: reconciled without executing anything.
            if (real)
            {
                string pendingName = "m4-" + s.RunId; paths.Clone(fixtureZero!, pendingName);
                var candidate = paths.Read(fixtureOne!).Container; var instance = paths.Instance(pendingName);
                using (var lineage = QualificationLineage.Open(paths.World(pendingName), paths.Witness(pendingName), instance.World, instance.Witness))
                    lineage.Prepare(candidate.Checkpoint, paths.Read(pendingName).Container, lineage.Ticket, null);
                var prepared = paths.Read(pendingName);
                using var host = s.Start(pendingName);
                Suite.Listening(host);
                using var a = new Control(host.Port);
                var state = a.Hello(instance.Invite, "A").State!; var disk = paths.Evidence(pendingName); var now = paths.Read(pendingName).Container;
                s.Check("M4 a format 1 pending candidate left by FG2 is reconciled, not executed", prepared.Witness.Pending is { Revision: 1 } p && p.Digest == candidate.Digest && prepared.Container.Checkpoint.Revision == 0
                    && state.Revision == 1 && disk is { Revision: 1, Head: 1, Pending: null, Receipts: 1 } && now.Digest == candidate.Digest && now.Checkpoint.Version == 1 && host.Logged("admitted").Length == 0
                    && state.Receipts.Single().Operation == candidate.Checkpoint.Receipts[0].Operation.Id,
                    "before the start: world at revision 0, witness holding the FG2 run's own revision 1 container as pending; the FG3 host publishes exactly those bytes (same digest, still format 1), advances the witness and executes nothing");
                s.Stop(host);
            }
            else s.Check("M4 a format 1 pending candidate left by FG2 is reconciled, not executed", true, "NOT EXECUTED: no FG2-built world with a committed receipt is on this machine to take a format 1 candidate from");
        }
        finally { Seating.From(s.Instance); }
    }
}

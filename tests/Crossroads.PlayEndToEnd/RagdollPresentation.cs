// Kenshi: Crossroads C11 assignment 6. GPL-3.0-or-later.
// GKO: a body knocked out while running lies and gets up where the host has it, on both real graphical clients, and nothing moves it there
// without a host frame. GFX5 (run 20261126-110030) recorded six authority violations on the clients, each two or three ticks after a body came
// round: the client's own ragdoll (whose physics carried a falling body on, 0.8 to 41 units from where the host has it: the host runs no ragdolls)
// stood the character at its root on getting up (RagdollSystem.StartGetUp), and while down the ragdoll set the body's position every step (the
// monitor left downed bodies out). The correction (engine diff replica-ragdoll; ReplicaClient): on a replica the ragdolls only present the bodies
// (RagdollSystem.Presenting), every body takes the host's frames, and the monitor checks downed bodies too. GKOC is the control arm: the same play
// with the ragdolls as before (CROSSROADS_TEST_RAGDOLL_LOCAL=1, test-only); it passes when the monitor sees the defect.
using System.Numerics;
using System.Text.Json;
using static Crossroads.Play.Tests.TwoClients;

namespace Crossroads.Play.Tests;

static class RagdollPresentation
{
    public static void Run(Suite s, bool control)
    {
        string id = control ? "GKOC" : "GKO";
        string name = s.Clone(control ? "gkoc" : "gko");
        var host = CoopScene.StartHost(s, name);
        Player? A = null, B = null;
        try
        {
            if (host.Wait("listening", 240) is null) { s.Check(id + "0 host", false, host.Errors); return; }
            var scene = new CoopScene(s, host);
            ulong nB = Seating.NumberB;
            (string, string)[] env = control ? [("CROSSROADS_TEST_RAGDOLL_LOCAL", "1")] : [];
            A = Boot(s, $"client{id}-A", host.Port, "A", out var bootA, env)!; B = Boot(s, $"client{id}-B", host.Port, "B", out var bootB, env)!;
            JsonElement? Settled(Player p) => CoopScene.Await(() => p.Game.Log("coop"), l => L(l, "mismatched") == 0 && l.GetProperty("groundEqual").GetBoolean(), 240);
            if (bootA is null || bootB is null || Settled(A) is null || Settled(B) is null) { s.Check(id + "1 two clients joined", false, $"boot {bootA}/{bootB}"); return; }
            void Camera(Player p, Vector3 at) => p.Game.Send($"camera set --pos {I(at.X)} {I(at.Z)} --zoom 90", 5);
            string ownB = B.Body(nB) ?? "--none";

            // B runs east (a move order through the game's own command); the knock-out comes while it is on the move.
            var from = Pos(B.Own());
            Camera(A, from); Camera(B, from);
            var order = B.Order(ownB, from.X + 600, from.Z);
            var running = CoopScene.Await(() => B.Game.Log("applied"), l => l.GetProperty("speed").GetSingle() > 20 && Vector2.Distance(new(Pos(l).X, Pos(l).Z), new(from.X, from.Z)) > 40, 20);
            int violationRowsA = A.Game.Log("authority-violation").Length, violationRowsB = B.Game.Log("authority-violation").Length;
            int offRowsA = A.Game.Log("ragdoll-off").Length, offRowsB = B.Game.Log("ragdoll-off").Length;
            // The summaries count from the join (0 before the first one).
            long violationsA = A.Game.Authority() is { } a0 ? L(a0, "violations") : 0, violationsB = B.Game.Authority() is { } b0 ? L(b0, "violations") : 0;
            long koFrom = scene.HostTick();
            if (running is { } r) { Camera(A, Pos(r)); Camera(B, Pos(r)); }
            var ko = scene.Command("knockout", nB, seconds: 6);
            var downOn = new[] { A, B }.Select(p => CoopScene.Await(() => p.Game.Log("body-applied"), l => CoopScene.U(l, "person") == nB && L(l, "ht") >= koFrom && l.GetProperty("wentDown").GetBoolean(), 30)).ToArray();
            // B's top speed in the 60 host ticks (2 s) before its client applied the knock-out: it was running into it (the host stops a body it knocks out).
            float speedAtKo = downOn[1] is { } dB ? B.Game.Log("applied").Where(l => L(l, "ht") < L(dB, "ht") && L(l, "ht") >= L(dB, "ht") - 60).Select(l => l.GetProperty("speed").GetSingle()).DefaultIfEmpty(-1).Max() : -1;
            void Shot(Player p, string file) => p.Game.Send("screenshot " + Path.Combine(s.OutDir, file + ".png"), 20);
            Thread.Sleep(1500); Shot(A, $"{id.ToLowerInvariant()}-down-A"); Shot(B, $"{id.ToLowerInvariant()}-down-B");
            var upOn = new[] { A, B }.Select(p => CoopScene.Await(() => p.Game.Log("body-applied"), l => CoopScene.U(l, "person") == nB && L(l, "ht") >= koFrom && l.GetProperty("cameRound").GetBoolean(), 90)).ToArray();
            // The get-up blend (0.75 s) and the next two authority summaries (every 150 ticks) on both clients.
            long upAt = upOn.Where(u => u is not null).Select(u => L(u!.Value, "ht")).DefaultIfEmpty(koFrom).Max();
            Thread.Sleep(400); Shot(A, $"{id.ToLowerInvariant()}-getting-up-A"); Shot(B, $"{id.ToLowerInvariant()}-getting-up-B");
            Thread.Sleep(11500);
            // The game's own get-up clip ("standing up ...") on B's character after it came round: B's own rows on client B, its peer rows on client A.
            int GetUps(Player p, string kind) => p.Game.Log(kind).Where(l => (kind == "applied" || CoopScene.U(l, "n") == nB) && L(l, "ht") >= koFrom)
                .Count(l => l.GetProperty("layers").EnumerateArray().Any(x => x[0].GetString()!.Contains("standing up", StringComparison.OrdinalIgnoreCase)));
            int upClipA = GetUps(A, "peer"), upClipB = GetUps(B, "applied");
            var aEnd = A.Game.Authority(); var bEnd = B.Game.Authority();
            int newViolations = A.Game.Log("authority-violation").Length - violationRowsA + B.Game.Log("authority-violation").Length - violationRowsB;
            long countedViolations = Has(aEnd) && Has(bEnd) ? L(aEnd!.Value, "violations") - violationsA + L(bEnd!.Value, "violations") - violationsB : -1;
            var offRows = A.Game.Log("ragdoll-off").Skip(offRowsA).Concat(B.Game.Log("ragdoll-off").Skip(offRowsB)).ToArray();
            long samples = (Has(aEnd) ? L(aEnd!.Value, "ragdollSamples") : 0) + (Has(bEnd) ? L(bEnd!.Value, "ragdollSamples") : 0);
            float worstOff = offRows.Select(o => o.GetProperty("off").GetSingle()).DefaultIfEmpty(0).Max();
            bool presenting = Has(aEnd) && Has(bEnd) && aEnd!.Value.TryGetProperty("ragdollsPresenting", out var pa) && pa.ValueKind == JsonValueKind.True
                && bEnd!.Value.TryGetProperty("ragdollsPresenting", out var pb) && pb.ValueKind == JsonValueKind.True;
            bool played = order is not null && running is not null && ko.Status == "Done" && speedAtKo > 20 && downOn.All(d => d is { } x && x.GetProperty("ragdoll").GetBoolean()) && upOn.All(u => u is not null)
                && upClipA > 0 && upClipB > 0;
            string playText = $"B ordered east ({(order is null ? "not forwarded" : "forwarded")}), running at up to {speedAtKo:0.0} units/s in the 2 s before it went down; knock-out {ko.Status}; "
                + $"down on A {(downOn[0] is { } d0 ? L(d0, "ht").ToString() : "never")} and B {(downOn[1] is { } d1 ? L(d1, "ht").ToString() : "never")} (the game's ragdoll), came round on A {(upOn[0] is { } u0 ? L(u0, "ht").ToString() : "never")} and B {(upOn[1] is { } u1 ? L(u1, "ht").ToString() : "never")}; the game's get-up clip in {upClipA} rows on A, {upClipB} on B; "
                + $"screenshots {id.ToLowerInvariant()}-down-A/B, {id.ToLowerInvariant()}-getting-up-A/B";
            string monitorText = $"authority violations from the knock-out through getting up: {newViolations} rows, {countedViolations} counted; whole-body ragdoll samples {samples}, "
                + $"{offRows.Length} lying off their body (worst {worstOff:0.00} units); presenting {presenting}";
            s.Measures[$"c11a6.{id.ToLowerInvariant()}"] = new { speedAtKo, newViolations, countedViolations, samples, offRows = offRows.Length, worstOff, presenting, koFrom, upAt };
            if (!control)
            {
                s.Check("GKO1 B knocked out while running: down and back up on both clients (the game's ragdoll and get-up)", played, playText);
                s.Check("GKO2 nothing moved a body without a host frame, down or getting up, and each ragdoll lay over its body (both clients)",
                    played && presenting && newViolations == 0 && countedViolations == 0 && samples > 0 && offRows.Length == 0, monitorText);
                // After getting up: B's character on both clients where the host has it (each client's own rows are the host's applied frames).
                var hostRows = host.Logged("frame-sample").Where(x => CoopScene.Tick(x) > upAt + 60).ToDictionary(x => CoopScene.Tick(x));
                float Worst(Player p, string kind) => p.Game.Log(kind).Where(l => kind == "applied" || CoopScene.U(l, "n") == nB).Where(l => hostRows.ContainsKey(L(l, "ht")))
                    .Select(l => { var h = hostRows[L(l, "ht")].GetProperty("people").EnumerateArray().First(q => q[0].GetUInt64() == nB); return Vector2.Distance(new(Pos(l).X, Pos(l).Z), new(h[2].GetSingle(), h[3].GetSingle())); })
                    .DefaultIfEmpty(float.NaN).Max();
                float onB = Worst(B, "applied"), onA = Worst(A, "peer");
                s.Check("GKO3 after getting up B stands where the host has it, on both clients", played && onA <= 0.05f && onB <= 0.05f,
                    $"host frame samples after host tick {upAt + 60}: worst distance of B's character on client B {onB:0.000}, on client A {onA:0.000}");
            }
            else
            {
                s.Check("GKOC1 control arm (the ragdolls as before the correction): the monitor sees the client's ragdoll move the body", played && !presenting && (newViolations > 0 || offRows.Length > 0),
                    playText + "; " + monitorText);
            }
        }
        finally
        {
            A?.Game.Dispose(); B?.Game.Dispose();
            s.Stop(host);
        }
    }
}

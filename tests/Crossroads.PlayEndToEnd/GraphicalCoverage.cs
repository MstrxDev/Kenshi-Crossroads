// Kenshi: Crossroads FG5. GPL-3.0-or-later.
// Two real Meitou graphical clients take the two characters into distant regions through the game's own order command (each order forwarded to the
// host and authorized there), each camera following its own character; then seat B's client is closed and started again in the far region, and its
// world shows that region's people where the host has them, moving as the host moves them (docs/fg5-coverage.md).
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using static Crossroads.Play.Tests.TwoClients;

namespace Crossroads.Play.Tests;

static class GraphicalCoverage
{
    static long Tick(JsonElement l) => l.TryGetProperty("tick", out var t) ? t.GetInt64() : -1;

    public static void Run(Suite s, string kenshi)
    {
        var paths = s.Paths; var instance = s.Instance;
        var roads = Roads.Load(kenshi, Path.Combine(paths.Data, "mods.cfg"));
        Vector2 west = new(-58900, -1150), east = new(-43300, 4720);
        var shots = new List<string>();
        void Screenshot(Player p, string name) { string file = Path.Combine(s.OutDir, name + ".png"); shots.Add(file); p.Game.Send("screenshot " + file, 20); }
        void Camera(Player p, Vector3 at) => p.Game.Send($"camera set --pos {I(at.X)} {I(at.Z)} --zoom 220", 5);

        string name = s.Clone("g5"); int port = s.NextPort();
        using var host = new HostProcess(paths, name, port, Path.Combine(s.OutDir, name + "-host.log"));
        if (host.Wait("listening", 180) is null) { s.Check("GFX5.0 host", false, host.Errors); return; }
        var A = Boot(s, "client5-A", port, "A", out var bootA)!; using var gameA = A.Game;
        var B = Boot(s, "client5-B", port, "B", out var bootB)!; using var gameB = B.Game;
        if (bootA is null || bootB is null) { s.Check("GFX5.1 two clients take the characters into distant regions", false, $"a client did not reach the world screen (A: {bootA}, B: {bootB})"); return; }
        gameA.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0); gameB.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);

        // ---- the walk apart, one order per waypoint, through each client's own order command ----
        Vector3 posA = Pos(A.Own()), posB = Pos(B.Own());
        var wpA = Roads.Waypoints(posA, roads.Route(posA, west), 500); var wpB = Roads.Waypoints(posB, roads.Route(posB, east), 500);
        int ia = 0, ib = 0, acceptedA = 0, acceptedB = 0, retried = 0;
        Guid? lastA = null, lastB = null;
        Vector3? Target(ref int i, List<Vector3> points, Vector3 at)
        {
            while (i < points.Count && Vector2.Distance(new(points[i].X, points[i].Z), new(at.X, at.Z)) < 15) i++;
            if (i >= points.Count) return null;
            var t = points[i]; var d = Vector2.Distance(new(t.X, t.Z), new(at.X, at.Z));
            if (d <= 580) return t;
            var step = Vector2.Normalize(new Vector2(t.X - at.X, t.Z - at.Z)) * 550;
            return new(at.X + step.X, t.Y, at.Z + step.Y);
        }
        var watch = Stopwatch.StartNew();
        while ((ia < wpA.Count || ib < wpB.Count) && watch.Elapsed.TotalSeconds < 900 && !gameA.Exited && !gameB.Exited)
        {
            posA = Pos(A.Own()); posB = Pos(B.Own());
            var ta = Target(ref ia, wpA, posA); var tb = Target(ref ib, wpB, posB);
            int ra = A.Results(), rb = B.Results();
            Guid? oa = null, ob = null;
            if (ta is { } x && tb is { } y) (oa, ob) = Pair(A, x.X, x.Z, B, y.X, y.Z);
            else if (ta is { } x1) oa = A.Order(A.Body(A.Number) ?? "--none", x1.X, x1.Z);
            else if (tb is { } y1) ob = B.Order(B.Body(B.Number) ?? "--none", y1.X, y1.Z);
            var resA = oa is null ? null : A.Result(ra, 240); var resB = ob is null ? null : B.Result(rb, 240);
            bool okA = resA?.GetProperty("status").GetString() == "Accepted", okB = resB?.GetProperty("status").GetString() == "Accepted";
            if (okA) { acceptedA++; ia++; lastA = oa; }
            if (okB) { acceptedB++; ib++; lastB = ob; }
            // A walk that ended short stays where it got to (FG1); the next order goes on toward the next waypoint.
            if (oa is not null && !okA) { retried++; ia++; }
            if (ob is not null && !okB) { retried++; ib++; }
            Thread.Sleep(600);   // the clients apply the final frames of the walk
            Camera(A, Pos(A.Own())); Camera(B, Pos(B.Own()));
        }
        var arrivedA = Arrived(host, lastA); var arrivedB = Arrived(host, lastB);
        var window = Coverage_Window(host);
        string? cA = Centre(window, "A"), cB = Centre(window, "B");
        var seenA = Seen(arrivedA, A, A.Number); var seenB = Seen(arrivedB, B, B.Number);
        // No authority violation, and every placement a client made is a step the host itself made in one tick, not a gap in what the client was
        // sent. C11 A6 closure: tied by PlacementMatch (same person and execution, a host step observed at consecutive ticks between the two frames
        // the client applied, every tick of the window observed, consistent with the client's displacement, each step used once).
        var placementRows = new List<object>();
        bool Far(Player p, out string text)
        {
            var a = p.Game.Authority(); var snaps = p.Game.Log("snap");
            var verdicts = TwoClients.Placements(snaps, host);
            bool hostMade = verdicts.All(v => v.Verdict == PlacementVerdict.Matched);
            placementRows.Add(new { seat = p.Seat, placements = verdicts.Select(v => new { person = v.P?.Person, after = v.P?.After, ht = v.P?.Ht, verdict = v.Verdict.ToString(), hostTick = v.Step?.Tick, phase = v.Step?.Phase, v.Why }) });
            text = Has(a) ? $"{p.Seat}: violations {L(a!.Value, "violations")}, placements {L(a.Value, "snaps")}: " + string.Join(", ", verdicts.GroupBy(v => v.Verdict).Select(g => $"{g.Count()} {g.Key}"))
                + (hostMade ? "" : " [" + PlacementMatch.Summary([.. verdicts.Where(v => v.Verdict != PlacementVerdict.Matched)]) + "]") + $", phase {a.Value.GetProperty("phase").GetString()}" : $"{p.Seat}: no authority line";
            return Has(a) && L(a!.Value, "violations") == 0 && a.Value.GetProperty("phase").GetString() == "Live" && hostMade && snaps.Length >= Math.Min(L(a.Value, "snaps"), 20);
        }
        bool cleanA = Far(A, out var textA), cleanB = Far(B, out var textB);
        var hostSteps = PlacementMatch.Steps(host); var stepCoverage = PlacementMatch.Coverage(host);
        int stepDuplicates = PlacementMatch.Duplicates(hostSteps);
        var lastCoverage = stepCoverage.LastOrDefault();
        s.Measures["c11a6.gfx5.placements"] = new { clients = placementRows, hostSteps = hostSteps.Length, gaps = hostSteps.Count(x => !x.Verified), duplicates = stepDuplicates,
            holdSteps = hostSteps.Count(x => x.Phase == "hold"), coverage = lastCoverage };
        bool apart = cA is not null && cB is not null && (Math.Abs(Z(cA).X - Z(cB).X) >= 3 || Math.Abs(Z(cA).Y - Z(cB).Y) >= 3);
        Screenshot(A, "client5-A-far-west"); Screenshot(B, "client5-B-far-east");
        s.Check("GFX5.1 two real clients take the two characters into distant regions; each shows its own walk as the host ran it", ia >= wpA.Count && ib >= wpB.Count && apart
            && seenA.Ok && seenB.Ok && cleanA && cleanB && stepDuplicates == 0 && hostSteps.All(x => x.Verified),
            $"{acceptedA} + {acceptedB} orders given through the game's own order command, forwarded and accepted ({retried} ended short and were followed by the next waypoint); host block centres {cA} and {cB}, three or more zones apart; "
            + $"A's last walk on client A: {seenA.Text}; B's last walk on client B: {seenB.Text}; {textA}; {textB}; host one-tick steps over 60 units "
            + $"(observed after every engine tick; coverage ticks {lastCoverage.FirstTick}-{lastCoverage.LastTick}, {lastCoverage.Observed} observed, {lastCoverage.Missing} missing, "
            + $"{hostSteps.Count(x => !x.Verified)} gap(s), {stepDuplicates} duplicate record(s)): "
            + string.Join(", ", hostSteps.Where(x => x.Verified).Select(j => $"person {j.Person} at tick {j.Tick} ({j.Phase}), height {j.From.Y:0} to {j.To.Y:0}")));
        s.Measures["fg5.gfx.walkSeconds"] = Math.Round(watch.Elapsed.TotalSeconds);

        // ---- seat B's client closes and starts again in the far region ----
        gameB.Quit();
        Await(host, "coverage-viewers", l => l.GetProperty("reason").GetString() == "left B", 20);
        var checkpointRevision = paths.Evidence(name).Revision;
        var B2 = Boot(s, "client5-B-far", port, "B", out var bootB2)!; using var gameB2 = B2.Game;
        var joined = gameB2.Log("joined").FirstOrDefault();
        if (bootB2 is null || !Has(joined)) { s.Check("GFX5.2 a client started in the far region shows that region's people where the host has them, moving", false, "client B did not return"); return; }
        var (container, _) = paths.Read(name);
        var saved = container.Save.Characters.Select(c => Meitou.Simulation.QualificationPerson.Parse(c.GameState?.Strings.GetValueOrDefault(Meitou.Simulation.QualificationIdentityFields.Person))?.Number)
            .Where(n => n is not null).Select(n => n!.Value).ToHashSet();
        gameB2.WaitLog("replica", 60, l => l.GetProperty("matched").GetInt32() > 0);
        Thread.Sleep(12000);
        var cameraB = gameB2.Log("camera").FirstOrDefault(); var ownB = Pos(B2.Own());

        // Two samples, at least 8 s apart, each at a host tick the host sampled too.
        (int Near, int Matched, int Later, float Worst, Dictionary<ulong, Vector2> At, long Tick)? Sample(long after)
        {
            var hostSamples = host.Logged("frame-sample").ToDictionary(x => L(x, "tick"));
            var sample = gameB2.Log("people").LastOrDefault(p => L(p, "ht") > after && hostSamples.ContainsKey(L(p, "ht")));
            if (!Has(sample)) return null;
            Dictionary<ulong, (string Name, float X, float Z)> Of(JsonElement e) => e.GetProperty("people").EnumerateArray().ToDictionary(p => p[0].GetUInt64(), p => (p[1].GetString()!, p[2].GetSingle(), p[3].GetSingle()));
            var hs = Of(hostSamples[L(sample, "ht")]); var cs = Of(sample);
            var me = hs[B2.Number];
            var near = hs.Where(p => p.Key != Seating.NumberA && p.Key != Seating.NumberB && Vector2.Distance(new(p.Value.X, p.Value.Z), new(me.X, me.Z)) <= 3000).ToArray();
            var known = near.Where(p => saved.Contains(p.Key)).ToArray();
            int matched = known.Count(p => cs.TryGetValue(p.Key, out var c) && c.Name == p.Value.Name);
            float worst = known.Where(p => cs.ContainsKey(p.Key)).Select(p => Vector2.Distance(new(cs[p.Key].X, cs[p.Key].Z), new(p.Value.X, p.Value.Z))).DefaultIfEmpty(float.NaN).Max();
            return (known.Length, matched, near.Length - known.Length, worst, known.ToDictionary(p => p.Key, p => new Vector2(p.Value.X, p.Value.Z)), L(sample, "ht"));
        }
        var first = Sample(0);
        Thread.Sleep(9000);
        var second = first is { } f ? Sample(f.Tick + 240) : null;
        int moved = first is { } a1 && second is { } a2 ? a1.At.Count(p => a2.At.TryGetValue(p.Key, out var q) && Vector2.Distance(p.Value, q) > 1) : 0;
        Camera(B2, ownB); Screenshot(B2, "client5-B-far-returned");
        bool cleanB2 = Far(B2, out var textB2);
        s.Check("GFX5.2 a client started in the far region shows that region's people where the host has them, moving", first is { Near: >= 5 } f1 && f1.Matched == f1.Near && f1.Worst <= 0.05f
            && second is { } f2 && f2.Matched == f2.Near && f2.Worst <= 0.05f && moved >= 3 && cleanB2 && L(joined, "revision") == checkpointRevision
            && Has(cameraB) && Vector2.Distance(new(F(cameraB, "x"), F(cameraB, "z")), new(ownB.X, ownB.Z)) <= 50,
            first is { } g1 && second is { } g2
                ? $"client B joined at revision {L(joined, "revision")} with its camera on its character at ({ownB.X:0}, {ownB.Z:0}); host tick {g1.Tick}: {g1.Matched} of {g1.Near} host NPCs within 3000 units that the checkpoint holds are on the client under the same person number and name, worst position difference {g1.Worst:0.0000}; "
                    + $"host tick {g2.Tick}: {g2.Matched} of {g2.Near}, worst {g2.Worst:0.0000}; {moved} of them moved in between, on host and client alike; NPCs the host made after that checkpoint, not shown (FG2 limitation 1): {g1.Later}; {textB2}"
                : "no client sample at a host-sampled tick");
        s.Measures["fg5.gfx.screenshots"] = shots;
        gameA.Quit(); gameB2.Quit();
        File.WriteAllText(paths.StopFile(name), ""); host.WaitExit(30);
    }

    static (int X, int Y) Z(string zone) { var p = zone.Split('.'); return (int.Parse(p[0]), int.Parse(p[1])); }
    static string? Centre(JsonElement window, string seat) =>
        window.GetProperty("coverage").GetProperty("centres").EnumerateArray().Where(c => c.GetProperty("seat").GetString() == seat).Select(c => c.GetProperty("centre").GetString()).FirstOrDefault();

    static JsonElement? Await(HostProcess host, string kind, Func<JsonElement, bool> where, double seconds)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < seconds)
        {
            foreach (var l in host.Logged(kind)) if (where(l)) return l;
            Thread.Sleep(200);
        }
        return null;
    }

    // The next report window after now (its centres are the engine's).
    static JsonElement Coverage_Window(HostProcess host)
    {
        long now = host.Logged("world-advancing").Select(Tick).DefaultIfEmpty(0).Max();
        return Await(host, "world-advancing", l => Tick(l) > now, 30) ?? host.Logged("world-advancing").Last();
    }
}

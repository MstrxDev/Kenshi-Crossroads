// Kenshi: Crossroads C11 assignment 6: a two-player session of a tester's length on the authoritative host (Stage 3, owner-authorized). GPL-3.0-or-later.
// Two real Meitou graphical clients stay joined for CROSSROADS_SOAK_MINUTES (default 30). Each player walks their own character every minute;
// every five minutes the clients' and the host's memory, the host's tick rate and the session counters are sampled. It checks what the short
// suites cannot: nothing disconnects, halts or breaks authority over a session of that length; every order is accepted; memory stays bounded and
// the host does not slow down.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Crossroads.Play.Tests;

static class Soak
{
    static long L(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : -1;
    static double Median(IEnumerable<double> values) { var v = values.Order().ToArray(); return v.Length == 0 ? double.NaN : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2; }
    static (long WorkingMb, long PrivateMb) Memory(int pid)
    {
        try { using var p = Process.GetProcessById(pid); p.Refresh(); return (p.WorkingSet64 / (1024 * 1024), p.PrivateMemorySize64 / (1024 * 1024)); }
        catch (ArgumentException) { return (-1, -1); }
    }

    public static void Run(Suite s)
    {
        double minutes = double.TryParse(Environment.GetEnvironmentVariable("CROSSROADS_SOAK_MINUTES"), NumberStyles.Float, CultureInfo.InvariantCulture, out double m) && m > 0 ? m : 30;
        string name = s.Clone("soak"); int port = s.NextPort();
        using var host = new HostProcess(s.Paths, name, port, Path.Combine(s.OutDir, name + "-host.log"));
        if (host.Wait("listening", 180) is null) { s.Check("SOAK0 host", false, host.Errors); return; }
        var A = TwoClients.Boot(s, "soak-A", port, "A", out var bootA)!; using var gameA = A.Game;
        var B = TwoClients.Boot(s, "soak-B", port, "B", out var bootB)!; using var gameB = B.Game;
        if (bootA is null || bootB is null) { s.Check("SOAK0 two clients join", false, $"world screens: A {bootA}, B {bootB}"); return; }
        gameA.WaitLog("own", 60); gameB.WaitLog("own", 60); Thread.Sleep(5000);
        var samples = new List<(double Minute, long AMb, long BMb, long HostMb, double Hz, long Tick)>();
        int sent = 0, accepted = 0; var refusals = new List<string>();
        var clock = Stopwatch.StartNew(); int turn = 0; double nextSample = 0;
        while (clock.Elapsed.TotalMinutes < minutes && !gameA.Exited && !gameB.Exited)
        {
            foreach (var p in new[] { A, B })
            {
                var own = p.Own();
                if (own.ValueKind != JsonValueKind.Object || p.Body(p.Number) is not { } body) continue;
                int before = p.Results();
                float dx = (turn + (p.Seat == "A" ? 0 : 1)) % 2 == 0 ? 160 : -160;
                if (p.Order(body, own.GetProperty("x").GetSingle() + dx, own.GetProperty("z").GetSingle()) is null) continue;
                sent++;
                var r = p.Result(before, 120);
                string status = r is { } x ? CoopScene.Str(x, "status") : "no answer";
                if (status == "Accepted") accepted++; else refusals.Add($"{p.Seat}@{clock.Elapsed.TotalMinutes:0}: {status}");
            }
            turn++;
            if (clock.Elapsed.TotalMinutes >= nextSample)
            {
                var hz = host.Logged("world-advancing").TakeLast(10).Select(l => l.TryGetProperty("window", out var w) && w.TryGetProperty("hz", out var h) ? h.GetDouble() : double.NaN).Where(v => !double.IsNaN(v));
                samples.Add((Math.Round(clock.Elapsed.TotalMinutes, 1), Memory(gameA.ProcessId).WorkingMb, Memory(gameB.ProcessId).WorkingMb, Memory(host.ProcessId).PrivateMb, Median(hz),
                    host.Logged("world-advancing").Select(CoopScene.Tick).DefaultIfEmpty(0).Max()));
                nextSample += 5;
            }
            Thread.Sleep(TimeSpan.FromSeconds(60) - TimeSpan.FromSeconds(Math.Min(50, 2 * 2)));
        }
        double soaked = clock.Elapsed.TotalMinutes;
        var final = (Minute: Math.Round(soaked, 1), AMb: Memory(gameA.ProcessId).WorkingMb, BMb: Memory(gameB.ProcessId).WorkingMb, HostMb: Memory(host.ProcessId).PrivateMb,
            Hz: Median(host.Logged("world-advancing").TakeLast(10).Select(l => l.TryGetProperty("window", out var w) && w.TryGetProperty("hz", out var h) ? h.GetDouble() : double.NaN).Where(v => !double.IsNaN(v))),
            Tick: host.Logged("world-advancing").Select(CoopScene.Tick).DefaultIfEmpty(0).Max());
        samples.Add(final);
        File.WriteAllText(Path.Combine(s.OutDir, "soak-samples.json"), JsonSerializer.Serialize(samples.Select(x => new { x.Minute, clientAWorkingMb = x.AMb, clientBWorkingMb = x.BMb, hostPrivateMb = x.HostMb, hostHz = x.Hz, hostTick = x.Tick })));

        int left = host.Logged("player-left").Length, haltsA = gameA.Log("halted").Length, haltsB = gameB.Log("halted").Length;
        bool liveA = gameA.Session() is { } sa && CoopScene.Str(sa, "link") == "Connected", liveB = gameB.Session() is { } sb && CoopScene.Str(sb, "link") == "Connected";
        s.Check($"SOAK1 a {minutes:0}-minute two-player session: both players stay connected the whole time (no seat freed, no reconnection, no halt)",
            soaked >= minutes - 0.5 && left == 0 && haltsA == 0 && haltsB == 0 && liveA && liveB,
            $"{soaked:0.0} min; seats freed by the host: {left}; halts A {haltsA}, B {haltsB}; connected at the end: A {liveA}, B {liveB}");
        s.Check("SOAK2 every order of the session is accepted and committed by the host",
            sent >= 2 * (int)(minutes * 0.8) && accepted == sent, $"{accepted} of {sent} orders accepted{(refusals.Count > 0 ? "; not accepted: " + string.Join(", ", refusals.Take(5)) : "")}");
        var authA = gameA.Log("authority").LastOrDefault(); var authB = gameB.Log("authority").LastOrDefault();
        s.Check("SOAK3 no authority violation on either client over the session (no character moved without a host frame)",
            L(authA, "violations") == 0 && L(authB, "violations") == 0 && L(authA, "checkedTicks") > 0 && L(authB, "checkedTicks") > 0,
            $"A: {L(authA, "checkedTicks")} ticks checked, {L(authA, "violations")} violations; B: {L(authB, "checkedTicks")} ticks checked, {L(authB, "violations")} violations");
        var early = samples.Where(x => x.Minute >= 4.5).FirstOrDefault(); if (early == default) early = samples[0];
        double third = soaked / 3;
        double hzEarly = Median(samples.Where(x => x.Minute <= third).Select(x => x.Hz).Where(v => !double.IsNaN(v)));
        double hzLate = Median(samples.Where(x => x.Minute >= 2 * third).Select(x => x.Hz).Where(v => !double.IsNaN(v)));
        long growA = final.AMb - early.AMb, growB = final.BMb - early.BMb, growHost = final.HostMb - early.HostMb;
        bool memoryOk = growA <= Math.Max(600, early.AMb * 0.3) && growB <= Math.Max(600, early.BMb * 0.3) && growHost <= Math.Max(400, early.HostMb * 0.3);
        bool rateOk = !double.IsNaN(hzEarly) && !double.IsNaN(hzLate) && hzLate >= hzEarly * 0.85;
        s.Check("SOAK4 memory stays bounded and the host does not slow down over the session",
            memoryOk && rateOk && final.Tick > early.Tick,
            $"from minute {early.Minute} to {final.Minute}: client A {early.AMb} -> {final.AMb} MB, client B {early.BMb} -> {final.BMb} MB (working set), host {early.HostMb} -> {final.HostMb} MB (private); "
                + $"host tick rate {hzEarly:0.0} Hz (first third) -> {hzLate:0.0} Hz (last third); host tick {early.Tick} -> {final.Tick}; samples in soak-samples.json");
        s.Measures["c11a6.soak.minutes"] = Math.Round(soaked, 1);
        s.Measures["c11a6.soak.orders"] = sent;
        gameA.Quit(); gameB.Quit();
        File.WriteAllText(s.Paths.StopFile(name), ""); host.WaitExit(60);
    }
}

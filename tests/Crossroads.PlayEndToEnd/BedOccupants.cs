// Kenshi: Crossroads v0.1.0-alpha.1 pre-release correction: upstream #1568, engine-free (BO). GPL-3.0-or-later.
// At the v0.24.0 pin a shared bed's occupants are a List<CharacterId> (Locks/Fixtures.cs, Fixture._occupants). The host's parallel thinks read it
// (FixtureRegistry.HeldCount's foreach, from AiSystem.GameDesire -> HasBed -> HomeBedClaims.Of) while another partition's think gets a sleeper out
// of the bed or puts one in (GetOutOfBed and LeaveBed -> RemoveOccupant; EnterBed -> PruneOccupants and AddOccupant): the reader throws
// InvalidOperationException ("Collection was modified"), which stops the shared world and drops every player. The host thinks in parallel as soon
// as the world holds 64 character slots (World.MakePartitions), which a populated town always does. Upstream fixed it in v0.24.1 (3e3ce9daf:
// copy-on-write occupants, readers take a snapshot, writers serialised); Crossroads backports that commit verbatim as the stored diff
// src/Crossroads.Replica/Engine/bed-occupants-v0.24.0.diff. BO runs the real engine type without a Kenshi world (safe while the owner plays):
// BO1 the issue's interleaving, forced: a reader thread enumerates the bed's Occupants exactly as HeldCount does; after its first sleeper a writer
//     thread takes the second sleeper out (GetOutOfBed's change) and puts a third in (EnterBed's change); then the reader goes on. The two threads
//     take turns at fixed points, so the result never depends on timing: the uncorrected engine throws, every time.
// BO2 the engine's own reader and scheduler: FixtureRegistry.HeldCount in a loop on two WorkerPool partitions while two others enter and leave the
//     same bed, for a fixed number of rounds; no exception, every count 0 (no table holds these ids) and the resident sleeper still there, once.
//     A race, so on the uncorrected engine it fails with high probability, not certainty: BO1 is the deterministic distinction.
// BO3 the occupant rules unchanged (controls, the same on both engines): entry order, no duplicates, None ignored, removal keeps the others' order,
//     prune, the Occupant setter replaces the set, Occupant is the first entry, Capacity from the bed's operators.
// tools/engine-ab.ps1 -Checks BO runs the same checks on the engine without the diff.
using Meitou.Simulation;
using Meitou.Simulation.Locks;

namespace Crossroads.Play.Tests;

static class BedOccupantsChecks
{
    static Fixture Bed(int operators) =>
        new() { Id = "bo-bed", Building = "bo-house", Kind = FixtureKind.Bed, Bed = new BedData(6, "sleepinbed", 1) { Operators = operators } };

    static string Ids(IEnumerable<CharacterId> ids) => "[" + string.Join(", ", ids) + "]";

    static string Failure(Exception? e) => e is null ? "none" : $"{e.GetType().Name}: {e.Message}";

    public static void Run(Action<string, bool, string> check)
    {
        Interleaving(check);
        Partitions(check);
        Rules(check);
    }

    /// <summary>BO1: the reader and the writer take turns at fixed points (two semaphores), each on its own thread as two think partitions are.</summary>
    static void Interleaving(Action<string, bool, string> check)
    {
        var bed = Bed(3);
        CharacterId a = new(1, 1), b = new(2, 1), c = new(3, 1);
        bed.AddOccupant(a);
        bed.AddOccupant(b);
        using var firstRead = new SemaphoreSlim(0);
        using var written = new SemaphoreSlim(0);
        var seen = new List<CharacterId>();
        Exception? readerFailure = null, writerFailure = null;
        bool writerRan = false, readerResumed = false;
        var reader = new Thread(() =>
        {
            bool first = true;
            try
            {
                foreach (var id in bed.Occupants)   // FixtureRegistry.HeldCount's loop
                {
                    seen.Add(id);
                    if (!first) continue;
                    first = false;
                    firstRead.Release();
                    readerResumed = written.Wait(TimeSpan.FromSeconds(30));
                }
            }
            catch (Exception e) { readerFailure = e; }
            finally { if (first) firstRead.Release(); }
        }) { Name = "BO1 reader partition" };
        var writer = new Thread(() =>
        {
            try
            {
                if (!firstRead.Wait(TimeSpan.FromSeconds(30))) return;
                bed.RemoveOccupant(b);   // GetOutOfBed / LeaveBed
                bed.AddOccupant(c);      // EnterBed
                writerRan = true;
            }
            catch (Exception e) { writerFailure = e; }
            finally { written.Release(); }
        }) { Name = "BO1 writer partition" };
        reader.Start();
        writer.Start();
        bool joined = reader.Join(TimeSpan.FromSeconds(60)) & writer.Join(TimeSpan.FromSeconds(60));
        var after = bed.Occupants.ToArray();
        check("BO1", joined && writerRan && readerResumed && readerFailure is null && writerFailure is null
                && seen.SequenceEqual([a, b]) && after.SequenceEqual([a, c]),
            $"reader enumerated {Ids(seen)} while the writer took {b} out and put {c} in after the first sleeper; reader failure {Failure(readerFailure)}; " +
            $"writer failure {Failure(writerFailure)}; turns kept {joined && writerRan && readerResumed}; occupants after {Ids(after)} " +
            "(expected: the reader finishes on the set it took, [1.1, 2.1], and the bed then holds [1.1, 3.1])");
    }

    /// <summary>BO2: the real reader on the engine's WorkerPool, two partitions reading and two entering and leaving the bed, fixed rounds.</summary>
    static void Partitions(Action<string, bool, string> check)
    {
        const int Rounds = 200, Reads = 2000, Changes = 1000;
        var bed = Bed(3);
        var table = new CharacterTable();
        CharacterId resident = new(10, 1);
        CharacterId[] sleepers = [new(11, 1), new(12, 1)];
        bed.AddOccupant(resident);
        int failures = 0, wrongCounts = 0;
        long reads = 0, changes = 0;
        Exception? first = null;
        using (var pool = new WorkerPool(4))
        {
            for (int round = 0; round < Rounds; round++)
            {
                try
                {
                    pool.ForEach(4, p =>
                    {
                        // Counted per partition and added once at the end, so no shared counter serialises the partitions.
                        if (p < 2)
                        {
                            int done = 0, wrong = 0;
                            for (int i = 0; i < Reads; i++, done++)
                                if (FixtureRegistry.HeldCount(table, bed) != 0) wrong++;
                            Interlocked.Add(ref reads, done);
                            Interlocked.Add(ref wrongCounts, wrong);
                        }
                        else
                        {
                            var id = sleepers[p - 2];
                            int done = 0;
                            for (int i = 0; i < Changes; i++, done++)
                            {
                                bed.PruneOccupants(o => o == id);   // EnterBed prunes before it adds
                                bed.AddOccupant(id);
                                bed.RemoveOccupant(id);             // GetOutOfBed
                            }
                            Interlocked.Add(ref changes, done);
                        }
                    });
                }
                catch (Exception e)
                {
                    failures++;
                    first ??= e;
                    bed.Occupant = resident;   // a failed round may leave the uncorrected list torn: start the next one clean
                }
            }
        }
        var after = bed.Occupants.ToArray();
        check("BO2", failures == 0 && wrongCounts == 0 && after.SequenceEqual([resident]),
            $"{Rounds} rounds on a 4-thread WorkerPool, 2 partitions reading HeldCount ({Reads} each per round) while 2 enter and leave one bed holding " +
            $"{resident} ({Changes} cycles each per round); completed: {reads} reads, {changes} cycles (a partition that threw counts none); " +
            $"failed rounds {failures} (first: {Failure(first)}); wrong counts {wrongCounts}; occupants after {Ids(after)}");
    }

    /// <summary>BO3: the occupant set's own rules, which the correction keeps (controls).</summary>
    static void Rules(Action<string, bool, string> check)
    {
        var bed = Bed(3);
        CharacterId a = new(1, 1), b = new(2, 1), c = new(3, 1), x = new(9, 1);
        var steps = new List<string>();
        bool ok = true;
        void Expect(string step, IEnumerable<CharacterId> want)
        {
            var got = bed.Occupants.ToArray();
            bool same = got.SequenceEqual(want);
            ok &= same;
            steps.Add($"{step} {Ids(got)}{(same ? "" : " expected " + Ids(want))}");
        }
        ok &= bed.Occupant == CharacterId.None && bed.Occupants.Count == 0;
        bed.AddOccupant(a); bed.AddOccupant(b); bed.AddOccupant(c);
        Expect("entered a, b, c:", [a, b, c]);
        bed.AddOccupant(b); bed.AddOccupant(CharacterId.None);
        Expect("b again and None:", [a, b, c]);
        ok &= bed.Occupant == a;
        bed.RemoveOccupant(b);
        Expect("b out:", [a, c]);
        bed.RemoveOccupant(x);
        Expect("absent x out:", [a, c]);
        bed.PruneOccupants(o => o == a);
        Expect("a pruned:", [c]);
        bed.Occupant = b;
        Expect("Occupant = b:", [b]);
        bed.Occupant = CharacterId.None;
        Expect("Occupant = None:", []);
        int capacity = bed.Capacity, single = Bed(0).Capacity;
        ok &= capacity == 3 && single == 1 && FixtureRegistry.HeldCount(new CharacterTable(), bed) == 0;
        check("BO3", ok, string.Join("; ", steps) + $"; Capacity {capacity} (operators 3), {single} (operators 0)");
    }
}

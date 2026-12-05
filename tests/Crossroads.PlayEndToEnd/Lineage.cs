// Kenshi: Crossroads FG2 slice. GPL-3.0-or-later.
// The replica's admission rules, without a game: which frames may be applied, what a resync requires, what halts a replica.
// The same class (src/Crossroads.Replica/Shared/ReplicaLineage.cs) is compiled into the Meitou client.
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Numerics;
using Crossroads.Play;

namespace Crossroads.Play.Tests;

static class LineageChecks
{
    public static void Run(Action<string, bool, string> check)
    {
        Guid world = Guid.NewGuid(), e1 = Guid.NewGuid(), e2 = Guid.NewGuid();
        var r1 = new DurableFact(Guid.NewGuid(), 1, "A1"); var r2 = new DurableFact(Guid.NewGuid(), 2, "B2");

        // Frame format 3 (C11) carries the movement state and the life state; anything else (format 1 or 2 among them) is not a frame.
        var frame = new PlayFrame(world, e1, 3, 77, 12.5, [new(9, new(1, 2, 3), 0.5f, new(4, 0, -4), new(10, 20), 2, 1)], 40000, [new(1, 2, 3)], [new(1, 9, Lifecycle.Created, 70)]);
        var back = PlayFrame.Decode(frame.Encode());
        byte[] old = frame.Encode(); old[3] = (byte)'2';
        bool oldRefused = false; try { PlayFrame.Decode(old); } catch (IOException) { oldRefused = true; }
        var notice = ResyncNotice.Decode(new ResyncNotice(e2, 4, PlayWire.ReasonRollback, [1, 2, 3]).Encode());
        check("L1 frame format 3 and resync notice round-trip", back.World == world && back.Execution == e1 && back.Revision == 3 && back.Tick == 77 && back.People.Length == 1
            && back.People[0] == frame.People[0] && back.Events.SequenceEqual(frame.Events) && oldRefused && notice.Execution == e2 && notice.Revision == 4 && notice.Container.SequenceEqual(new byte[] { 1, 2, 3 }),
            "position, facing, velocity, goal, task, mode and life state survive; a format 2 frame is refused; the notice keeps execution, revision and container");

        var a = new ReplicaLineage(world, e1, 0, []);
        var order = new[] { a.Admit(world, e1, 0, 10), a.Admit(world, e1, 0, 11), a.Admit(world, e1, 0, 11), a.Admit(world, e1, 0, 9), a.Admit(world, e1, 0, 14) };
        check("L2 frames apply in host tick order only", order.SequenceEqual([FrameVerdict.Apply, FrameVerdict.Apply, FrameVerdict.StaleTick, FrameVerdict.StaleTick, FrameVerdict.Apply]) && a.Tick == 14 && a.Applied == 3,
            "ticks 10, 11, 14 applied (a skipped tick is not an error); a repeated and an older tick refused");

        var wrong = new[] { a.Admit(Guid.NewGuid(), e1, 0, 20), a.Admit(world, Guid.NewGuid(), 0, 20), a.Admit(world, e1, 0, 20) };
        check("L3 another world or execution is refused", wrong.SequenceEqual([FrameVerdict.WrongWorld, FrameVerdict.UnknownExecution, FrameVerdict.Apply]) && a.Phase == ReplicaPhase.Live,
            "WrongWorld, UnknownExecution; the replica's own execution still applies");

        var rev = new[] { a.Admit(world, e1, 1, 21), a.Admit(world, e1, 0, 22), a.Admit(world, e1, 1, 22) };
        check("L4 a frame from an older durable revision is refused", rev.SequenceEqual([FrameVerdict.Apply, FrameVerdict.RevisionRegressed, FrameVerdict.Apply]) && a.Revision == 1,
            "revision 0 after revision 1: RevisionRegressed");

        // Rollback: nothing applies between the notice and the verified, loaded checkpoint.
        string? ack = a.Acknowledge(1, [r1]);
        a.BeginResync();
        var during = new[] { a.Admit(world, e1, 1, 23), a.Admit(world, e2, 1, 1) };
        string? accepted = a.AcceptCheckpoint(world, e2, 1, [r1]);
        var verified = a.Admit(world, e2, 1, 1);
        a.Resume();
        var after = new[] { a.Admit(world, e1, 1, 500), a.Admit(world, e2, 1, 1), a.Admit(world, e2, 1, 2) };
        check("L5 resync: no frame applies until the checkpoint is verified and loaded", ack is null && during.SequenceEqual([FrameVerdict.Resyncing, FrameVerdict.Resyncing]) && accepted is null
            && verified == FrameVerdict.Resyncing && after.SequenceEqual([FrameVerdict.PastExecution, FrameVerdict.Apply, FrameVerdict.Apply]) && a.Execution == e2 && a.Phase == ReplicaPhase.Live,
            "old and new execution refused while resyncing, also after verification and before the load; afterwards only the new execution, from its own first tick");

        var b = new ReplicaLineage(world, e1, 2, [r1, r2]);
        b.BeginResync();
        string? behind = b.AcceptCheckpoint(world, e2, 1, [r1]);
        var c = new ReplicaLineage(world, e1, 2, [r1, r2]);
        c.BeginResync();
        string? forked = c.AcceptCheckpoint(world, e2, 2, [r1, r2 with { PayloadHash = "XX" }]);
        var d = new ReplicaLineage(world, e1, 1, [r1]);
        d.BeginResync();
        string? foreign = d.AcceptCheckpoint(Guid.NewGuid(), e2, 1, [r1]);
        check("L6 an incompatible checkpoint halts the replica", behind is not null && behind.Contains("incompatible lineage") && forked is not null && forked.Contains("incompatible lineage") && foreign is not null
            && b.Phase == ReplicaPhase.Halted && c.Phase == ReplicaPhase.Halted && d.Phase == ReplicaPhase.Halted && b.Admit(world, e2, 1, 1) == FrameVerdict.Halted && c.Admit(world, e1, 2, 999) == FrameVerdict.Halted,
            "a checkpoint behind an acknowledged revision, one with a different receipt, one of another world: each refused, and nothing is applied afterwards");

        var f = new ReplicaLineage(world, e1, 0, []);
        for (int i = 0; i < ReplicaLineage.UnknownExecutionLimit - 1; i++) f.Admit(world, e2, 0, i);
        bool stillLive = f.Phase == ReplicaPhase.Live;
        f.Admit(world, e1, 0, 1);   // an applicable frame between them resets the count
        for (int i = 0; i < ReplicaLineage.UnknownExecutionLimit; i++) f.Admit(world, e2, 0, i);
        var g = new ReplicaLineage(world, e1, 2, [r1, r2]);
        string? backwards = g.Acknowledge(1, [r1]);
        check("L7 a host that leaves the replica's lineage halts it", stillLive && f.Phase == ReplicaPhase.Halted && backwards is not null && g.Phase == ReplicaPhase.Halted,
            $"{ReplicaLineage.UnknownExecutionLimit} frames in a row of an execution never announced; a stated durable revision behind the acknowledged one");

        // C11 A4: a reconnection (same execution, the host kept running) and a rejoin after a host restart (a new execution).
        var r3 = new DurableFact(Guid.NewGuid(), 3, "C3");
        var h = new ReplicaLineage(world, e1, 2, [r1, r2]);
        h.Admit(world, e1, 2, 40);
        string? sameOk = h.CheckRejoin(world, e1, 3, [r1, r2, r3]);
        var h2 = h.Rejoined(e1, 3, [r1, r2, r3]);
        var whileLoading = h2.Admit(world, e1, 3, 41);
        h2.Resume();
        var reconnected = new[] { h2.Admit(world, e1, 3, 42), h2.Admit(world, e1, 3, 42) };
        string? restartOk = h2.CheckRejoin(world, e2, 3, [r1, r2, r3]);
        var h3 = h2.Rejoined(e2, 3, [r1, r2, r3]);
        h3.Resume();
        var restarted = new[] { h3.Admit(world, e1, 3, 900), h3.Admit(world, e2, 3, 1) };
        check("L8 rejoin: the same execution (a reconnection) or a new one (a host restart) at or past the held revision is loaded",
            sameOk is null && h.Phase == ReplicaPhase.Live && whileLoading == FrameVerdict.Resyncing && reconnected.SequenceEqual([FrameVerdict.Apply, FrameVerdict.StaleTick])
            && h2.Execution == e1 && h2.DurableRevision == 3 && restartOk is null && restarted.SequenceEqual([FrameVerdict.PastExecution, FrameVerdict.Apply]) && h3.Execution == e2,
            "checked without changing the old lineage; nothing applies while the checkpoint loads; afterwards frames of the session's execution apply, and the execution left behind is refused");

        var k = new ReplicaLineage(world, e1, 2, [r1, r2]);
        k.BeginResync(); k.AcceptCheckpoint(world, e2, 2, [r1, r2]); k.Resume();
        string? behindRejoin = k.CheckRejoin(world, e2, 1, [r1]);
        string? forkRejoin = k.CheckRejoin(world, e2, 3, [r1, r2 with { PayloadHash = "XX" }, r3]);
        string? pastRejoin = k.CheckRejoin(world, e1, 2, [r1, r2]);
        string? otherWorld = k.CheckRejoin(Guid.NewGuid(), e2, 2, [r1, r2]);
        string? gapRejoin = k.CheckRejoin(world, e2, 3, [r1, r2]);
        var joining = ReplicaLineage.Joining(world, e1, 2, [r1, r2]);
        var joinFrame = joining.Admit(world, e1, 2, 5);
        joining.Resume();
        check("L9 rejoin refused: behind the held revision, a forked receipt chain, an execution already left, another world; a first join applies nothing before it is verified",
            behindRejoin?.Contains("incompatible lineage") == true && forkRejoin?.Contains("incompatible lineage") == true && pastRejoin is not null && otherWorld is not null && gapRejoin is not null
            && k.Phase == ReplicaPhase.Live && joinFrame == FrameVerdict.Resyncing && joining.Phase == ReplicaPhase.Live && joining.Admit(world, e1, 2, 6) == FrameVerdict.Apply,
            "each refusal says why and leaves the held lineage untouched; a join made in the game resyncs until its world is checked");
    }
}

/// <summary>A headless subscriber to the host's state channel: the committed checkpoint, then frames and resync notices in stream order.</summary>
sealed class StateStream : IDisposable
{
    readonly TcpClient socket = new();
    public ConcurrentQueue<(byte Type, PlayFrame? Frame, ResyncNotice? Notice, int Index)> Messages { get; } = new();
    public byte[]? Checkpoint;
    int index;

    public StateStream(int port, Guid session)
    {
        socket.Connect("127.0.0.1", port + 1); socket.NoDelay = true;
        socket.GetStream().Write(session.ToByteArray());
        var first = PlayWire.Read(socket.GetStream()) ?? throw new IOException("No checkpoint");
        if (first.Type != PlayWire.CheckpointMessage) throw new IOException("Expected the checkpoint first");
        Checkpoint = first.Payload;
        new Thread(() =>
        {
            try
            {
                while (PlayWire.Read(socket.GetStream()) is { } m)
                    Messages.Enqueue((m.Type, m.Type == PlayWire.FrameMessage ? PlayFrame.Decode(m.Payload) : null, m.Type == PlayWire.ResyncMessage ? ResyncNotice.Decode(m.Payload) : null, index++));
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }) { IsBackground = true }.Start();
    }

    public static Vector3 Of(PlayFrame frame, ulong number) => frame.People.First(p => p.Number == number).Position;
    public void Dispose() => socket.Dispose();
}

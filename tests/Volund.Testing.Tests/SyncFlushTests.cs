using System.Buffers.Binary;
using Volund.Control;
using Volund.Net;
using Volund.Testing;
using Xunit.Abstractions;

namespace Volund.Tests;

// The server offers kept frames immediately before the game's per-peer object sync checks that peer's queue
// (PeerNetwork.BeforeObjectSync, a prefix on ZDOMan.SendZDOs; the kit calls the same ObjectSyncFlush in its game mode).
public class SyncFlushTests
{
    private static readonly Source Source = new("mod.example", "kept");
    private static readonly Source Flood = new("mod.example", "flood");
    private readonly ITestOutputHelper output;

    public SyncFlushTests(ITestOutputHelper output) => this.output = output;

    private static NetKitOptions LockOut(double roundTrip, bool libraryFirst) => new()
    {
        JoinSyncBytes = 1_000_000, RoundTripSeconds = roundTrip, RoundTripJitterSeconds = 0, LibraryUpdatesFirst = libraryFirst
    };

    [Theory]
    // The round trips where, with the game's check first and no jitter, replies waited 22 to 30 s and latch answers
    // timed out before the flush existed.
    [InlineData(0.15, false)]
    [InlineData(0.15, true)]
    [InlineData(0.2, false)]
    [InlineData(0.2, true)]
    public void LockOutCasesAnswerWithinTheBoundInBothOrders(double roundTrip, bool libraryFirst)
    {
        var probe = WorldSyncRefillTests.MeasureJoin(LockOut(roundTrip, libraryFirst));
        output.WriteLine($"rtt {roundTrip} s, {(libraryFirst ? "library first" : "game first")}: {probe}");
        WorldSyncRefillTests.AssertWithinBound(probe);
    }

    [Theory]
    [InlineData(0.15)]
    [InlineData(0.2)]
    public void WithoutTheFlushTheGameFirstOrderMissesTheBound(double roundTrip)
    {
        var probe = WorldSyncRefillTests.MeasureJoin(LockOut(roundTrip, false), setup: kit => kit.SyncFlushOff = true);
        output.WriteLine($"rtt {roundTrip} s, game first, no flush: {probe}");
        Assert.True(probe.MaxReply > WorldSyncRefillTests.ReplyBound || probe.Unanswered > 0 || probe.LatchUnanswered > 0, probe.ToString());
        Assert.True(probe.MaxReply > 10, probe.ToString());
        Assert.True(probe.LatchUnanswered > 0, probe.ToString());
    }

    [Theory]
    [InlineData(0.15)]
    [InlineData(0.2)]
    public void WithoutTheFlushTheLibraryFirstOrderStillAnswers(double roundTrip)
    {
        var probe = WorldSyncRefillTests.MeasureJoin(LockOut(roundTrip, true), setup: kit => kit.SyncFlushOff = true);
        output.WriteLine($"rtt {roundTrip} s, library first, no flush: {probe}");
        WorldSyncRefillTests.AssertWithinBound(probe);
    }

    [Fact]
    public void InTheInstantModeTheFlushChangesNothing()
    {
        // The instant mode refills continuously and has no per-peer check, so there is nothing to run before: replies
        // wait for the whole sync either way, and every one arrives once, in order.
        var options = new NetKitOptions { JoinSyncBytes = 500_000, SyncRefill = SyncRefillMode.Instant };
        var with = WorldSyncRefillTests.MeasureJoin(options);
        var without = WorldSyncRefillTests.MeasureJoin(options, setup: kit => kit.SyncFlushOff = true);
        output.WriteLine($"instant, flush: {with}");
        output.WriteLine($"instant, no flush: {without}");
        Assert.Equal(0, with.Unanswered);
        Assert.NotEmpty(with.ReplyWaits);
        Assert.Equal(without.ReplyWaits, with.ReplyWaits);
        Assert.Equal(without.SyncSeconds, with.SyncSeconds);
        Assert.True(with.MaxReply > 2, with.ToString());
    }

    // Seconds until world sync has queued its last package, with a consumer channel sending `flood` frames of 2,000
    // bytes to the joining client every 20 ms frame (kept 30 s), and kept replies to a request every 0.5 s.
    private static double SyncSeconds(int bytes, bool flush, int flood, out long keptSent)
    {
        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = bytes });
        kit.SyncFlushOff = !flush;
        var client = kit.Clients[0];
        var down = kit.Link(kit.Server, client);
        Channel server = null;
        server = kit.Server.Open(Source, 64, m => server.ToPeer(m.Connection, m.Payload), new ChannelOptions { KeepSeconds = 30 });
        using var serverChannel = server;
        using var clientChannel = client.Open(Source, 64, _ => { });
        using var flooding = kit.Server.Open(Flood, 2000, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        using var sink = client.Open(Flood, 2000, _ => { });
        var payload = new byte[2000];
        double now = 0, nextProbe = 0;
        while (down.SyncBacklogBytes > 0 && now < 900)
        {
            kit.Step(0.02f);
            now += 0.02;
            if (!kit.Server.Ready.Contains(client.Peer)) continue;
            for (int i = 0; i < flood; i++) flooding.ToPeer(client.Peer, payload);
            if (now >= nextProbe && client.Ready.Contains(kit.Server.Peer))
            {
                nextProbe = now + 0.5;
                clientChannel.ToServer(new byte[] { 1 });
            }
        }
        keptSent = kit.Server.KeptSent;
        return now;
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(500_000)]
    [InlineData(1_000_000)]
    [InlineData(3_000_000)]
    public void TheFlushLengthensTheSyncByLittleAtEachJoinSize(int bytes)
    {
        double replies = SyncSeconds(bytes, true, 0, out long repliesKept);
        double repliesOff = SyncSeconds(bytes, false, 0, out _);
        double flood = SyncSeconds(bytes, true, 4, out long floodKept);
        double floodOff = SyncSeconds(bytes, false, 4, out _);
        output.WriteLine(FormattableString.Invariant(
            $"{bytes} B: replies {replies:F2} s with flush, {repliesOff:F2} s without ({repliesKept} kept sent); flood 4 x 2,000 B per frame {flood:F2} s with flush, {floodOff:F2} s without ({floodKept} kept sent)"));
        // Replies: at most a few percent and one second, whatever the size.
        Assert.True(replies - repliesOff <= Math.Max(0.02 * repliesOff, 1.0), $"{replies} vs {repliesOff}");
        // A consumer flooding its kept channel already competes with the sync; before the check it may take at most
        // 2,048 bytes a second of the peer's room.
        // Measured: +3 to +7 %, which is 2,048 B/s of the sync's 55 to 60 KB/s here plus the burst.
        Assert.True(flood - floodOff <= 0.08 * floodOff + 0.2, $"{flood} vs {floodOff}");
    }

    private sealed class QueueTransport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available { get; set; } = true;
        public int Queue { get; set; }
        public readonly List<(long Peer, byte[] Frame)> Sent = new();
        public bool Transmit(long peer, byte[] frame)
        {
            Sent.Add((peer, frame));
            Queue += frame.Length + PeerProtocol.SocketOverhead;
            return true;
        }
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => Queue;
        public void Warn(string error) { }
    }

    private static PeerProtocol Server(QueueTransport t, long local = 1, long server = 1, long remote = 2)
    {
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = local, Server = server };
        p.Connect(remote);
        var hello = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
        p.Receive(remote, hello);
        return p;
    }

    [Fact]
    public void OneCallSendsOnlyWhatFitsUnderTheCapInOrder()
    {
        var t = new QueueTransport();
        var p = Server(t);
        t.Sent.Clear();
        t.Queue = 10240;
        using var ch = p.Open(Source, 1000, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        var c = p.Connection(2);
        for (byte i = 0; i < 6; i++) Assert.Equal(SendResult.Queued, ch.ToPeer(c, Enumerable.Repeat(i, 600).ToArray()));
        // The sync's check finds 6,000 bytes: room for 2,128 under the library's cap, so three 629-byte frames
        // (+64 each for the envelope) and no more; the queue stays at or under 8,128, so the sync still sends.
        t.Queue = 6000;
        p.FlushBeforeSync(2);
        Assert.Equal(3, t.Sent.Count);
        Assert.True(t.Queue <= PeerProtocol.QueueLimit, t.Queue.ToString());
        Assert.True(10240 - t.Queue >= 2048, "the sync keeps the room it needs to send in this check");
        Assert.Equal(new byte[] { 0, 1, 2 }, t.Sent.Select(s => s.Frame[^1]).ToArray());
        Assert.Equal(3, p.KeptCount);
        Assert.Equal(3, p.KeptSent);
        // A full queue: nothing at all.
        p.FlushBeforeSync(2);
        Assert.Equal(3, t.Sent.Count);
        t.Queue = 0;
        p.FlushBeforeSync(2);
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5 }, t.Sent.Select(s => s.Frame[^1]).ToArray());
    }

    [Fact]
    public void ConsumerFramesBeforeTheSyncStayWithinTheirRate()
    {
        var t = new QueueTransport();
        var p = Server(t);
        t.Sent.Clear();
        t.Queue = 10240;
        using var ch = p.Open(Source, 1000, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        var c = p.Connection(2);
        for (byte i = 0; i < 30; i++) Assert.Equal(SendResult.Queued, ch.ToPeer(c, Enumerable.Repeat(i, 600).ToArray()));
        int SentBeforeSync()
        {
            t.Queue = 0;
            int before = t.Sent.Count;
            p.FlushBeforeSync(2);
            return t.Sent.Count - before;
        }
        // 693 bytes each on the queue: the 4,096-byte burst lets six through (the sixth into 62 bytes of debt), then
        // nothing until the allowance, refilled at 2,048 bytes a second, is above zero again.
        Assert.Equal(6, SentBeforeSync());
        Assert.Equal(0, SentBeforeSync());
        t.Now += 0.25;
        Assert.Equal(1, SentBeforeSync());
        t.Now += 0.5;
        Assert.Equal(2, SentBeforeSync());
        // In 5 s: 2,048 bytes a second, give or take one frame of debt at each end.
        int frames = 0;
        for (int step = 0; step < 50; step++) { t.Now += 0.1; frames += SentBeforeSync(); }
        Assert.InRange(frames * 693, 2048 * 5 - 2 * 693, 2048 * 5 + 2 * 693);
        // The library's update still flushes everything that fits, unlimited by the allowance.
        t.Queue = 0;
        p.Update();
        Assert.Equal(30, t.Sent.Count);
    }

    [Fact]
    public void ItNeverRunsOnAClientNorForTheHostsOwnConnection()
    {
        // A client: nothing is ever kept, so the hook reads the counter and returns without asking which peer.
        var ct = new QueueTransport();
        var clientSide = Server(ct, local: 2, server: 1, remote: 1);
        Assert.False(clientSide.IsServer);
        using var clientChannel = clientSide.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        ct.Queue = 10240;
        Assert.Equal(SendResult.Unavailable, clientChannel.ToPeer(clientSide.Connection(1), new byte[] { 1 }, 5));
        var flush = new ObjectSyncFlush((_, e) => throw e);
        flush.Before<long>(clientSide, _ => throw new InvalidOperationException("asked for a peer on a client"), 1);
        clientSide.FlushBeforeSync(1);
        Assert.False(flush.Off);
        Assert.DoesNotContain(ct.Sent, s => s.Frame.Length > 9);

        // A host: remote peers only. The host's own player is never in the sync's peer list, and a call naming it
        // does nothing.
        var ht = new QueueTransport { Queue = 10240 };
        var host = Server(ht);
        using var hostChannel = host.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        Assert.Equal(SendResult.Queued, hostChannel.ToPeer(host.Connection(2), new byte[] { 7 }));
        int before = ht.Sent.Count;
        ht.Queue = 0;
        host.FlushBeforeSync(1);
        Assert.Equal(before, ht.Sent.Count);
        host.FlushBeforeSync(2);
        Assert.Equal(before + 1, ht.Sent.Count);
        Assert.Equal(2, ht.Sent[^1].Peer);
    }

    [Fact]
    public void AFaultSwitchesTheFlushOffAndNeverReachesTheSync()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        using var ch = p.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        Assert.Equal(SendResult.Queued, ch.ToPeer(p.Connection(2), new byte[] { 1 }));
        var faults = new List<(string What, Exception Error)>();
        var flush = new ObjectSyncFlush((what, e) => faults.Add((what, e)));
        int calls = 0;
        long PeerOf(int _) { calls++; throw new InvalidOperationException("peer field moved"); }
        // The call returns normally to the game: no exception escapes.
        flush.Before(p, PeerOf, 0);
        Assert.True(flush.Off);
        var fault = Assert.Single(faults);
        Assert.Equal(ObjectSyncFlush.What, fault.What);
        Assert.IsType<InvalidOperationException>(fault.Error);
        // Off for the session: later calls do nothing, and a failing reporter is contained too.
        flush.Before(p, PeerOf, 0);
        Assert.Equal(1, calls);
        var loud = new ObjectSyncFlush((_, _) => throw new InvalidOperationException("reporting failed"));
        loud.Before(p, PeerOf, 0);
        Assert.True(loud.Off);
        // The per-frame flush from the library's update carries on.
        t.Queue = 0;
        p.Update();
        Assert.Equal(0, p.KeptCount);
        Assert.Equal(1, p.KeptSent);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("client")]
    public void WithNothingKeptACallAllocatesNothing(string role)
    {
        var kit = new NetKit(3);
        for (int i = 0; i < 200; i++) kit.Step();
        var machine = role == "server" ? kit.Server : kit.Clients[0];
        Assert.Equal(0, machine.Protocol.KeptCount);
        var flush = new ObjectSyncFlush(null);
        Func<long, long> peerOf = peer => peer;
        long peer = role == "server" ? kit.Clients[1].Peer : kit.Server.Peer;
        long bytes = Measure(() => flush.Before(machine.Protocol, peerOf, peer));
        output.WriteLine($"{role}: {bytes} B in the best of three 1,000-call windows");
        Assert.True(bytes <= IdleCostTests.BoundPerThousandUpdates, $"{bytes} B");
        Assert.False(flush.Off);
    }

    private static long Measure(Action call)
    {
        for (int i = 0; i < 50; i++) call();
        long best = long.MaxValue;
        for (int window = 0; window < 3; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) call();
            best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return best;
    }
}

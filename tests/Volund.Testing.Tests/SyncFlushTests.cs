using System.Buffers.Binary;
using Volund.Control;
using Volund.Net;
using Volund.Testing;
using Xunit.Abstractions;

namespace Volund.Tests;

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
        Assert.True(replies - repliesOff <= Math.Max(0.02 * repliesOff, 1.0), $"{replies} vs {repliesOff}");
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
        t.Queue = 6000;
        p.FlushBeforeSync(2);
        Assert.Equal(3, t.Sent.Count);
        Assert.True(t.Queue <= PeerProtocol.QueueLimit, t.Queue.ToString());
        Assert.True(10240 - t.Queue >= 2048, "the sync keeps the room it needs to send in this check");
        Assert.Equal(new byte[] { 0, 1, 2 }, t.Sent.Select(s => s.Frame[^1]).ToArray());
        Assert.Equal(3, p.KeptCount);
        Assert.Equal(3, p.KeptSent);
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
        Assert.Equal(6, SentBeforeSync());
        Assert.Equal(0, SentBeforeSync());
        t.Now += 0.25;
        Assert.Equal(1, SentBeforeSync());
        t.Now += 0.5;
        Assert.Equal(2, SentBeforeSync());
        int frames = 0;
        for (int step = 0; step < 50; step++) { t.Now += 0.1; frames += SentBeforeSync(); }
        Assert.InRange(frames * 693, 2048 * 5 - 2 * 693, 2048 * 5 + 2 * 693);
        t.Queue = 0;
        p.Update();
        Assert.Equal(30, t.Sent.Count);
    }

    [Fact]
    public void ItNeverRunsOnAClientNorForTheHostsOwnConnection()
    {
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
        flush.Before(p, PeerOf, 0);
        Assert.True(flush.Off);
        var fault = Assert.Single(faults);
        Assert.Equal(ObjectSyncFlush.What, fault.What);
        Assert.IsType<InvalidOperationException>(fault.Error);
        flush.Before(p, PeerOf, 0);
        Assert.Equal(1, calls);
        var loud = new ObjectSyncFlush((_, _) => throw new InvalidOperationException("reporting failed"));
        loud.Before(p, PeerOf, 0);
        Assert.True(loud.Off);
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

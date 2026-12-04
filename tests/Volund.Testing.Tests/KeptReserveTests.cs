using System.Buffers.Binary;
using Volund.Control;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class KeptReserveTests
{
    private static readonly Source Source = new("mod.example", "kept");
    private static readonly Source Other = new("mod.example", "other");
    private static readonly Source RecordSource = new("example.refill", "records");
    private static readonly byte[] One = { 1 };

    private sealed class QueueTransport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available { get; set; } = true;
        public int Queue { get; set; }
        public readonly List<(long Peer, byte[] Frame)> Sent = new();
        public bool Transmit(long peer, byte[] frame) { Sent.Add((peer, frame)); return true; }
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => Queue;
        public void Warn(string error) { }
    }

    private static PeerProtocol Server(QueueTransport t)
    {
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 1, Server = 1 };
        p.Connect(2);
        var hello = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
        p.Receive(2, hello);
        Assert.Equal(new long[] { 2 }, p.Ready);
        return p;
    }

    private static void KeepSixteen(Channel ch, PeerConnection c, double seconds = 5)
    {
        for (int i = 0; i < 16; i++) Assert.Equal(SendResult.Queued, ch.ToPeerKept(c, One, seconds));
        Assert.Equal(SendResult.RateLimited, ch.ToPeerKept(c, One, seconds));
    }

    [Fact]
    public void TheReplyReserveIsReleasedAfterFlush()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        using var ch = p.Open(Source, 64, _ => { });
        var c = p.Connection(2);
        KeepSixteen(ch, c);
        t.Queue = 0;
        p.Update();
        Assert.Equal(0, p.KeptCount);
        t.Queue = 10240;
        KeepSixteen(ch, c);
    }

    [Fact]
    public void TheReplyReserveIsReleasedAfterExpiry()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        using var ch = p.Open(Source, 64, _ => { });
        var c = p.Connection(2);
        KeepSixteen(ch, c, 1);
        t.Now = 1.1;
        p.Update();
        Assert.Equal(16, p.KeptDrops);
        KeepSixteen(ch, c, 1);
    }

    [Fact]
    public void TheReplyReserveIsReleasedAfterChannelClose()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        var first = p.Open(Source, 64, _ => { });
        var c = p.Connection(2);
        KeepSixteen(first, c);
        first.Dispose();
        Assert.Equal(16, p.KeptDrops);
        using var second = p.Open(Other, 64, _ => { });
        KeepSixteen(second, c);
    }

    [Fact]
    public void TheReplyReserveIsResetAfterTransportLoss()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        using var ch = p.Open(Source, 64, _ => { });
        var c = p.Connection(2);
        KeepSixteen(ch, c);
        t.Available = false;
        p.Update();
        t.Available = true;
        Assert.Equal(16, p.KeptDrops);
        KeepSixteen(ch, c);
    }
}

using System.Buffers.Binary;
using Volund.Control;
using Volund.Net;

namespace Volund.Tests;

// A connection's kept-frame accounts after every frame is dropped at once, and the order of frames on one channel
// when kept and unkept sends mix.
public class KeptLinkAccountingTests
{
    private static readonly Source First = new("mod.example", "accounts.a");
    private static readonly Source Second = new("mod.example", "accounts.b");
    private static readonly Source Third = new("mod.example", "accounts.c");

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
        t.Sent.Clear();
        return p;
    }

    // The last payload byte of each data frame the transport was handed, in order.
    private static byte[] Tails(QueueTransport t) => t.Sent.Where(s => s.Frame[0] == 2).Select(s => s.Frame[^1]).ToArray();

    // Eight 8,000-byte frames on two channels fill the 65,536-byte budget of one connection (each channel may hold
    // half); a ninth is refused. After every kept frame is dropped while the connection stays, the whole budget is
    // free again.
    [Fact]
    public void DroppingEveryKeptFrameOfALiveConnectionFreesItsByteBudget()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        var options = new ChannelOptions { KeepSeconds = 30 };
        using var a = p.Open(First, 8000, _ => { }, options);
        using var b = p.Open(Second, 8000, _ => { }, options);
        using var c = p.Open(Third, 8000, _ => { }, options);
        var big = new byte[8000];
        void Fill()
        {
            for (int i = 0; i < 4; i++)
            {
                Assert.Equal(SendResult.Queued, a.ToPeer(2, big));
                Assert.Equal(SendResult.Queued, b.ToPeer(2, big));
            }
            Assert.Equal(SendResult.RateLimited, c.ToPeer(2, big));
        }
        Fill();
        p.DropKeptWhileUnavailable();
        Assert.Equal(0, p.KeptCount);
        Assert.Equal(8, p.KeptDrops);
        Fill();
    }

    // Closing a channel drops its kept frames and takes them out of the count of kept frames at once; another
    // channel's frame stays and goes out when room returns.
    [Fact]
    public void ClosingAChannelLeavesNoneOfItsFramesCountedAsKept()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        var options = new ChannelOptions { KeepSeconds = 30 };
        var closing = p.Open(First, 64, _ => { }, options);
        using var staying = p.Open(Second, 64, _ => { }, options);
        for (byte i = 1; i <= 3; i++) Assert.Equal(SendResult.Queued, closing.ToPeer(2, new[] { i }));
        Assert.Equal(SendResult.Queued, staying.ToPeer(2, new byte[] { 7 }));
        Assert.Equal(4, p.KeptCount);
        closing.Dispose();
        Assert.Equal(1, p.KeptCount);
        Assert.Equal(3, p.KeptDrops);
        t.Queue = 0;
        p.Update();
        Assert.Equal(0, p.KeptCount);
        Assert.Equal(new byte[] { 7 }, Tails(t));
    }

    // A library reply is kept behind an earlier kept reply of its channel to the same connection even when the queue
    // has room again by the time it is sent, so the two arrive in the order they were made.
    [Fact]
    public void ALaterReplyWaitsBehindAnEarlierKeptReplyOfItsChannel()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        using var ch = p.Open(First, 64, _ => { });
        var to = p.Connection(2);
        Assert.Equal(SendResult.Queued, ch.ToPeerKept(to, new byte[] { 1 }, 5));
        t.Queue = 0;
        Assert.Equal(SendResult.Queued, ch.ToPeerKept(to, new byte[] { 2 }, 5));
        Assert.Empty(Tails(t));
        p.Update();
        Assert.Equal(new byte[] { 1, 2 }, Tails(t));
        Assert.Equal(0, p.KeptCount);
    }

    // A send that is not kept never overtakes a kept frame of its channel to the same connection: with room in the
    // queue it is still refused, and counted, until the kept frame has gone. Another channel is not held back.
    [Fact]
    public void AnUnkeptSendIsRefusedWhileAKeptFrameOfItsChannelWaits()
    {
        var t = new QueueTransport { Queue = 10240 };
        var p = Server(t);
        using var ch = p.Open(First, 64, _ => { });
        using var other = p.Open(Second, 64, _ => { });
        var to = p.Connection(2);
        Assert.Equal(SendResult.Queued, ch.ToPeerKept(to, new byte[] { 1 }, 5));
        t.Queue = 0;
        long refusals = p.QueueRefusals;
        Assert.Equal(SendResult.RateLimited, ch.ToPeer(2, new byte[] { 2 }));
        Assert.Equal(refusals + 1, p.QueueRefusals);
        Assert.Equal(SendResult.Sent, other.ToPeer(2, new byte[] { 9 }));
        Assert.Equal(new byte[] { 9 }, Tails(t));
        p.Update();
        Assert.Equal(SendResult.Sent, ch.ToPeer(2, new byte[] { 3 }));
        Assert.Equal(new byte[] { 9, 1, 3 }, Tails(t));
    }
}

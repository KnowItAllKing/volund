using Volund.Control;
using Volund.Net;

namespace Volund.Tests;

public class PeerNumberChangeTests
{
    private const long Host = 1, A = 2, B = 3, A2 = 4, A3 = 5;
    private static readonly Source Probe = new("example.peers", "renumber");
    private static readonly string[] Kinds = { "Hello", "Ack", "Data", "Relay", "Delivered", "Ask", "Answer", "Joined", "Left" };

    private sealed class Transport : IPeerTransport
    {
        private readonly Func<long, byte[], bool> send;
        private readonly Func<long, int> queued;
        private readonly Func<double> now;
        internal Transport(Func<double> now, Func<long, byte[], bool> send, Func<long, int> queued = null)
        {
            this.now = now;
            this.send = send;
            this.queued = queued ?? (_ => 0);
        }
        public double Now => now();
        public bool Available => true;
        public bool Transmit(long peer, byte[] frame) => send(peer, frame);
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => queued(peer);
        public void Warn(string error) { }
    }

    private sealed class Wire
    {
        internal PeerProtocol Client;
        internal Action<Wire, byte[]> Handler;
        internal int QueuedBytes;
    }

    private sealed class Entry
    {
        internal long Number;
        internal Wire Wire;
    }

    private double now;
    private int accepted;
    private readonly List<string> log = new();
    private readonly Queue<Action> pending = new();
    private readonly PeerProtocol server, a, b;
    private readonly Wire wireA = new(), wireB = new();
    private readonly List<Entry> peers;
    private readonly PeerTable<Entry, Wire> table;

    public PeerNumberChangeTests()
    {
        peers = new List<Entry> { new() { Number = A, Wire = wireA }, new() { Number = B, Wire = wireB } };
        server = new PeerProtocol(new Transport(() => now, ServerSends, peer => peers.Find(p => p.Number == peer)?.Wire.QueuedBytes ?? 0),
            new CallbackGuard(_ => { })) { Local = Host, Server = Host };
        a = Client(A, wireA);
        b = Client(B, wireB);
        table = new PeerTable<Entry, Wire>(p => true, _ => true, p => p.Number, p => p.Wire, Register);
        Listen(server, "server");
        Listen(a, "A");
        Listen(b, "B");
    }

    private PeerProtocol Client(long number, Wire wire)
    {
        var client = new PeerProtocol(new Transport(() => now, (peer, frame) =>
        {
            log.Add($"{number}>{peer} {Kinds[frame[0]]}");
            pending.Enqueue(() => wire.Handler?.Invoke(wire, frame));
            return true;
        }), new CallbackGuard(_ => { })) { Local = number, Server = Host };
        wire.Client = client;
        return client;
    }

    private bool ServerSends(long peer, byte[] frame)
    {
        log.Add($"{Host}>{peer} {Kinds[frame[0]]}{(frame.Length == 17 ? " " + BitConverter.ToInt64(frame, 1) : "")}");
        if (!table.TryGet(peer, out var wire)) return false;
        pending.Enqueue(() =>
        {
            if (wire.Client.Admit(Host, frame.Length)) wire.Client.Receive(Host, frame);
        });
        return true;
    }

    private void Register(long number, Wire wire)
    {
        log.Add($"register {number} on {(wire == wireA ? "wire A" : "wire B")}");
        wire.Handler = (actual, frame) =>
        {
            if (!table.TryGet(number, out var live) || !ReferenceEquals(live, actual) || !server.Admit(number, frame.Length)) return;
            accepted++;
            server.Receive(number, frame);
        };
    }

    private void Listen(PeerProtocol protocol, string name)
    {
        protocol.Listen(true, c => log.Add($"{name} joined {c.Peer}"), true);
        protocol.Listen(false, c => log.Add($"{name} left {c.Peer}"), true);
    }

    private void Step(double seconds = 0)
    {
        now += seconds;
        table.Reconcile(peers, true, server);
        server.Update();
        for (int i = pending.Count; i > 0; i--) pending.Dequeue()();
        a.Update();
        b.Update();
    }

    [Fact]
    public void TheSameConnectionWithANewNumberLeavesAndJoinsAgain()
    {
        table.Reconcile(peers, true, server);
        a.Connect(Host);
        b.Connect(Host);
        for (int i = 0; i < 6; i++) Step();
        Assert.Equal(new[] { A, B }, server.Ready);
        Assert.True(b.TryConnection(A, out _));
        var messages = new List<ChannelMessage>();
        using var channel = server.Open(Probe, 64, messages.Add, new ChannelOptions
        {
            KeepSeconds = 5,
            OnDropped = d => log.Add($"server dropped kept to {d.Connection.Peer}: {d.Reason}"),
        });
        using var fromA = a.Open(Probe, 64, _ => { });
        wireA.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(A, new byte[] { 7 }));
        Step();
        log.Clear();

        peers[0].Number = A2;
        Step();
        Assert.Equal(new[] { "1>3 Left 2", "server left 2", "server dropped kept to 2: Disconnected", "B left 2" }, log);
        log.Clear();
        for (int i = 0; i < 3; i++) Step(.25);
        Assert.Empty(log);
        Assert.False(server.HasLink(A2));
        Assert.False(table.TryGet(A2, out _));
        Step(.25);
        Assert.Equal(new[] { "register 4 on wire A", "1>4 Hello", "2>1 Ack" }, log);
        log.Clear();
        Step();
        Assert.Equal(new[] { "1>3 Joined 4", "1>4 Joined 3" }, log);
        log.Clear();
        Step();
        Assert.Equal(new[] { "server joined 4", "B joined 4" }, log);
        log.Clear();
        Step();
        Assert.Empty(log);

        Assert.True(table.TryGet(A2, out var wire));
        Assert.Same(wireA, wire);
        Assert.False(table.TryGet(A, out _));
        Assert.False(server.HasLink(A));
        Assert.Equal(new[] { B, A2 }, server.Ready);
        Assert.True(b.TryConnection(A2, out _));
        Assert.False(b.TryConnection(A, out _));
        Assert.Equal(SendResult.NotConnected, channel.ToPeer(A, new byte[] { 1 }));

        Assert.Equal(SendResult.Sent, fromA.ToServer(new byte[] { 9 }));
        Step();
        Step();
        Assert.Equal(A2, Assert.Single(messages).Sender);
    }

    private int Accepted(int frames, int size)
    {
        table.Reconcile(peers, true, server);
        int before = accepted;
        for (int i = 0; i < frames; i++) wireA.Handler(wireA, new byte[size]);
        return accepted - before;
    }

    [Theory]
    [InlineData(new[] { A2 }, 32, 200)]
    [InlineData(new[] { A2, A3 }, 32, 200)]
    [InlineData(new[] { A2, A }, 32, 200)]
    [InlineData(new[] { A2 }, 8192, 8)]
    public void AConnectionKeepsItsLimitAcrossANewNumber(long[] numbers, int size, int limit)
    {
        Step();
        now = 5;
        Assert.Equal(limit, Accepted(limit, size));
        for (int i = 0; i < numbers.Length; i++)
        {
            peers[0].Number = numbers[i];
            Assert.Equal(0, Accepted(limit, size));
            now += .25;
        }
        now = 5.875;
        Assert.Equal(0, Accepted(limit, size));
        now = 6;
        Assert.Equal(limit, Accepted(limit + 1, size));
        Assert.True(server.HasLink(numbers[^1]));
    }

    [Fact]
    public void AWaitingConnectionAnswersNotConnectedAndNeverNoPeerSupport()
    {
        table.Reconcile(peers, true, server);
        a.Connect(Host);
        b.Connect(Host);
        for (int i = 0; i < 6; i++) Step();
        using var channel = server.Open(Probe, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });

        peers[0].Number = A2;
        for (int i = 0; i < 4; i++)
        {
            Step(i == 0 ? 0 : .3);
            Assert.Equal(new[] { B }, server.Ready);
            Assert.False(server.TryConnection(A2, out _));
            Assert.Equal(SendResult.NotConnected, channel.ToPeer(A2, new byte[] { 1 }));
            Assert.Equal(SendResult.Sent, channel.ToAll(new byte[] { 1 }, out var results));
            Assert.Equal(new[] { B }, results.Keys);
        }

        Step(.1);
        for (int i = 0; i < 4; i++) Step(.02);
        Assert.Equal(new[] { B, A2 }, server.Ready);
        Assert.Equal(SendResult.Sent, channel.ToPeer(A2, new byte[] { 1 }));
    }

    [Fact]
    public void AHelloLostDuringTheWaitStillEndsInAHandshake()
    {
        table.Reconcile(peers, true, server);
        a.Connect(Host);
        b.Connect(Host);
        for (int i = 0; i < 6; i++) Step();

        peers[0].Number = A2;
        a.Reset();
        a.Local = A2;
        a.Server = Host;
        a.Connect(Host);
        for (int i = 0; i < 4; i++) Step(.1);
        Assert.Empty(a.Ready);
        Assert.Equal(new[] { B }, server.Ready);

        Step(.7);
        for (int i = 0; i < 4; i++) Step(.02);
        Assert.Equal(new[] { Host }, a.Ready);
        Assert.Equal(new[] { B, A2 }, server.Ready);
        Assert.True(a.TryConnection(B, out _));
        Assert.True(b.TryConnection(A2, out _));
        Assert.Single(log, "server joined 4");
    }
}

using Volund.Control;
using Volund.Net;

namespace Volund.Tests;

public class PeerTableTests
{
    private sealed class Transport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available => true;
        public List<long> Sent { get; } = new();
        public List<string> Warnings { get; } = new();
        public bool Transmit(long peer, byte[] frame) { Sent.Add(peer); return true; }
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => 0;
        public void Warn(string error) => Warnings.Add(error);
    }

    private sealed class Peer
    {
        internal long Number;
        internal object Connection = new();
        internal bool Ready = true;
    }

    private readonly Transport transport = new();
    private readonly List<(long Number, object Connection)> registered = new();
    private readonly HashSet<object> closed = new();
    private readonly PeerTable<Peer, object> table;

    public PeerTableTests() =>
        table = new PeerTable<Peer, object>(p => p.Ready, c => !closed.Contains(c), p => p.Number, p => p.Connection,
            (n, c) => registered.Add((n, c)));

    private PeerProtocol Protocol(long local, long server) =>
        new(transport, new CallbackGuard(_ => { })) { Local = local, Server = server };

    [Fact]
    public void ANewReadyPeerIsAddedRegisteredAndConnected()
    {
        var protocol = Protocol(1, 1);
        var peer = new Peer { Number = 5 };

        table.Reconcile(new List<Peer> { peer }, true, protocol);

        Assert.True(table.TryGet(5, out var connection));
        Assert.Same(peer.Connection, connection);
        Assert.Equal(new[] { (5L, peer.Connection) }, registered);
        Assert.True(protocol.HasLink(5));
        Assert.Equal(new[] { 5L }, transport.Sent);

        table.Reconcile(new List<Peer> { peer }, true, protocol);
        Assert.Single(registered);
        Assert.Single(transport.Sent);
    }

    [Fact]
    public void APeerNotReadyIsLeftOut()
    {
        var protocol = Protocol(1, 1);

        table.Reconcile(new List<Peer> { new() { Number = 5, Ready = false } }, true, protocol);

        Assert.False(table.TryGet(5, out _));
        Assert.Empty(registered);
        Assert.False(protocol.HasLink(5));
        Assert.Empty(transport.Sent);
    }

    [Fact]
    public void ADepartedPeerIsRemovedAndDisconnected()
    {
        var protocol = Protocol(1, 1);
        var stays = new Peer { Number = 5 };
        var goes = new Peer { Number = 6 };
        table.Reconcile(new List<Peer> { stays, goes }, true, protocol);

        table.Reconcile(new List<Peer> { stays }, true, protocol);

        Assert.True(table.TryGet(5, out _));
        Assert.False(table.TryGet(6, out _));
        Assert.True(protocol.HasLink(5));
        Assert.False(protocol.HasLink(6));
    }

    [Fact]
    public void ANumberOnANewConnectionDepartsAndReturnsOnIt()
    {
        var protocol = Protocol(1, 1);
        var peer = new Peer { Number = 5 };
        table.Reconcile(new List<Peer> { peer }, true, protocol);
        var first = peer.Connection;
        peer.Connection = new object();

        table.Reconcile(new List<Peer> { peer }, true, protocol);

        Assert.True(table.TryGet(5, out var connection));
        Assert.Same(peer.Connection, connection);
        Assert.Equal(new[] { (5L, first), (5L, peer.Connection) }, registered);
        Assert.True(protocol.HasLink(5));
    }

    [Fact]
    public void AClientLinksOnlyItsServer()
    {
        var protocol = Protocol(2, 1);
        var server = new Peer { Number = 1 };

        table.Reconcile(new List<Peer> { new() { Number = 7 }, server }, false, protocol);

        Assert.False(table.TryGet(7, out _));
        Assert.True(table.TryGet(1, out _));
        Assert.Equal(new[] { (1L, server.Connection) }, registered);
        Assert.Equal(new[] { 1L }, transport.Sent);
    }

    [Fact]
    public void TheLocalNumberIsRefused()
    {
        var protocol = Protocol(3, 3);

        table.Reconcile(new List<Peer> { new() { Number = 3 } }, true, protocol);

        Assert.False(table.TryGet(3, out _));
        Assert.Empty(registered);
        Assert.False(protocol.HasLink(3));
        Assert.Empty(transport.Sent);
        Assert.Contains("this machine's own number 3", Assert.Single(transport.Warnings));
    }

    [Fact]
    public void ClearEmptiesTheTable()
    {
        var protocol = Protocol(1, 1);
        table.Reconcile(new List<Peer> { new() { Number = 5 } }, true, protocol);

        table.Clear();

        Assert.False(table.TryGet(5, out _));
    }

    [Fact]
    public void AnOpenConnectionIsFoundByItsNumber()
    {
        var protocol = Protocol(1, 1);
        var peer = new Peer { Number = 5 };
        table.Reconcile(new List<Peer> { peer }, true, protocol);

        Assert.True(table.TryGetOpen(5, out var connection));
        Assert.Same(peer.Connection, connection);
        Assert.True(table.IsReadyAndOpen(peer));
    }

    [Fact]
    public void AClosedConnectionStaysLinkedUntilItLeavesTheList()
    {
        var protocol = Protocol(1, 1);
        var peer = new Peer { Number = 5 };
        var list = new List<Peer> { peer };
        table.Reconcile(list, true, protocol);
        closed.Add(peer.Connection);

        table.Reconcile(list, true, protocol);

        Assert.False(table.TryGetOpen(5, out var connection));
        Assert.Null(connection);
        Assert.False(table.IsReadyAndOpen(peer));
        Assert.True(table.TryGet(5, out _));
        Assert.True(protocol.HasLink(5));
        Assert.Single(registered);

        list.Clear();
        table.Reconcile(list, true, protocol);
        Assert.False(table.TryGet(5, out _));
        Assert.False(protocol.HasLink(5));
    }

    [Fact]
    public void AnUnknownNumberHasNoOpenConnection()
    {
        var protocol = Protocol(1, 1);
        table.Reconcile(new List<Peer> { new() { Number = 5 } }, true, protocol);

        Assert.False(table.TryGetOpen(6, out var connection));
        Assert.Null(connection);
    }

    [Fact]
    public void AnOpenPeerThatIsNotReadyIsNeitherFoundNorReady()
    {
        var protocol = Protocol(1, 1);
        var peer = new Peer { Number = 5, Ready = false };
        table.Reconcile(new List<Peer> { peer }, true, protocol);

        Assert.False(table.IsReadyAndOpen(peer));
        Assert.False(table.TryGetOpen(5, out _));
    }

    [Fact]
    public void ANewNumberOnTheSameConnectionLinksASecondAfterTheOldLinkEnded()
    {
        var protocol = Protocol(1, 1);
        var peer = new Peer { Number = 5 };
        var list = new List<Peer> { peer };
        table.Reconcile(list, true, protocol);

        peer.Number = 6;
        transport.Now = 10;
        table.Reconcile(list, true, protocol);
        Assert.False(protocol.HasLink(5));
        Assert.False(protocol.HasLink(6));

        peer.Number = 7;
        transport.Now = 10.75;
        table.Reconcile(list, true, protocol);
        Assert.False(protocol.HasLink(7));

        transport.Now = 11;
        table.Reconcile(list, true, protocol);
        Assert.True(protocol.HasLink(7));
        Assert.Equal(new[] { (5L, peer.Connection), (7L, peer.Connection) }, registered);

        peer.Number = 5;
        transport.Now = 11.5;
        table.Reconcile(list, true, protocol);
        transport.Now = 12.25;
        table.Reconcile(list, true, protocol);
        Assert.False(protocol.HasLink(5));
        transport.Now = 12.5;
        table.Reconcile(list, true, protocol);
        Assert.True(protocol.HasLink(5));
    }

    [Fact]
    public void AnotherConnectionTakesAFreedNumberAtOnce()
    {
        var protocol = Protocol(1, 1);
        var renumbered = new Peer { Number = 5 };
        var list = new List<Peer> { renumbered };
        table.Reconcile(list, true, protocol);

        var next = new Peer { Number = 5 };
        renumbered.Number = 6;
        list.Add(next);
        table.Reconcile(list, true, protocol);

        Assert.True(table.TryGet(5, out var connection));
        Assert.Same(next.Connection, connection);
        Assert.True(protocol.HasLink(5));
        Assert.False(protocol.HasLink(6));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConnectionThatLeftTheListOrAClearedTableWaitsForNothing(bool clear)
    {
        var protocol = Protocol(1, 1);
        var peer = new Peer { Number = 5 };
        var list = new List<Peer> { peer };
        table.Reconcile(list, true, protocol);
        peer.Number = 6;
        table.Reconcile(list, true, protocol);
        Assert.False(protocol.HasLink(6));

        if (clear) table.Clear();
        else table.Reconcile(new List<Peer>(), true, protocol);
        table.Reconcile(list, true, protocol);

        Assert.True(protocol.HasLink(6));
    }
}

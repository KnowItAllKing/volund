using Volund.Control;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Client self TryConnection must agree with the send path across handshake, server version mismatch, transport outage and disconnect.
public class PeerSelfConnectionTests
{
    private static readonly Source Probe = new("example.peers", "self");
    private static readonly byte[] One = { 1 };

    private sealed class FakeTransport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available { get; set; } = true;
        public bool Transmit(long peer, byte[] frame) => true;
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => 0;
        public void Warn(string error) { }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void ClientTryConnectionForSelfIsFalseOnUnsupportedServer(int serverVersion)
    {
        var kit = new NetKit(1, options: new NetKitOptions { ServerVersion = serverVersion }) { DedicatedServer = true };
        var client = kit.Clients[0];
        using var channel = client.Open(Probe, 64, _ => { });
        for (int i = 0; i < 6; i++) kit.Step();

        Assert.Equal(SendResult.NoPeerSupport, channel.ToPeer(client.Peer, One));
        Assert.False(client.Protocol.TryConnection(client.Peer, out var self));
        Assert.Equal(default, self);
        Assert.False(client.Knows(client.Peer));
    }

    [Fact]
    public void ClientTryConnectionForSelfMatchesSendBeforeHandshakeAndAfterServerDisconnect()
    {
        var transport = new FakeTransport();
        var client = new PeerProtocol(transport, new CallbackGuard(_ => { })) { Local = 2, Server = 1 };
        using var channel = client.Open(Probe, 64, _ => { });

        Assert.Equal(SendResult.NotConnected, channel.ToPeer(2, One));
        Assert.False(client.TryConnection(2, out _));

        client.Connect(1);
        Assert.Equal(SendResult.NoPeerSupport, channel.ToPeer(2, One));
        Assert.False(client.TryConnection(2, out _));

        var hello = new byte[9];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
        client.Receive(1, hello);
        Assert.True(client.TryConnection(2, out var self));
        Assert.Equal(2, self.Peer);
        Assert.Equal(SendResult.Sent, channel.ToPeer(self, One));

        transport.Available = false;
        Assert.Equal(SendResult.Unavailable, channel.ToPeer(2, One));
        Assert.False(client.TryConnection(2, out _));
        transport.Available = true;

        client.Disconnect(1);
        Assert.Equal(SendResult.NotConnected, channel.ToPeer(2, One));
        Assert.False(client.TryConnection(2, out _));
    }
}

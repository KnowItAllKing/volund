using Volund.Control;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class PeerSelfConnectionTests
{
    private static readonly Source Probe = new("example.peers", "self");
    private static readonly byte[] One = { 1 };

    private sealed class FakeTransport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available { get; set; } = true;
        public List<(long Peer, byte[] Frame)> Sent { get; } = new();
        public List<string> Warnings { get; } = new();
        public bool Transmit(long peer, byte[] frame) { Sent.Add((peer, frame)); return true; }
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => 0;
        public void Warn(string error) => Warnings.Add(error);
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
    public void ALinkWithTheLocalNumberIsRefusedWithOneWarningPerWorld()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        Assert.Single(kit.Server.Ready);
        var client = kit.Clients[0];
        var protocol = client.Protocol;
        int sends = kit.Trace.Count(t => t.From == client.Peer);
        int warnings = OwnNumberWarnings(kit);

        protocol.Connect(client.Peer);
        Assert.False(protocol.HasLink(client.Peer));
        Assert.Equal(sends, kit.Trace.Count(t => t.From == client.Peer));
        Assert.Equal(warnings + 1, OwnNumberWarnings(kit));

        kit.Step(1.01f);
        protocol.Connect(client.Peer);
        Assert.False(protocol.Admits(client.Peer));
        Assert.False(protocol.HasLink(client.Peer));
        Assert.Equal(warnings + 1, OwnNumberWarnings(kit));
        Assert.Equal(0, protocol.SuppressedWarnings);

        Assert.True(protocol.IsLocalHandle(protocol.Connection(client.Peer)));
        Assert.True(protocol.Admits(kit.Server.Peer));
        Assert.True(protocol.Admits(client.Peer + 100));
        Assert.False(protocol.Admits(0));
        Assert.Equal(new[] { kit.Server.Peer }, client.Ready);
        Assert.Equal(warnings + 1, OwnNumberWarnings(kit));

        protocol.Reset();
        protocol.Local = client.Peer;
        protocol.Server = kit.Server.Peer;
        Assert.False(protocol.Admits(client.Peer));
        Assert.Equal(warnings + 2, OwnNumberWarnings(kit));
    }

    [Fact]
    public void AClientNeverTakesItsOwnNumberAsTheServer()
    {
        var transport = new FakeTransport();
        var client = new PeerProtocol(transport, new CallbackGuard(_ => { })) { Local = 2 };

        client.Server = client.ServerNumber(2, isServer: false);
        Assert.Equal(0, client.Server);
        Assert.False(client.IsServer);
        transport.Now = 2;
        client.Server = client.ServerNumber(2, isServer: false);
        transport.Now = 4;
        client.Connect(2);
        Assert.Equal(0, client.Server);
        Assert.False(client.IsServer);
        Assert.False(client.HasLink(2));
        Assert.Empty(transport.Sent);
        Assert.Contains("this machine's own number 2", Assert.Single(transport.Warnings));
        Assert.Equal(0, client.SuppressedWarnings);

        client.Server = client.ServerNumber(1, isServer: false);
        Assert.Equal(1, client.Server);
        client.Connect(1);
        Assert.True(client.HasLink(1));
        var hello = Assert.Single(transport.Sent);
        Assert.Equal(1, hello.Peer);
        Assert.Equal(0, hello.Frame[0]);
        Assert.Equal(PeerProtocol.Version, System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(hello.Frame.AsSpan(1)));
        Assert.False(client.IsServer);
        Assert.Single(transport.Warnings);
    }

    [Fact]
    public void AHostKeepsItsOwnNumberAsTheServer()
    {
        var transport = new FakeTransport();
        var host = new PeerProtocol(transport, new CallbackGuard(_ => { })) { Local = 1 };

        host.Server = host.ServerNumber(1, isServer: true);
        Assert.Equal(1, host.Server);
        Assert.True(host.IsServer);
        Assert.Empty(transport.Warnings);
    }

    private static int OwnNumberWarnings(NetKit kit) =>
        kit.Trace.Count(t => t.Kind == "warning" && t.Data.Contains("this machine's own number"));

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

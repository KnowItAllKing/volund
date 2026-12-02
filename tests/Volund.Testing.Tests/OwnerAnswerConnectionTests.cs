using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Which connection an owner answer and an owner request carry, on a host and on a dedicated server.
public class OwnerAnswerConnectionTests
{
    private static readonly Source Key = new("fixture", "connection");
    public enum Verdict { Admit, Refuse, Unloaded }

    private static NetKit World(bool dedicated)
    {
        var k = new NetKit(2) { DedicatedServer = dedicated };
        for (int i = 0; i < 5; i++) k.Step();
        return k;
    }

    private static (OwnerAnswer Answer, OwnerRequest Request) Ask(NetKit k, KitMachine owner, KitMachine caller, Verdict verdict)
    {
        var o = k.Spawn("body", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(o));
        Assert.True(k.RunUntil(() => o.OwnerSeenBy(k.Server) == owner.Peer && o.OwnerSeenBy(caller) == owner.Peer, 2));
        if (verdict == Verdict.Unloaded) k.Unload(owner, o);
        OwnerRequest seen = null;
        using var h = owner.Requests.Handle(Key, r =>
        {
            seen = r;
            return verdict == Verdict.Admit ? OwnerVerdict.Admit() : OwnerVerdict.Refuse("no");
        });
        var answers = new List<OwnerAnswer>();
        var t = caller.Requests.Send(Key, o.Key, new byte[] { 1 }, 3, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 4));
        var a = Assert.Single(answers);
        Assert.Equal(verdict switch { Verdict.Admit => OwnerAnswerKind.Admitted, Verdict.Refuse => OwnerAnswerKind.Refused,
            _ => OwnerAnswerKind.OwnerChanged }, a.Kind);
        Assert.Equal(verdict == Verdict.Unloaded, seen == null);
        return (a, seen);
    }

    // The host owns the body; the host itself and a client ask. The answering machine is the host.
    [Theory]
    [InlineData(Verdict.Admit)]
    [InlineData(Verdict.Refuse)]
    [InlineData(Verdict.Unloaded)]
    public void AFinalTheHostAnswersCarriesTheHostsConnection(Verdict verdict)
    {
        var k = World(dedicated: false);
        var host = k.Server; var client = k.Clients[0];
        var local = Ask(k, host, host, verdict);
        Assert.Equal(host.Protocol.Connection(host.Peer), local.Answer.Connection);
        Assert.NotEqual(default, local.Answer.Connection);
        var remote = Ask(k, host, client, verdict);
        Assert.Equal(client.Protocol.Connection(host.Peer), remote.Answer.Connection);
        Assert.NotEqual(default, remote.Answer.Connection);
        if (verdict == Verdict.Unloaded) return;
        // The host owner knows the requester's live connection: its own, or the one the request arrived on.
        Assert.Equal(host.Protocol.Connection(host.Peer), local.Request.Connection);
        Assert.Equal(host.Protocol.Connection(client.Peer), remote.Request.Connection);
        Assert.NotEqual(default, remote.Request.Connection);
        Assert.Equal(client.Peer, remote.Request.From.Peer);
    }

    // A client owns the body; the server (host or dedicated), another client and the owner itself ask.
    [Theory]
    [InlineData(false, Verdict.Admit)]
    [InlineData(false, Verdict.Refuse)]
    [InlineData(false, Verdict.Unloaded)]
    [InlineData(true, Verdict.Admit)]
    [InlineData(true, Verdict.Refuse)]
    [InlineData(true, Verdict.Unloaded)]
    public void AFinalAClientOwnerAnswersCarriesTheOwnersConnection(bool dedicated, Verdict verdict)
    {
        var k = World(dedicated);
        var owner = k.Clients[1];
        foreach (var caller in new[] { k.Server, k.Clients[0], owner })
        {
            var (answer, request) = Ask(k, owner, caller, verdict);
            Assert.Equal(caller.Protocol.Connection(owner.Peer), answer.Connection);
            Assert.NotEqual(default, answer.Connection);
            // A client owner has no connection of its own to the requester.
            if (request != null) Assert.Equal(default, request.Connection);
        }
    }

    // The server routes a request it starts itself to a client owner; a dedicated server's own request.
    [Fact]
    public void AServerOwnedRequestToAClientOwnerSeesNoServerConnectionOnTheOwner()
    {
        var k = World(dedicated: true);
        var owner = k.Clients[0];
        var (answer, request) = Ask(k, owner, k.Server, Verdict.Admit);
        Assert.Equal(k.Server.Protocol.Connection(owner.Peer), answer.Connection);
        Assert.Equal(k.Server.Peer, request.From.Peer);
        Assert.Equal(default, request.Connection);
    }

    private static OwnerWire Final(ObjectKey target) => new()
    { Id = Guid.NewGuid(), Remaining = 2, Target = target, Op = OwnerOp.Final, Key = Key, Kind = OwnerAnswerKind.Refused };

    // Retained frames to one destination go out only as far as the socket room measured for that update allows.
    [Fact]
    public void RetainedFramesFillOnlyTheMeasuredRoom()
    {
        var k = World(dedicated: true);
        var caller = k.Clients[0];
        var body = k.Spawn("body", default, k.Clients[1]);
        Assert.True(k.RunUntilServerHas(body));
        var router = k.Server.Requests.Router;
        var to = k.Server.Protocol.Connection(caller.Peer);
        var socket = k.Link(k.Server, caller);
        socket.QueuedBytes = 10240;
        double until = new KitMachine.OwnerWorld(k.Server).Now + 2;
        for (int i = 0; i < 6; i++) Assert.True(router.Post(to, Final(body.Key), until));
        var sizes = router.Retained(to);
        Assert.Equal(6, sizes.Length);
        // Room for exactly two frames with their socket overhead.
        socket.QueuedBytes = PeerProtocol.QueueLimit - 2 * (sizes[0] + PeerProtocol.SocketOverhead);
        int start = k.Trace.Count;
        router.Update();
        Assert.Equal(2, k.Trace.Skip(start).Count(e => e.Kind == "send" && e.To == caller.Peer));
        Assert.Equal(4, router.Retained(to).Length);
    }

    // A retained frame's size is the whole frame the channel sends: header, channel key and payload.
    [Fact]
    public void ARetainedFramesSizeIsTheWholeFrame()
    {
        var k = World(dedicated: true);
        var caller = k.Clients[0];
        var body = k.Spawn("body", default, k.Clients[1]);
        Assert.True(k.RunUntilServerHas(body));
        var router = k.Server.Requests.Router;
        var to = k.Server.Protocol.Connection(caller.Peer);
        k.Link(k.Server, caller).QueuedBytes = 10240;
        var m = Final(body.Key);
        Assert.True(router.Post(to, m, new KitMachine.OwnerWorld(k.Server).Now + 2));
        Assert.Equal(m.Encode().Length + 11 + System.Text.Encoding.UTF8.GetByteCount("6/volundowner-requests.v1"),
            Assert.Single(router.Retained(to)));
    }
}

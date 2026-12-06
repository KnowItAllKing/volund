using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class OwnerRequestRestartEdgeTests
{
    private static readonly Source Key = new("fixture", "edge");
    private static readonly byte[] Bytes = { 7 };

    private static NetKit World(int clients = 2)
    {
        var k = new NetKit(clients);
        for (int i = 0; i < 5; i++) k.Step();
        return k;
    }

    private static IEnumerable<(KitTrace Trace, OwnerWire Wire)> Wires(NetKit k, int from = 0)
    {
        foreach (var e in k.Trace.Skip(from))
        {
            if (e.Kind != "send") continue;
            var bytes = Convert.FromBase64String(e.Data);
            if (bytes.Length < 11 || bytes[0] != 2) continue;
            int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(9));
            if (!System.Text.Encoding.UTF8.GetString(bytes, 11, length).EndsWith("owner-requests.v1", StringComparison.Ordinal)) continue;
            var wire = OwnerWire.Decode(bytes[(11 + length)..]);
            if (wire != null) yield return (e, wire);
        }
    }

    [Fact]
    public void RestartingOwnerRouterWithoutClosingPreviousThrows()
    {
        var k = World(1);
        Assert.Throws<InvalidOperationException>(() => k.Server.OpenRequests(k.Server.Requests.Router));
    }

    [Fact]
    public void ClientRouterRestartAcrossSessionChangeAcceptsNewServerIdentity()
    {
        var k = World(1);
        var client = k.Clients[0];
        var body = k.Spawn("mine", Vector3.Zero, client);
        Assert.True(k.RunUntilServerHas(body));
        client.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        client.ReportedPlayerId = 5001;
        k.RunUntil(() => false, 1.5f);

        client.StopRequests();
        client.ReportedPlayerId = 5002;
        k.RestartServer();
        Assert.True(k.RunUntil(() => client.Ready.Count > 0, 3));
        client.StartRequests();
        long seen = 0;
        client.Requests.Handle(Key, r => { seen = r.From.ReportedPlayerId; return OwnerVerdict.Admit(); });
        var body2 = k.Spawn("mine2", Vector3.Zero, client);
        Assert.True(k.RunUntilServerHas(body2));
        k.RunUntil(() => false, 1.5f);

        var answers = new List<OwnerAnswer>();
        var ticket = client.Requests.Send(Key, body2.Key, Bytes, 3, answers.Add);
        Assert.True(k.RunUntil(() => !ticket.Pending, 4));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(5002, seen);
    }

    [Fact]
    public void OwnerRestartWithPendingOfferIgnoresReplayedOffer()
    {
        var k = World();
        var owner = k.Clients[0];
        var caller = k.Clients[1];
        var o = k.Spawn("body", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(o));
        owner.Requests.Handle(Key, _ => OwnerVerdict.Admit());

        var fromOwner = k.Link(owner, k.Server);
        fromOwner.Hold();
        caller.Requests.Send(Key, o.Key, Bytes, 5, _ => { });
        Assert.True(k.RunUntil(() => Wires(k).Any(w => w.Wire.Op == OwnerOp.Offer && w.Trace.To == owner.Peer), 3));
        var offer = Wires(k).Last(w => w.Wire.Op == OwnerOp.Offer && w.Trace.To == owner.Peer).Wire;
        k.Step();

        owner.StopRequests();
        k.Step();
        owner.StartRequests();
        fromOwner.Release();
        owner.Requests.Handle(Key, _ => OwnerVerdict.Admit());

        int mark = k.Trace.Count;
        owner.Requests.Router.Receive(offer, owner.Protocol.Connection(owner.Protocol.Server), true);
        k.RunUntil(() => false, .5f);
        Assert.DoesNotContain(Wires(k, mark), w => w.Trace.From == owner.Peer && w.Wire.Op == OwnerOp.Check);
    }

    [Fact]
    public void ServerRestartWithInFlightRouteIgnoresReplayedStart()
    {
        var k = World();
        var owner = k.Clients[0];
        var caller = k.Clients[1];
        var o = k.Spawn("body", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(o));
        int runs = 0;
        owner.Requests.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });

        var toCaller = k.Link(k.Server, caller);
        toCaller.Hold();
        caller.Requests.Send(Key, o.Key, Bytes, 5, _ => { });
        Assert.True(k.RunUntil(() => Wires(k).Any(w => w.Wire.Op == OwnerOp.Start && w.Trace.From == caller.Peer), 3));
        var start = Wires(k).Last(w => w.Wire.Op == OwnerOp.Start && w.Trace.From == caller.Peer).Wire;
        k.RunUntil(() => false, .2f);

        k.Server.StopRequests();
        k.Step();
        k.Server.StartRequests();
        toCaller.Release();

        int mark = k.Trace.Count;
        k.Server.Requests.Router.Receive(start, k.Server.Protocol.Connection(caller.Peer), false);
        k.RunUntil(() => false, .5f);
        Assert.DoesNotContain(Wires(k, mark), w => w.Trace.From == k.Server.Peer && w.Wire.Id == start.Id);
        Assert.Equal(0, runs);
    }

    [Fact]
    public void SecondServerRestartStillIgnoresStartFromBeforeTheFirst()
    {
        var k = World();
        var owner = k.Clients[0];
        var caller = k.Clients[1];
        var o = k.Spawn("body", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(o));
        int runs = 0;
        owner.Requests.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });

        var answers = new List<OwnerAnswer>();
        var t = caller.Requests.Send(Key, o.Key, Bytes, 3, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 5));
        var start = Wires(k).Last(w => w.Wire.Op == OwnerOp.Start && w.Wire.Id == t.Id).Wire;

        k.Server.StopRequests();
        k.Step();
        k.Server.StartRequests();
        k.Server.StopRequests();
        k.Step();
        k.Server.StartRequests();

        int mark = k.Trace.Count;
        k.Server.Requests.Router.Receive(start, k.Server.Protocol.Connection(caller.Peer), false);
        k.RunUntil(() => false, .5f);
        Assert.DoesNotContain(Wires(k, mark), w => w.Trace.From == k.Server.Peer && w.Wire.Id == start.Id);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void ServerRestartPreservesIdentityRevisionForConnectedClients()
    {
        var k = World(1);
        var client = k.Clients[0];
        var first = k.Spawn("c1", Vector3.Zero, client);
        var second = k.Spawn("c2", Vector3.One, client);
        Assert.True(k.RunUntilServerHas(first) && k.RunUntilServerHas(second));
        client.ReportedPlayerId = 6001;
        k.RunUntil(() => false, 1.5f);

        k.Server.StopRequests();
        k.Step();
        k.Server.StartRequests();

        long seen = 0;
        client.Requests.Handle(Key, r => { seen = r.From.ReportedPlayerId; return OwnerVerdict.Admit(); });
        client.ReportedPlayerId = 6002;
        k.RunUntil(() => false, 1.5f);

        var answers = new List<OwnerAnswer>();
        var t = client.Requests.Send(Key, second.Key, Bytes, 3, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 4));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(6002, seen);
    }
    [Fact]
    public void RequestsCachedBeforeAServerRestartSendThroughTheCurrentRouter()
    {
        var k = World(1);
        var client = k.Clients[0];
        var cached = k.Server.Requests;
        k.RestartServer();
        Assert.True(k.RunUntil(() => client.Ready.Count > 0, 3));
        var body = k.Spawn("mine", Vector3.Zero, client);
        Assert.True(k.RunUntilServerHas(body));
        k.RunUntil(() => false, 1.5f);
        int runs = 0;
        client.Requests.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });

        var answers = new List<OwnerAnswer>();
        var t = cached.Send(Key, body.Key, Bytes, 3, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 4), "A ticket sent through Requests cached before the restart stayed pending.");
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void RequestsCachedBeforeAServerRestartHandleOnTheCurrentRouter()
    {
        var k = World(0);
        var cached = k.Server.Requests;
        k.RestartServer();
        k.Step();
        var body = k.Spawn("mine", Vector3.Zero, k.Server);
        k.Step();
        int runs = 0;
        cached.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });

        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, body.Key, Bytes, 3, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 4));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(1, runs);
    }
}

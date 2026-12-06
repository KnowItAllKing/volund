using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class OwnerRequestRestartTests
{
    private static readonly Source Key = new("fixture", "drive");
    private static readonly Source Credit = new("fixture", "credit");
    private static readonly byte[] Bytes = { 42 };

    private static NetKit World(int clients = 2)
    {
        var k = new NetKit(clients);
        for (int i = 0; i < 5; i++) k.Step();
        return k;
    }

    private static OwnerAnswer Send(NetKit k, KitMachine machine, KitObject record, float timeout = 3)
    {
        var answers = new List<OwnerAnswer>();
        var t = machine.Requests.Send(Key, record.Key, Bytes, timeout, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 11));
        return Assert.Single(answers);
    }

    private static void Restart(KitMachine machine, NetKit k)
    {
        machine.StopRequests();
        k.Step();
        machine.StartRequests();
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
    public void AnOwnerRestartNeverRunsARequestItAlreadyTook()
    {
        var k = World();
        var owner = k.Clients[0];
        var caller = k.Clients[1];
        var o = k.Spawn("body", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(o));
        int before = 0;
        owner.Requests.Handle(Key, _ => { before++; return OwnerVerdict.Admit(); });
        int gated = 0;
        owner.Kills.AcceptCredit(Credit, _ => { gated++; return "fixture"; });
        var first = Send(k, caller, o);
        Assert.Equal(OwnerAnswerKind.Admitted, first.Kind);
        var offer = Wires(k).Last(w => w.Wire.Op == OwnerOp.Offer && w.Trace.To == owner.Peer && w.Wire.Id == first.RequestId).Wire;

        Restart(owner, k);
        int after = 0;
        owner.Requests.Handle(Key, _ => { after++; return OwnerVerdict.Admit(); });
        int mark = k.Trace.Count;
        owner.Requests.Router.Receive(offer, owner.Protocol.Connection(owner.Protocol.Server), true);
        k.RunUntil(() => false, .5f);
        Assert.DoesNotContain(Wires(k, mark), w => w.Trace.From == owner.Peer && w.Wire.Op == OwnerOp.Check);

        var answers = new List<OwnerAnswer>();
        var repeat = new OwnerWire { Op = OwnerOp.Execute, Id = first.RequestId, Token = Guid.NewGuid(), Key = Key, Target = o.Key, Payload = Bytes };
        owner.Requests.Router.InvokeWhenReady(repeat, double.PositiveInfinity, () => true, a => answers.Add(a));
        Assert.Equal("Duplicate or full request window", Assert.Single(answers).Reason);
        Assert.Equal((1, 0), (before, after));

        Assert.Equal(OwnerAnswerKind.Admitted, Send(k, caller, o).Kind);
        Assert.Equal((1, 1), (before, after));

        var hits = new List<OwnerAnswer>();
        caller.Kills.RequestHit(o.Key, 1, new CreditTag(caller.ReportedPlayerId, Credit), hits.Add);
        Assert.True(k.RunUntil(() => hits.Count == 1, 6));
        Assert.Equal((OwnerAnswerKind.Refused, "fixture"), (hits[0].Kind, hits[0].Reason));
        Assert.Equal(1, gated);
    }

    [Fact]
    public void ACallerRestartAnswersItsTicketsOnceAndKeepsItsStampedIdentity()
    {
        var k = World();
        var client = k.Clients[0];
        var owner = k.Clients[1];
        var own = k.Spawn("mine", Vector3.Zero, client);
        var remote = k.Spawn("theirs", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(own) && k.RunUntilServerHas(remote));
        owner.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        client.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        Assert.Equal(OwnerAnswerKind.Admitted, Send(k, client, own).Kind);

        var toClient = k.Link(k.Server, client);
        toClient.Hold();
        var answers = new List<OwnerAnswer>();
        var ticket = client.Requests.Send(Key, remote.Key, Bytes, 5, answers.Add);
        k.RunUntil(() => false, .5f);
        Assert.True(ticket.Pending);
        client.StopRequests();
        k.Step();
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
        client.StartRequests();
        toClient.Release();
        k.RunUntil(() => false, 2);
        Assert.Single(answers);

        client.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        Assert.Equal(OwnerAnswerKind.Admitted, Send(k, client, own).Kind);
        Assert.Equal(OwnerAnswerKind.Admitted, Send(k, client, remote).Kind);
    }

    [Fact]
    public void AServerRestartNeverRoutesAStartItAlreadyTook()
    {
        var k = World();
        var owner = k.Clients[0];
        var caller = k.Clients[1];
        var o = k.Spawn("body", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(o));
        int runs = 0;
        owner.Requests.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });
        var first = Send(k, caller, o);
        Assert.Equal(OwnerAnswerKind.Admitted, first.Kind);
        var start = Wires(k).Last(w => w.Wire.Op == OwnerOp.Start && w.Wire.Id == first.RequestId).Wire;

        Restart(k.Server, k);
        int mark = k.Trace.Count;
        k.Server.Requests.Router.Receive(start, k.Server.Protocol.Connection(caller.Peer), false);
        k.RunUntil(() => false, 1);
        Assert.DoesNotContain(Wires(k, mark), w => w.Trace.From == k.Server.Peer && w.Wire.Id == first.RequestId);
        Assert.Equal(1, runs);

        Assert.Equal(OwnerAnswerKind.Admitted, Send(k, caller, o).Kind);
        Assert.Equal(2, runs);
    }
}

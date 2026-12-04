using System.Numerics;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class OwnerLifecycleTests
{
    private static readonly Source Key = new("fixture", "lifecycle");
    private static readonly byte[] Payload = Array.Empty<byte>();
    private static NetKit World(int clients = 2)
    {
        var k = new NetKit(clients);
        for (int i = 0; i < 8; i++) k.Step();
        return k;
    }

    [Fact]
    public void SendNeverDeliversAnotherDeadlineOrItsOwnLocalCallback()
    {
        var k = World(); var caller = k.Clients[0];
        var mine = k.Spawn("mine", default, caller);
        Assert.True(k.RunUntilServerHas(mine));
        var remote = k.Spawn("other", default, k.Clients[1]);
        Assert.True(k.RunUntilServerHas(remote));
        var events = new List<string>();
        caller.Requests.Handle(Key, _ => { events.Add("handler"); return OwnerVerdict.Admit(); });
        caller.Requests.Send(Key, remote.Key, Payload, .1f, a => events.Add(a.Kind.ToString()));
        k.Elapsed += .2;
        caller.Requests.Send(Key, mine.Key, Payload, 1, a => events.Add(a.Kind.ToString()));
        Assert.Empty(events);
        k.Step();
        Assert.Equal(new[] { "NoAnswer", "handler", "Admitted" }, events);
    }

    [Fact]
    public void CanceledLocalSubmissionNeverEntersHandler()
    {
        var k = World(0); var o = k.Spawn("mine", default, k.Server);
        int runs = 0;
        k.Server.Requests.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, o.Key, Payload, 1, answers.Add);
        t.Cancel(); k.Step();
        Assert.Equal(0, runs);
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BusyServerSocketRecoversBeforeDeadline(bool toCaller)
    {
        var k = World(); var c = k.Clients[0]; var owner = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        int runs = 0;
        owner.Requests.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });
        var busy = k.Link(k.Server, toCaller ? c : owner);
        busy.QueuedBytes = 9000;
        var answers = new List<OwnerAnswer>();
        var t = c.Requests.Send(Key, o.Key, Payload, 4, answers.Add);
        for (int i = 0; i < 20; i++) k.Step();
        Assert.True(t.Pending); Assert.Equal(0, runs);
        busy.QueuedBytes = 0;
        Assert.True(k.RunUntil(() => !t.Pending, 2));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(1, runs);
    }

    [Theory]
    [InlineData("OwnerLeft")]
    [InlineData("Disconnected")]
    [InlineData("ListenerExpired")]
    [InlineData("Canceled")]
    public void LocalKnowledgeTerminatesAListenerExactlyOnce(string cause)
    {
        var k = World(); var c = k.Clients[0]; var owner = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        OwnerRequest got = null;
        owner.Requests.Handle(Key, r => { got = r; return OwnerVerdict.Admit(); });
        var ends = new List<OwnerAnswer>(); var answers = new List<OwnerAnswer>();
        var t = c.Requests.Send(Key, o.Key, Payload, 2, answers.Add, ends.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        if (cause == "OwnerLeft") k.Disconnect(owner);
        else if (cause == "Disconnected") k.Disconnect(c);
        else if (cause == "ListenerExpired") { k.Step(59); Assert.Empty(ends); k.Step(1); }
        else { t.Cancel(); owner.Requests.NotifyEnded(got, "released"); }
        k.Step(); k.Step(); k.Step();
        if (cause == "Canceled") Assert.Empty(ends);
        else
        {
            Assert.Equal(cause, Assert.Single(ends).Reason);
            Assert.Equal(OwnerAnswerKind.ListenerEnded, ends[0].Kind);
            Assert.Equal(default, ends[0].Connection);
        }
    }

    [Fact]
    public void LocalAndRoutedIdentityComeFromSameConnectionSnapshot()
    {
        var k = World(); var c = k.Clients[0]; var o = k.Spawn("body", default, c);
        Assert.True(k.RunUntilServerHas(o));
        // The server republishes a changed identity to its client at most once a second.
        Assert.True(k.RunUntilServerHasCharacter(c));
        k.RunUntil(() => false, 1.1f);
        k.Server.TryIdentify(c.Peer, out var who);
        PeerIdentity received = default;
        c.Requests.Handle(Key, r => { received = r.From; return OwnerVerdict.Admit(); });
        var t = c.Requests.Send(Key, o.Key, Payload, 1, _ => { });
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        Assert.Equal(who, received);
    }

    [Fact]
    public void HostHandlesRemoteAdmissionAndReturnsItsEndToken()
    {
        var k = World(1); k.DedicatedServer = false; var c = k.Clients[0];
        var o = k.Spawn("body", default, k.Server);
        OwnerRequest got = null;
        k.Server.Requests.Handle(Key, r => { got = r; return OwnerVerdict.Admit(); });
        var ends = new List<OwnerAnswer>();
        var t = c.Requests.Send(Key, o.Key, Payload, 2, _ => { }, ends.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        k.Server.Requests.NotifyEnded(got, "released");
        Assert.True(k.RunUntil(() => ends.Count > 0, 1));
        Assert.Equal("released", Assert.Single(ends).Reason);
    }

    [Fact]
    public void FinalArrivingAfterDeadlineBecomesNoAnswerOnRequester()
    {
        var k = World(); var c = k.Clients[0]; var owner = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        bool ran = false;
        owner.Requests.Handle(Key, _ => { ran = true; return OwnerVerdict.Admit(); });
        var answers = new List<OwnerAnswer>();
        var t = c.Requests.Send(Key, o.Key, Payload, 2, answers.Add);
        Assert.True(k.RunUntil(() => ran, 1));
        k.Step();
        k.Step(2); // Deliver the pending final before the requester's timeout sweep.
        Assert.False(t.Pending);
        Assert.Equal(OwnerAnswerKind.NoAnswer, Assert.Single(answers).Kind);
    }

    [Fact]
    public void RefusalsDistinguishHandlerErrorOverlongReasonMissingBodyAndMissingIdentity()
    {
        var k = World(); var c = k.Clients[0]; var owner = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        OwnerAnswer Send()
        {
            var a = new List<OwnerAnswer>();
            var t = c.Requests.Send(Key, o.Key, Payload, 3, a.Add);
            Assert.True(k.RunUntil(() => !t.Pending, 3)); return Assert.Single(a);
        }
        using (owner.Requests.Handle(Key, _ => throw new Exception("test"))) Assert.Equal("Handler failed", Send().Reason);
        using (owner.Requests.Handle(Key, _ => OwnerVerdict.Refuse(new string('é', 257)))) Assert.Equal("Handler failed", Send().Reason);
        k.Unload(owner, o);
        Assert.Equal(OwnerAnswerKind.OwnerChanged, Send().Kind);
        c.PlatformUser = new string('x', 2049);
        Assert.Equal(OwnerAnswerKind.Unavailable, Send().Kind);
    }

    [Fact]
    public void LoadedReplicaCannotDriveAndDisconnectRetiresIncarnation()
    {
        var k = World(); var a = k.Clients[0]; var b = k.Clients[1]; var o = k.Spawn("body", default, a);
        Assert.True(k.RunUntilServerHas(o));
        k.Load(b, o);
        Assert.Throws<InvalidOperationException>(() => b.Drive(o.Loaded(b)));
        k.Disconnect(a); Assert.Null(o.Loaded(a));
    }

    [Theory]
    [InlineData(110f, 0f)]
    [InlineData(20000f, 40000f)]
    public void SweepReleasesOutsideAreaInsideSearchedBucket(float pos, float reference)
    {
        var k = World(0); k.SweepOwnership = true;
        k.Server.ReferencePosition = new Vector3(reference, 0, 0);
        var o = k.Spawn("body", new Vector3(pos, 0, 0), k.Server);
        k.Step(2.01f); Assert.Equal(0, o.OwnerSeenBy(k.Server));
    }

    [Fact]
    public void WireRejectsAnEmptyId()
    {
        Assert.Null(OwnerWire.Decode(new OwnerWire { Id = Guid.Empty }.Encode()));
    }
    [Fact]
    public void SocketStillFullAtDeadlineProducesOneTimeout()
    {
        var k = World(); var owner = k.Clients[0];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        int calls = 0; owner.Requests.Handle(Key, _ => { calls++; return OwnerVerdict.Admit(); });
        k.Link(k.Server, owner).QueuedBytes = 9000;
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, o.Key, Payload, 1, answers.Add);
        k.Step(.5f); Assert.True(t.Pending); k.Step(.5f);
        Assert.Equal(OwnerAnswerKind.NoAnswer, Assert.Single(answers).Kind);
        k.Link(k.Server, owner).QueuedBytes = 0; k.Step(); k.Step();
        Assert.Equal(0, calls); Assert.Single(answers);
    }
}

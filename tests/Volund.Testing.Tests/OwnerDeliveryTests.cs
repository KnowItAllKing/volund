using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class OwnerDeliveryTests
{
    private static readonly Source Key = new("fixture", "motion");
    private static NetKit World()
    {
        var k = new NetKit(2);
        for (int i = 0; i < 6; i++) k.Step();
        return k;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LostRequestOrReplyHasOneTimeout(bool loseReply)
    {
        var k = World(); var c = k.Clients[0]; var owner = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        int calls = 0;
        owner.Requests.Handle(Key, _ =>
        {
            calls++;
            k.Link(owner, k.Server).Loss = 1;
            return OwnerVerdict.Admit();
        });
        if (!loseReply) k.Link(c, k.Server).Loss = 1;
        var answers = new List<OwnerAnswer>();
        var t = c.Requests.Send(Key, o.Key, Array.Empty<byte>(), .5f, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        k.Step(2);
        Assert.Equal(OwnerAnswerKind.NoAnswer, Assert.Single(answers).Kind);
        Assert.Equal(loseReply ? 1 : 0, calls);
    }

    [Fact]
    public void RelayedLoopbackHandlesTheNewLocalOwnerAndReportsItsEnd()
    {
        var k = World(); var caller = k.Clients[0]; var old = k.Clients[1];
        var o = k.Spawn("body", default, old);
        Assert.True(k.RunUntilServerHas(o));
        k.Step(.11f);
        OwnerRequest request = null;
        caller.Requests.Handle(Key, r => { request = r; return OwnerVerdict.Admit(); });
        var answers = new List<OwnerAnswer>(); var ends = new List<OwnerAnswer>();
        var t = caller.Requests.Send(Key, o.Key, Array.Empty<byte>(), 3, answers.Add, ends.Add);
        k.Step();
        k.OwnerSyncDelay = 0; k.Handoff(o, caller); k.Load(caller, o);
        Assert.True(k.RunUntil(() => !t.Pending, 2));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(caller.PlatformUser, request.From.PlatformUser);
        caller.Requests.NotifyEnded(request, "released");
        Assert.Equal("released", Assert.Single(ends).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalAndEndAreSeparateEvenWhenEndArrivesFirstOrIsLost(bool loseEnd)
    {
        var k = World(); var c = k.Clients[0]; var owner = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        OwnerRequest request = null;
        owner.Requests.Handle(Key, r => { request = r; return OwnerVerdict.Admit(); });
        var events = new List<OwnerAnswerKind>();
        var t = c.Requests.Send(Key, o.Key, Array.Empty<byte>(), 3, a => events.Add(a.Kind), a => events.Add(a.Kind));
        Assert.True(k.RunUntil(() => request != null, 1));
        k.Link(k.Server, c).Reorder = .8;
        k.Step();
        k.Link(k.Server, c).Reorder = 0;
        k.Link(owner, k.Server).Loss = loseEnd ? 1 : 0;
        owner.Requests.NotifyEnded(request, "finished");
        k.Step(); k.Step();
        Assert.Empty(events);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        Assert.Equal(loseEnd ? new[] { OwnerAnswerKind.Admitted } : new[] { OwnerAnswerKind.Admitted, OwnerAnswerKind.Ended }, events);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MissingKeyOrInvalidSourceReturnsUnavailable(int invalid)
    {
        var k = World(); var c = k.Clients[0]; var o = k.Spawn("body", default, c);
        Assert.True(k.RunUntilServerHas(o));
        var key = invalid == 1 ? default : invalid == 2 ? new Source("x", new string('é', 257)) : Key;
        var answers = new List<OwnerAnswer>();
        c.Requests.Send(key, invalid == 0 ? default : o.Key, Array.Empty<byte>(), 3, answers.Add);
        k.Step();
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
    }

    [Fact]
    public void DedicatedRecordWithAnInstanceStillCannotHandleWork()
    {
        var k = World(); var o = k.Spawn("body", default, k.Server);
        Assert.Null(o.Loaded(k.Server));
        k.Load(k.Server, o);
        int calls = 0;
        k.Server.Requests.Handle(Key, _ => { calls++; return OwnerVerdict.Admit(); });
        var answers = new List<OwnerAnswer>();
        var t = k.Clients[0].Requests.Send(Key, o.Key, Array.Empty<byte>(), 3, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        Assert.Equal(k.Server.Peer, Assert.Single(answers).OwnerSeen);
        Assert.Equal(OwnerAnswerKind.OwnerChanged, answers[0].Kind);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void EveryTruncatedEnvelopeIsDroppedWithoutThrowing()
    {
        var m = new OwnerWire { Op = OwnerOp.Start, Id = Guid.NewGuid(), Key = Key, Target = new ObjectKey(5, 3),
            Remaining = 3, Payload = new byte[512] };
        var bytes = m.Encode();
        Assert.NotNull(OwnerWire.Decode(bytes));
        for (int i = 0; i < bytes.Length; i++) Assert.Null(OwnerWire.Decode(bytes.Take(i).ToArray()));
        Assert.Null(OwnerWire.Decode(bytes.Append((byte)9).ToArray()));
        foreach (double n in new[] { double.PositiveInfinity, double.NaN, -.0001, 10.0001 })
        { m.Remaining = n; Assert.Null(OwnerWire.Decode(m.Encode())); }
        m.Remaining = 2; m.Payload = new byte[513];
        Assert.Null(OwnerWire.Decode(m.Encode()));
    }

    [Theory]
    [InlineData(512, true)]
    [InlineData(513, false)]
    public void RemoteReplyHasItsOwnSizeBound(int length, bool fits)
    {
        var k = World(); var owner = k.Clients[0];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        var keyWithPriority = new Source(Key.PluginGuid, Key.Name, 12);
        owner.Requests.Handle(keyWithPriority, _ => OwnerVerdict.Admit(new byte[length]));
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, o.Key, Array.Empty<byte>(), 2, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 2));
        var answer = Assert.Single(answers);
        Assert.Equal(fits ? OwnerAnswerKind.Admitted : OwnerAnswerKind.Refused, answer.Kind);
        Assert.Equal(fits ? length : 0, answer.Reply.Length);
    }

    [Fact]
    public void ReplacingOwnerConnectionBeforeExecutionCompletesAsOwnerLeft()
    {
        var k = World(); var owner = k.Clients[0]; var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, o.Key, Array.Empty<byte>(), 2, answers.Add);
        k.Step();
        k.Relog(owner, owner.Peer); k.Load(owner, o);
        int calls = 0;
        owner.Requests.Handle(Key, _ => { calls++; return OwnerVerdict.Admit(); });
        k.Step(); k.Step(); k.Step();
        Assert.False(t.Pending);
        Assert.Equal(OwnerAnswerKind.OwnerLeft, Assert.Single(answers).Kind);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOwnerWhoseSocketIsClosedAnswersOwnerLeftOnce(bool server)
    {
        var k = World(); var owner = k.Clients[0]; var caller = server ? k.Server : k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        int calls = 0;
        owner.Requests.Handle(Key, _ => { calls++; return OwnerVerdict.Admit(); });
        var answers = new List<OwnerAnswer>();
        owner.SocketClosed = true;
        var t = caller.Requests.Send(Key, o.Key, Array.Empty<byte>(), 2, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        Assert.True(k.Server.Protocol.HasLink(owner.Peer));
        k.Disconnect(owner);
        k.RunUntil(() => false, 3);
        var answer = Assert.Single(answers);
        Assert.Equal((OwnerAnswerKind.OwnerLeft, owner.Peer), (answer.Kind, answer.OwnerSeen));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void AnOwnerWhoseConnectionHasNoLinkYetAnswersOwnerLeftAndIsAskedOnceLinked()
    {
        var k = World(); var owner = k.Clients[0];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        owner.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        var answers = new List<OwnerAnswer>();

        k.Server.Protocol.Disconnect(owner.Peer);
        var t = k.Clients[1].Requests.Send(Key, o.Key, Array.Empty<byte>(), 2, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        k.Server.Protocol.Connect(owner.Peer);
        k.RunUntil(() => k.Server.Ready.Contains(owner.Peer), 1);
        t = k.Clients[1].Requests.Send(Key, o.Key, Array.Empty<byte>(), 2, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 2));

        Assert.Equal(new[] { OwnerAnswerKind.OwnerLeft, OwnerAnswerKind.Admitted }, answers.Select(a => a.Kind));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AnOwnerWithoutTheProtocolAnswersUnavailableOnceWhetherOrNotItsSocketIsClosed(int version)
    {
        var k = new NetKit(1, options: new NetKitOptions { ClientVersions = new[] { version } });
        for (int i = 0; i < 8; i++) k.Step();
        var o = k.Spawn("body", default, k.Clients[0]);
        Assert.True(k.RunUntilServerHas(o));
        var answers = new List<OwnerAnswer>();
        foreach (bool closed in new[] { false, true })
        {
            k.Clients[0].SocketClosed = closed;
            var t = k.Server.Requests.Send(Key, o.Key, Array.Empty<byte>(), 5, answers.Add);
            Assert.True(k.RunUntil(() => !t.Pending, 1));
        }
        Assert.Equal(new[] { OwnerAnswerKind.Unavailable, OwnerAnswerKind.Unavailable }, answers.Select(a => a.Kind));
    }
}

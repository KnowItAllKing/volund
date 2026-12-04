using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class OwnerRequestTests
{
    private static readonly Source Key = new("fixture", "drive");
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
        var a = Assert.Single(answers);
        Assert.Equal(t.Id, a.RequestId);
        return a;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoteRequestStampsIdentityAndAdmitsOnceDespiteDuplicatesAndReordering(bool server)
    {
        var k = World();
        var owner = k.Clients[0];
        var caller = server ? k.Server : k.Clients[1];
        var o = k.Spawn("body", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(o));
        foreach (var c in k.Clients)
        foreach (var link in new[] { k.Link(c, k.Server), k.Link(k.Server, c) })
        { link.Duplicate = 1; link.Reorder = .025; link.Delay = .02; }
        var received = new List<OwnerRequest>();
        using var h = owner.Requests.Handle(Key, r =>
        {
            received.Add(r);
            owner.Drive((KitInstance)r.Body);
            return OwnerVerdict.Admit(new byte[] { 3, 5 });
        });
        var a = Send(k, caller, o);
        k.Step(.5f);
        var req = Assert.Single(received);
        Assert.Equal(o.Key, req.Target);
        Assert.Equal(Bytes, req.Payload);
        Assert.Equal(a.RequestId, req.Id);
        Assert.Equal(caller.Peer, req.From.Peer);
        Assert.Equal(server ? "" : caller.PlatformUser, req.From.PlatformUser);
        Assert.Equal(server ? 0 : caller.ReportedPlayerId, req.From.ReportedPlayerId);
        Assert.Equal(owner.Peer, a.OwnerSeen);
        Assert.Equal(owner.Peer, o.Owner);
        Assert.Equal(OwnerAnswerKind.Admitted, a.Kind);
        Assert.Equal(new byte[] { 3, 5 }, a.Reply);
    }

    [Fact]
    public void LocalPathHasNoNetworkAndHandlerFailuresStayLocal()
    {
        var k = World(); var c = k.Clients[0];
        var o = k.Spawn("body", Vector3.Zero, c);
        Assert.True(k.RunUntilServerHas(o));
        int sent = k.Trace.Count;
        Assert.Equal("NoHandler", Send(k, c, o).Reason);
        using (c.Requests.Handle(Key, _ => throw new Exception("fixture")))
            Assert.Equal(OwnerAnswerKind.Refused, Send(k, c, o).Kind);
        using (c.Requests.Handle(Key, _ => OwnerVerdict.Refuse("busy")))
            Assert.Equal("busy", Send(k, c, o).Reason);
        Assert.DoesNotContain(k.Trace.Skip(sent), e => e.Kind == "send");
        Assert.Contains(k.Trace.Skip(sent), e => e.Kind == "warning");
    }

    [Theory]
    [InlineData(-1, 3, false)]
    [InlineData(513, 3, false)]
    [InlineData(512, 10, true)]
    [InlineData(0, 0, false)]
    [InlineData(0, 10.001f, false)]
    [InlineData(0, float.NaN, false)]
    [InlineData(0, float.PositiveInfinity, false)]
    public void ValidatesPayloadAndDeadline(int size, float seconds, bool valid)
    {
        var k = World(0); var o = k.Spawn("body", Vector3.Zero, k.Server);
        using var h = k.Server.Requests.Handle(Key, r => OwnerVerdict.Admit(r.Payload));
        OwnerAnswer answer = default;
        k.Server.Requests.Send(Key, o.Key, size < 0 ? null : new byte[size], seconds, a => answer = a);
        k.Step();
        Assert.Equal(valid ? OwnerAnswerKind.Admitted : OwnerAnswerKind.Unavailable, answer.Kind);
        Assert.Equal(valid ? size : 0, answer.Reply.Length);
    }

    [Fact]
    public void BoundsArePerSenderAndUseATrailingSecond()
    {
        var k = World(); var c = k.Clients[0]; var o = k.Spawn("body", default, k.Clients[1]);
        Assert.True(k.RunUntilServerHas(o));
        var answers = new List<OwnerAnswer>(); var tickets = new List<OwnerRequestTicket>();
        k.Link(c, k.Server).Hold();
        for (int i = 0; i < 8; i++) tickets.Add(c.Requests.Send(Key, o.Key, Bytes, 10, answers.Add));
        c.Requests.Send(Key, o.Key, Bytes, 10, answers.Add);
        k.Step(.001f);
        Assert.Equal(OwnerAnswerKind.RateLimited, Assert.Single(answers).Kind);
        Assert.All(tickets, t => { Assert.True(t.Pending); t.Cancel(); Assert.False(t.Pending); });
        // A body the caller owns takes the local path: the server need not know it.
        o = k.Spawn("body", default, c);
        for (int i = 8; i < 20; i++) Assert.Equal(OwnerAnswerKind.Refused, Send(k, c, o).Kind);
        Assert.Equal(OwnerAnswerKind.RateLimited, Send(k, c, o).Kind);
        k.Step(.65f);
        Assert.Equal(OwnerAnswerKind.RateLimited, Send(k, c, o).Kind);
        k.Step(.2f);
        Assert.Equal(OwnerAnswerKind.Refused, Send(k, c, o).Kind);
        k.DedicatedServer = false;
        Assert.Equal(OwnerAnswerKind.Refused, Send(k, k.Server, k.Spawn("body", default, k.Server)).Kind);
    }

    [Theory]
    [InlineData(.08, true)]
    [InlineData(double.PositiveInfinity, false)]
    public void StaleOwnerCanRecoverOrExhaustExactlyTwoReforwards(double delay, bool recover)
    {
        var k = World(); var old = k.Clients[0]; var next = k.Clients[1];
        var o = k.Spawn("body", default, old);
        Assert.True(k.RunUntilServerHas(o));
        int calls = 0;
        int formerCalls = 0;
        using var one = old.Requests.Handle(Key, _ => { formerCalls++; return OwnerVerdict.Admit(); });
        using var two = next.Requests.Handle(Key, _ => { calls++; return OwnerVerdict.Admit(); });
        k.OwnerSyncDelay = delay;
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, o.Key, Bytes, 2, answers.Add);
        k.Handoff(o, next, old); k.Load(next, o);
        Assert.True(k.RunUntil(() => !t.Pending, 2));
        var a = Assert.Single(answers);
        Assert.Equal(recover ? OwnerAnswerKind.Admitted : OwnerAnswerKind.OwnerChanged, a.Kind);
        Assert.Equal(next.Peer, a.OwnerSeen);
        Assert.Equal(recover ? 1 : 0, calls);
        Assert.Equal(0, formerCalls);
        int attempts = k.Trace.Count(e => e.Kind == "send" && e.From == k.Server.Peer && Op(e) == OwnerOp.Offer);
        Assert.InRange(attempts, 2, 3);
        if (!recover) Assert.Equal(3, attempts);
    }
    private static OwnerOp? Op(KitTrace e)
    {
        byte[] b = Convert.FromBase64String(e.Data);
        if (b.Length < 11) return null;
        int start = 11 + BitConverter.ToUInt16(b, 9);
        return b.Length >= start + 2 ? (OwnerOp)b[start + 1] : null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PersistentUnloadedOrDeletedRecordNeverInvokesHandler(bool persistent)
    {
        var k = World();
        var owner = k.Clients[0];
        var o = k.Spawn("body", default, owner, persistent);
        Assert.True(k.RunUntilServerHas(o));
        k.Unload(owner, o);
        using var h = owner.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        var a = Send(k, k.Clients[1], o);
        Assert.Equal(OwnerAnswerKind.OwnerChanged, a.Kind);
        Assert.Equal(persistent ? owner.Peer : 0, a.OwnerSeen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateExecuteOrLateVerdictCannotReviveExpiredTicket(bool holdVerdict)
    {
        var k = World(1); var owner = k.Clients[0];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        int handled = 0;
        using var h = owner.Requests.Handle(Key, _ => { handled++; return OwnerVerdict.Admit(); });
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, o.Key, Bytes, .5f, answers.Add);
        k.Step(.03125f); k.Step(.03125f); k.Step(.0625f);
        var link = holdVerdict ? k.Link(owner, k.Server) : k.Link(k.Server, owner);
        link.Hold();

        k.Step(.0625f); k.Step(.3125f);
        Assert.False(t.Pending);
        link.Release(); k.Step(); k.Step();
        Assert.Equal(OwnerAnswerKind.NoAnswer, Assert.Single(answers).Kind);
        Assert.Equal(holdVerdict ? 1 : 0, handled);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void MissingOrMismatchedServerAlsoDisablesLocalShortcut(int version)
    {
        var k = new NetKit(1, options: new NetKitOptions { ServerVersion = version });
        k.Step(); k.Step(); k.Step();
        var c = k.Clients[0]; var o = k.Spawn("body", default, c);
        Assert.True(k.RunUntilServerHas(o));
        Assert.Equal(OwnerAnswerKind.Unavailable, Send(k, c, o).Kind);
    }

    [Fact]
    public void DisconnectionAndReplayNeverDeliverToReplacementConnection()
    {
        var k = World(); var c = k.Clients[0]; var owner = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        var answers = new List<OwnerAnswer>();
        var t = c.Requests.Send(Key, o.Key, Bytes, 2, answers.Add);
        k.Step(); k.Relog(c, c.Peer); k.Step();
        Assert.False(t.Pending);
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
    }
}

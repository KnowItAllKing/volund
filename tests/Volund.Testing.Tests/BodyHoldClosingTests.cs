using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    private static void RefusedWhileClosing(KitMachine machine)
    {
        Assert.True(machine.Holds.IsClosing(Source));
        Assert.True(machine.Holds.IsClosing(new Source(Source.PluginGuid, Source.Name, 5)));
        Assert.False(machine.Holds.IsClosing(new Source(Source.PluginGuid, "other")));
        var service = machine.Holds.Service;
        int scopes = service.ScopeCount, channels = machine.Protocol.ChannelCount;
        double longest = service.LongestConfirm;
        var e = Assert.Throws<ArgumentException>(() => machine.Holds.Register(Source, new Rules { ConfirmSeconds = longest + 5 }));
        Assert.Equal($"A body hold scope for {Source.PluginGuid}/{Source.Name} was disposed and is still closing; " +
            "register again once BodyHolds.IsClosing(source) is false. (Parameter 'scope')", e.Message);
        Assert.Equal((scopes, channels, longest), (service.ScopeCount, machine.Protocol.ChannelCount, service.LongestConfirm));
    }

    [Fact]
    public void AServerScopeClosesOnceItsClearsLapseAndThenRegistersAgain()
    {
        var s = new Setup();
        s.Start();
        s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        double disposed = s.Kit.Elapsed;
        s.ServerScope.Dispose();
        RefusedWhileClosing(s.Kit.Server);
        Assert.True(s.Kit.RunUntil(() => !s.Kit.Server.Holds.IsClosing(Source), 62));
        Assert.InRange(s.Kit.Elapsed - disposed, 59.9, 60.1);
        var again = s.Kit.Server.Holds.Register(Source, new Rules());
        Assert.False(s.Kit.Server.Holds.IsClosing(Source));
        var duplicate = Assert.Throws<ArgumentException>(() => s.Kit.Server.Holds.Register(Source, new Rules()));
        Assert.Contains("is already registered on this machine", duplicate.Message);
        again.Dispose();
    }

    [Fact]
    public void AServerScopeClosesInARoundTripWhenTheClearIsAcknowledged()
    {
        var s = new Setup();
        s.Start();
        double disposed = s.Kit.Elapsed;
        s.ServerScope.Dispose();
        Assert.True(s.Kit.Server.Holds.IsClosing(Source));
        Assert.True(s.Kit.RunUntil(() => !s.Kit.Server.Holds.IsClosing(Source), 2));
        Assert.True(s.Kit.Elapsed - disposed < .5);
        s.Kit.Server.Holds.Register(Source, new Rules());
    }

    [Fact]
    public void APayerScopeClosesOnceItsTicketsEndAndThenRegistersAgain()
    {
        var s = new Setup();
        s.Kit.Link(s.Payer, s.Kit.Server).Hold();
        double requested = s.Kit.Elapsed;
        s.Request();
        s.PayerScope.Dispose();
        RefusedWhileClosing(s.Payer);
        Assert.True(s.Kit.RunUntil(() => !s.Payer.Holds.IsClosing(Source), 6));
        Assert.InRange(s.Kit.Elapsed - requested, 4.9, 5.1);
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
        Assert.Equal((0, 0), (s.Debits, s.Refunds));
        s.Payer.Holds.Register(Source, new Rules());
    }

    [Fact]
    public void ACommittedTicketWithNoServerEndsAtItsBoundWithTheChargeKept()
    {
        var s = new Setup();
        var ticket = s.Start();
        double committed = s.Kit.Elapsed;
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 15));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal("Server connection ended", s.Results[1].Reason);
        Assert.InRange(s.Kit.Elapsed - committed, 11.8, 12.1);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));

        s.Payer.WorldGone = false;
        s.Kit.Connect(s.Payer);
        Assert.True(s.Kit.RunUntil(() => s.Payer.Ready.Count > 0, 3));
        var server = s.Payer.Protocol.Connection(s.Payer.Protocol.Server);
        foreach (var op in new[] { HoldOp.Ended, HoldOp.Missing, HoldOp.Committed, HoldOp.Aborted })
        {
            var late = new HoldFrame { Op = op, Id = ticket.Id, Receipt = Guid.Empty, Target = s.Body.Key,
                Session = s.Payer.Protocol.Server, WorldUid = s.Kit.WorldUid };
            s.PayerScope.Receive(server, true, late);
        }
        s.Kit.RunUntil(() => false, 2);
        Assert.Equal(2, s.Outcomes.Count);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }

    [Fact]
    public void ACommittedTicketEndsAtOnceOnJoiningADifferentServer()
    {
        var s = new Setup();
        s.Start();
        long before = s.Kit.Server.Peer;
        s.Kit.RestartServer();
        Assert.NotEqual(before, s.Kit.Server.Peer);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 1));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }

    [Fact]
    public void APayerScopeDisposedWithNoServerClosesWithinTheCommittedBound()
    {
        var s = new Setup();
        s.Start();
        double committed = s.Kit.Elapsed;
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;
        s.PayerScope.Dispose();
        Assert.True(s.Payer.Holds.IsClosing(Source));
        Assert.True(s.Kit.RunUntil(() => !s.Payer.Holds.IsClosing(Source), 15));
        Assert.InRange(s.Kit.Elapsed - committed, 11.8, 12.1);
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
        s.Payer.WorldGone = false;
        s.Payer.Holds.Register(Source, new Rules());
    }

    [Fact]
    public void ACommittedTicketRejoiningTheSameServerHearsTheServer()
    {
        var s = new Setup();
        s.Start();
        s.Kit.Disconnect(s.Payer);
        s.Kit.RunUntil(() => false, 1);
        s.Kit.Connect(s.Payer);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 15));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.NotEqual("Server connection ended", s.Results[1].Reason);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }
    [Fact]
    public void ACommittedTicketEndsWhenItsServerNoLongerAnswers()
    {
        var s = new Setup();
        s.Start();
        double committed = s.Kit.Elapsed;
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        toPayer.QueuedBytes = 10240;
        s.ServerScope.Dispose();
        Assert.True(s.Kit.RunUntil(() => !s.Kit.Server.Holds.IsClosing(Source), 8));
        toPayer.QueuedBytes = 0;
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 20));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal("No ending heard from the server", s.Results[1].Reason);
        Assert.InRange(s.Kit.Elapsed - committed, 13.8, 14.2);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }

    private const string DeadlineReached = "Deadline reached", NoEndHeard = "No ending heard from the server";

    private static void RunPaused(NetKit kit, double seconds, Func<bool> until = null)
    {
        const float frame = .02f;
        for (double end = kit.Elapsed + seconds; kit.Elapsed < end && until?.Invoke() != true;)
        {
            kit.Step(frame);
            kit.JumpWorldTime(-frame);
        }
    }

    private static double LastAnswer(Setup s) => s.Kit.Trace.Last(e =>
        e.Kind == "receive" && e.To == s.Payer.Peer && Message(e)?.Op == HoldOp.Committed).Time;

    private static void OnlyCommitted(Setup s) => Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Outcomes));

    private static void EndedOnce(Setup s, string reason)
    {
        s.Kit.RunUntil(() => false, 3);
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes);
        Assert.Equal(reason, s.Results[1].Reason);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 9.9)]
    [InlineData(true, 1)]
    [InlineData(true, 9.9)]
    public void ATicketOfAPausedWorldWaitsForItsServersEnding(bool payerIsServer, double pausedAfter)
    {
        var kit = new NetKit(payerIsServer ? 0 : 2);
        var server = kit.Server.Holds.Register(Source, new Rules());
        var clients = kit.Clients.Select(c => c.Holds.Register(Source, new Rules())).ToArray();
        var scope = payerIsServer ? server : clients[1];
        var body = kit.Spawn("body", default, payerIsServer ? kit.Server : kit.Clients[0]);
        Assert.True(kit.RunUntilServerHas(body));
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == kit.Clients.Count, 2));
        var reports = new List<HoldEnding>();
        server.OperationEnded += reports.Add;
        var outcomes = new List<HoldOutcome>();
        int debits = 0, refunds = 0;
        scope.Request(body.Key, new byte[] { 1 }, 10, () => { debits++; return true; }, _ => refunds++, outcomes.Add);
        Assert.True(kit.RunUntil(() => outcomes.Count == 1, 3));
        double deadline = outcomes[0].Deadline;
        Assert.True(kit.RunUntil(() => kit.WorldTime >= deadline - 10 + pausedAfter, 10));

        RunPaused(kit, 15);
        Assert.Empty(reports);
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(outcomes).Kind);

        Assert.True(kit.RunUntil(() => reports.Count == 1 || outcomes.Count == 2, 10));
        Assert.Single(reports);
        kit.RunUntil(() => false, 5);
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, outcomes.Select(o => o.Kind));
        Assert.Equal((deadline, DeadlineReached), (outcomes[1].Deadline, outcomes[1].Reason));
        Assert.Equal((1, 0), (debits, refunds));
    }

    [Fact]
    public void AFrozenProcessHearsTheAnswerOnItsWayBeforeItEndsATicket()
    {
        var s = new Setup();
        s.Kit.Link(s.Payer, s.Kit.Server).Delay = s.Kit.Link(s.Kit.Server, s.Payer).Delay = .05;
        s.Start();
        int Questions() => s.Kit.Trace.Count(e => e.Kind == "send" && e.From == s.Payer.Peer && Message(e)?.Op == HoldOp.Query);
        int asked = Questions();
        Assert.True(s.Kit.RunUntil(() => Questions() > asked, 2));
        s.Kit.Elapsed += 15;
        s.Kit.RunUntil(() => false, 3);
        OnlyCommitted(s);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 8));
        EndedOnce(s, DeadlineReached);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AServerThatFallsSilentAroundAPauseStillEndsTheTicket(bool duringThePause)
    {
        var s = new Setup();
        s.Start();
        RunPaused(s.Kit, 15);
        if (!duringThePause) s.Kit.RunUntil(() => false, 2);
        OnlyCommitted(s);
        double heard = LastAnswer(s);
        s.Kit.Link(s.Kit.Server, s.Payer).Disconnected = true;
        if (duringThePause) RunPaused(s.Kit, 6, () => s.Outcomes.Count == 2);
        else s.Kit.RunUntil(() => s.Outcomes.Count == 2, 6);
        Assert.InRange(s.Kit.Elapsed - heard, 3.9, 4.2);
        EndedOnce(s, NoEndHeard);
    }

    [Fact]
    public void AReleaseThatIsNeverAnsweredStillEndsTheTicket()
    {
        var s = new Setup();
        var ticket = s.Start();
        double committed = s.Kit.Elapsed;
        s.Kit.Link(s.Kit.Server, s.Payer).Disconnected = true;
        Assert.True(s.PayerScope.Release(ticket.Id));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 20));
        Assert.InRange(s.Kit.Elapsed - committed, 13.8, 14.2);
        EndedOnce(s, NoEndHeard);
    }

    [Theory]
    [InlineData(5, 12)]
    [InlineData(15, 15)]
    public void AConnectionLostAfterAPauseEndsTheTicketAtItsFirstBound(double paused, double endsAfter)
    {
        var s = new Setup();
        s.Start();
        double committed = s.Kit.Elapsed;
        RunPaused(s.Kit, paused);
        OnlyCommitted(s);
        s.Kit.Disconnect(s.Payer);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 10));
        Assert.InRange(s.Kit.Elapsed - committed, endsAfter - .2, endsAfter + .2);
        EndedOnce(s, "Server connection ended");
    }

    [Fact]
    public void QuestionsFromBeforeALostConnectionDoNotCount()
    {
        var s = new Setup();
        s.Start();
        double committed = s.Kit.Elapsed;
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        RunPaused(s.Kit, 5);
        toPayer.Disconnected = true;
        RunPaused(s.Kit, 4);
        s.Kit.Disconnect(s.Payer);
        RunPaused(s.Kit, 2.5);
        toPayer.Disconnected = false;
        s.Kit.Connect(s.Payer);
        RunPaused(s.Kit, 1, () => s.Payer.Ready.Count > 0);
        Assert.NotEmpty(s.Payer.Ready);
        double rejoined = s.Kit.Elapsed;
        Assert.True(rejoined - committed < 11.8);
        toPayer.Disconnected = true;
        RunPaused(s.Kit, 6, () => s.Outcomes.Count == 2);
        Assert.InRange(s.Kit.Elapsed - rejoined, 2.9, 3.2);
        EndedOnce(s, NoEndHeard);
    }
}

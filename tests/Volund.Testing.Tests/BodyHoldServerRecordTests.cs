using Volund.Net;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    [Fact]
    public void AStartReceiptForAnEarlierRevisionDoesNotStartTheHold()
    {
        var s = new Setup(stationary: true);
        var toOwner = s.Kit.Link(s.Kit.Server, s.Owner);
        var ticket = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 5, () =>
        {
            toOwner.QueuedBytes = int.MaxValue;
            return true;
        }, _ => s.Refunds++, s.Results.Add);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "receive" && e.To == s.Kit.Server.Peer &&
            Message(e)?.Op == HoldOp.Paid && Message(e).Id == ticket.Id), 2));
        s.Kit.Step();

        var offer = s.Kit.Trace.Select(Message).First(f => f?.Op == HoldOp.Offer && f.Id == ticket.Id);
        var from = s.Kit.Server.Protocol.Connection(s.Owner.Peer);
        long paid = s.Kit.Server.Holds.Service.Revision;
        Assert.True(offer.Revision < paid);
        var early = offer.Copy(HoldOp.Started);
        s.ServerScope.Receive(from, false, early);
        for (int i = 0; i < 4; i++) s.Kit.Step();
        Assert.True(ticket.Pending);
        Assert.Empty(s.Results);

        var current = offer.Copy(HoldOp.Started);
        current.Revision = paid;
        s.ServerScope.Receive(from, false, current);
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 1));
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Results).Kind);
        Assert.Equal(0, s.Refunds);
    }

    [Fact]
    public void ARenewalRefusedForQueueRoomGoesOutAtTheFirstUpdateWithRoom()
    {
        var s = new Setup(stationary: true);
        var ticket = s.Start();
        int Renewals() => SentToOwner(s, ticket.Id).Count(renewal => renewal);
        double LastRenewal() => s.Kit.Trace.Last(e => e.Kind == "send" && e.From == s.Kit.Server.Peer && e.To == s.Owner.Peer &&
            System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(e.Data)).Contains("holds.renew.1")).Time;
        Assert.True(s.Kit.RunUntil(() => Renewals() >= 2, 3));
        double last = LastRenewal();

        var toOwner = s.Kit.Link(s.Kit.Server, s.Owner);
        s.Kit.RunUntil(() => s.Kit.Elapsed >= last + .4, 1);
        int before = Renewals();
        Assert.Equal(last, LastRenewal());
        toOwner.QueuedBytes = 10240;
        s.Kit.RunUntil(() => s.Kit.Elapsed >= last + .7, 1);
        Assert.Equal(before, Renewals());

        toOwner.QueuedBytes = 0;
        s.Kit.Step();
        s.Kit.Step();
        Assert.Equal(before + 1, Renewals());
    }

    [Fact]
    public void ARequestRefusedForAnOccupiedBodyRaisesNoEnding()
    {
        var s = new Setup(stationary: true);
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        var first = s.Start();
        var outcomes = new List<HoldOutcome>();
        var second = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 5, () => true, _ => { }, outcomes.Add);
        Assert.True(s.Kit.RunUntil(() => !second.Pending, 2));
        Assert.Equal("Invalid request, occupied body or capacity reached", Assert.Single(outcomes).Reason);
        s.Kit.Step();
        Assert.Empty(reports);

        Assert.True(s.ServerScope.Release(first.Id));
        s.Kit.Step();
        AssertEnding(reports, first, "Released", true, true);
    }

    [Fact]
    public void RemovingAHandlerOnceLeavesItsOtherSubscription()
    {
        var s = new Setup(admitRefusal: "Refused here");
        var heard = new List<HoldEnding>();
        Action<HoldEnding> listener = heard.Add;
        s.ServerScope.OperationEnded += listener;
        s.ServerScope.OperationEnded += listener;
        s.ServerScope.OperationEnded -= listener;
        var ticket = s.Request();
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 4));
        s.Kit.Step();
        AssertEnding(heard, ticket, "Refused here", false, false);
    }

    [Fact]
    public void EndingsOfOneUpdateArriveInTheOrderTheOperationsEnded()
    {
        var s = new Setup(admitRefusal: "Refused here");
        var heard = new List<HoldEnding>();
        s.ServerScope.OperationEnded += heard.Add;
        var first = s.Request();
        var second = s.Request();
        Assert.True(s.Kit.RunUntil(() => heard.Count == 2, 4));
        Assert.Equal(new[] { first.Id, second.Id }, heard.Select(e => e.HoldId));
    }
}

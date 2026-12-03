using Volund.Net;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    [Theory]
    [InlineData("admission", "Refused", false)]
    [InlineData("owner", "Unavailable", false)]
    [InlineData("owner disconnect", "Reservation no longer available", false)]
    [InlineData("payment", "Payment declined or reservation expired", false)]
    [InlineData("pause", HoldOutcome.PauseRefused, false)]
    [InlineData("start without grant", "Deadline reached", true)]
    public void ServerReportsEarlyEndingsWithNoDriveGrant(string ending, string reason, bool paid)
    {
        var s = new Setup(stationary: true, pause: ending == "pause");
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        if (ending == "admission") s.S.AdmitRefusal = new string('ä', 129);
        if (ending == "owner") s.O.Allow = false;
        if (ending == "owner disconnect") s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        bool veto = false;
        using var gate = Gate(s.Body.Loaded(s.Owner), () => veto);
        if (ending == "pause") s.O.Prepared = _ => veto = true;
        var ticket = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 5, () =>
        {
            if (paid) s.Kit.Link(s.Kit.Server, s.Owner).QueuedBytes = int.MaxValue;
            return paid;
        }, _ => { }, s.Results.Add);

        if (ending == "owner disconnect")
        {
            Assert.True(s.Kit.RunUntil(() => s.S.Admissions == 1, .5f));
            s.Kit.Disconnect(s.Owner);
        }
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 4));
        Assert.Equal(reason, Assert.Single(s.Results).Reason);
        Assert.DoesNotContain(ServerGrants(s.Kit), grant => grant.Id == ticket.Id);
        AssertEnding(reports, ticket, reason, paid, false);
    }

    [Fact]
    public void PayerOutcomeFramesCannotEndAHoldOrRaiseAClientEvent()
    {
        var s = new Setup(stationary: true);
        var reports = new List<HoldEnding>();
        var clientReports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        s.PayerScope.OperationEnded += clientReports.Add;
        s.OwnerScope.OperationEnded += clientReports.Add;
        var ticket = s.Start();

        var forged = ticket.Frame.Copy(HoldOp.Ended);
        forged.Reason = "Forged";
        var from = s.Kit.Server.Protocol.Connection(s.Payer.Peer);
        s.ServerScope.Receive(from, false, forged);
        s.ServerScope.Receive(from, false, forged.Copy(HoldOp.Aborted));
        s.Kit.Step();
        Assert.Empty(reports);

        Assert.True(s.PayerScope.Release(ticket.Id));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 2));
        AssertEnding(reports, ticket, "Released", true, true);
        Assert.Empty(clientReports);
    }

    [Fact]
    public void ServerReleaseInAPayerCallbackDefersTheEventAndLogsListenerFaults()
    {
        var s = new Setup();
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += _ => throw new InvalidOperationException("ending listener fault");
        s.ServerScope.OperationEnded += reports.Add;
        bool released = false;
        int reportsInsidePayment = -1;
        var ticket = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 5, () =>
        {
            var offer = Message(s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Offer));
            released = s.ServerScope.Release(offer.Id);
            reportsInsidePayment = reports.Count;
            return true;
        }, _ => s.Refunds++, s.Results.Add);

        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 3));
        Assert.True(released);
        Assert.Equal(0, reportsInsidePayment);
        Assert.Equal(1, s.Refunds);
        AssertEnding(reports, ticket, "Released", false, false);
        Assert.Contains(s.Kit.Trace, e => e.Kind == "warning" && e.Data.Contains("ending listener fault"));
    }

    private static void AssertEnding(List<HoldEnding> reports, HoldTicket ticket,
        string reason, bool paid, bool grantSent)
    {
        var report = Assert.Single(reports);
        Assert.Equal((ticket.Id, ticket.Frame.Target, reason, paid, grantSent),
            (report.HoldId, report.Target, report.Reason, report.PaymentConfirmed, report.DriveGrantSent));
    }
}

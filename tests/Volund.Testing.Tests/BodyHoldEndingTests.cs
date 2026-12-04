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

    [Fact]
    public void AnUnsubscribedListenerHearsNoEnding()
    {
        var s = new Setup(admitRefusal: "Refused here");
        var removed = new List<HoldEnding>();
        var kept = new List<HoldEnding>();
        Action<HoldEnding> listener = removed.Add;
        s.ServerScope.OperationEnded += listener;
        s.ServerScope.OperationEnded += kept.Add;
        s.ServerScope.OperationEnded -= listener;
        var ticket = s.Request();
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 4));
        s.Kit.Step();
        Assert.Empty(removed);
        AssertEnding(kept, ticket, "Refused here", false, false);
    }

    // Clients raise no ending, also when their own service stops with live tickets.
    [Fact]
    public void ClientsRaiseNoEndingWhenTheirServiceStops()
    {
        var s = new Setup(stationary: true);
        var clientReports = new List<HoldEnding>();
        s.PayerScope.OperationEnded += clientReports.Add;
        s.OwnerScope.OperationEnded += clientReports.Add;
        var ticket = s.Start();
        s.Payer.Holds.Service.Close();
        s.Owner.Holds.Service.Close();
        s.Kit.RunUntil(() => false, .5f);
        Assert.False(ticket.Pending);
        Assert.Empty(clientReports);
    }

    // A renewal is a drive grant too. An owner that reports Started for the paid revision before any full grant reached
    // it is then driven by renewals alone, and its ending still says a grant was sent.
    [Fact]
    public void ARenewalAloneCountsAsADriveGrant()
    {
        var s = new Setup(stationary: true);
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        var toOwner = s.Kit.Link(s.Kit.Server, s.Owner);
        var ticket = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 5, () =>
        {
            toOwner.QueuedBytes = int.MaxValue;
            return true;
        }, _ => s.Refunds++, s.Results.Add);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "receive" && e.To == s.Kit.Server.Peer &&
            Message(e)?.Op == HoldOp.Paid && Message(e).Id == ticket.Id), 2));
        s.Kit.Step();
        Assert.Empty(SentToOwner(s, ticket.Id));

        var offer = s.Kit.Trace.Select(Message).First(f => f?.Op == HoldOp.Offer && f.Id == ticket.Id);
        var started = offer.Copy(HoldOp.Started);
        started.Revision = s.Kit.Server.Holds.Service.Revision;
        s.ServerScope.Receive(s.Kit.Server.Protocol.Connection(s.Owner.Peer), false, started);
        toOwner.QueuedBytes = 0;
        Assert.True(s.Kit.RunUntil(() => SentToOwner(s, ticket.Id).Count != 0, 2));
        Assert.Equal(new[] { true }, SentToOwner(s, ticket.Id).Distinct());
        Assert.True(s.ServerScope.Release(ticket.Id));
        s.Kit.Step();
        AssertEnding(reports, ticket, "Released", true, true);
    }

    // Each drive grant the server sent the body's owner for one operation: true for a renewal, false for a full grant.
    private static List<bool> SentToOwner(Setup s, Guid id)
    {
        var sent = new List<bool>();
        foreach (var e in s.Kit.Trace.Where(e => e.Kind == "send" && e.From == s.Kit.Server.Peer && e.To == s.Owner.Peer))
        {
            var bytes = Convert.FromBase64String(e.Data);
            if (bytes.Length < 11 || bytes[0] != 2) continue;
            int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(9));
            var key = System.Text.Encoding.UTF8.GetString(bytes, 11, length);
            var payload = bytes[(11 + length)..];
            if (key.EndsWith("holds.renew.1"))
                HoldRenewals.Read(payload, s.Kit.Server.Peer, s.Kit.WorldUid, (_, f) => { if (f.Id == id) sent.Add(true); });
            else if (HoldFrame.Decode(payload) is { } f && f.Op == HoldOp.Live && f.Id == id) sent.Add(false);
        }
        return sent;
    }

    private static void AssertEnding(List<HoldEnding> reports, HoldTicket ticket,
        string reason, bool paid, bool grantSent)
    {
        var report = Assert.Single(reports);
        Assert.Equal((ticket.Id, ticket.Frame.Target, reason, paid, grantSent),
            (report.HoldId, report.Target, report.Reason, report.PaymentConfirmed, report.DriveGrantSent));
    }
}

using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// The documented timing guarantees of body holds, with P = PrepareSeconds, C = ConfirmSeconds, S = requested seconds.
public partial class BodyHoldTests
{
    private const double Step = .02, Slack = 3 * Step;

    // Every hold frame and renewal entry the server sent, with its time and the operation it grants.
    private static List<(double Time, long To, Guid Id, HoldOp Op)> ServerGrants(NetKit kit)
    {
        var grants = new List<(double, long, Guid, HoldOp)>();
        foreach (var e in kit.Trace.Where(e => e.Kind == "send" && e.From == kit.Server.Peer))
        {
            var bytes = Convert.FromBase64String(e.Data);
            if (bytes.Length < 11 || bytes[0] != 2) continue;
            int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(9));
            var key = System.Text.Encoding.UTF8.GetString(bytes, 11, length);
            var payload = bytes[(11 + length)..];
            if (key.EndsWith("holds.renew.1"))
                HoldRenewals.Read(payload, kit.Server.Peer, kit.WorldUid, (_, f) => grants.Add((e.Time, e.To, f.Id, HoldOp.Live)));
            else if (HoldFrame.Decode(payload) is { } f && f.Op == HoldOp.Live) grants.Add((e.Time, e.To, f.Id, f.Op));
        }
        return grants;
    }

    // 1. Latest start: from admission the server accepts the start receipt or ends the operation by admission + 3P + W.
    [Theory]
    [InlineData("owner silent", 1)]
    [InlineData("payer silent", 1)]
    [InlineData("no start receipt", 1)]
    [InlineData("no start receipt", .5)]
    public void TheServerStartsOrEndsAnOperationWithinThreeSetupPhases(string stall, double prepare)
    {
        var s = new Setup(stationary: true, prepare: prepare);
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        var server = s.Kit.Server.Holds.Service;
        if (stall == "owner silent") s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        if (stall == "payer silent") s.Paying = () => s.Kit.Link(s.Payer, s.Kit.Server).Hold();
        if (stall == "no start receipt") s.Paying = () => s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        double asked = s.Kit.Elapsed;
        var t = s.Request();
        s.Kit.Step();
        double wait = server.Authority.Wait(s.Body.Key, new KitMachine.OwnerWorld(s.Kit.Server).Now);
        Assert.Equal(0, wait);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 10));
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Results).Kind);
        Assert.InRange(s.Kit.Elapsed - asked, 0, 3 * prepare + wait + Slack);
        Assert.Equal(stall == "owner silent" ? 0 : 1, s.Debits);
        Assert.Equal(s.Debits, s.Refunds);
        bool started = stall == "no start receipt";
        AssertEnding(reports, t, "Deadline reached", started, started);
    }

    // W is the time left on the previous grant for the same body, from any scope; the server waits for it before offering.
    [Fact]
    public void ThePreviousGrantsFenceAddsAtMostItsRemainingTimeAndAtMostTheLongestConfirmation()
    {
        var s = new Setup(stationary: true);
        var longer = new Rules { ConfirmSeconds = 4, Velocity = System.Numerics.Vector3.Zero };
        var other = new Source("example", "longer");
        s.Kit.Server.Holds.Register(other, longer);
        s.Owner.Holds.Register(other, new Rules { ConfirmSeconds = 4, Velocity = System.Numerics.Vector3.Zero });
        var otherPayer = s.Payer.Holds.Register(other, new Rules { ConfirmSeconds = 4 });
        Assert.Equal(4, s.Kit.Server.Holds.LongestConfirmSeconds);
        var first = otherPayer.Request(s.Body.Key, new byte[] { 1 }, 10, () => true, _ => { }, _ => { });
        Assert.True(s.Kit.RunUntil(() => !first.Pending, 3));
        // The owner never acknowledges the revocation, so the grant runs its full confirmation.
        s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        Assert.True(otherPayer.Release(first.Id));
        s.Kit.RunUntil(() => false, .3f);
        var server = s.Kit.Server.Holds.Service;
        double now() => new KitMachine.OwnerWorld(s.Kit.Server).Now;
        double asked = s.Kit.Elapsed;
        var t = s.Request();
        s.Kit.Step();
        double wait = server.Authority.Wait(s.Body.Key, now());
        Assert.InRange(wait, .5, s.Kit.Server.Holds.LongestConfirmSeconds);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 12));
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Results).Kind);
        Assert.InRange(s.Kit.Elapsed - asked, wait, 3 * 1 + wait + Slack);
    }

    // 2. Owner cap: an owner stops driving no later than min(C, the server's C) after the probe of the newest confirmation
    // it accepted, which is no later than that confirmation's arrival.
    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public void AnOwnerStopsWithinTheShorterConfirmationOfItsNewestAcceptedGrant(double ownerConfirm, double serverConfirm)
    {
        var s = new Setup(ownerConfirm: ownerConfirm, serverConfirm: serverConfirm);
        s.Start();
        var body = s.Body.Loaded(s.Owner).Motion;
        Assert.True(s.Kit.RunUntil(() => false, 1.5f) || true);
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        double lastGrant = ServerGrants(s.Kit).Where(g => g.To == s.Owner.Peer).Max(g => g.Time);
        double lastWrite = s.Kit.Elapsed;
        int writes = body.Writes;
        while (s.Kit.Elapsed < lastGrant + 6)
        {
            s.Kit.Step();
            if (body.Writes != writes) { writes = body.Writes; lastWrite = s.Kit.Elapsed; }
        }
        Assert.True(lastWrite <= lastGrant + Math.Min(ownerConfirm, serverConfirm) + Step,
            $"last write {lastWrite - lastGrant:F3} s after the last grant");
        Assert.True(lastWrite >= lastGrant + Math.Min(ownerConfirm, serverConfirm) - .5);
    }

    // 3. Requester outcome: never paid, the ticket decides by 3P + C after the request; paid, by S + 3P + C + 60 s.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATicketDecidesWithinItsLocalCutoff(bool paid)
    {
        var s = new Setup(stationary: true);
        double asked = s.Kit.Elapsed, payment = double.NaN;
        if (!paid) s.Kit.Link(s.Payer, s.Kit.Server).Hold();
        else s.Paying = () => { payment = s.Kit.Elapsed; s.Kit.Link(s.Kit.Server, s.Payer).Hold(); s.Kit.Link(s.Payer, s.Kit.Server).Hold(); };
        var t = s.Request(duration: 5);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 80));
        var outcome = Assert.Single(s.Results);
        Assert.Equal(HoldOutcomeKind.Aborted, outcome.Kind);
        if (!paid)
        {
            Assert.Equal("No payment confirmation", outcome.Reason);
            Assert.InRange(s.Kit.Elapsed - asked, 3 + 2 - Slack, 3 + 2 + Slack);
        }
        else
        {
            Assert.Equal("Payment outcome unavailable", outcome.Reason);
            Assert.InRange(s.Kit.Elapsed - payment, 5 + 3 + 2 + 60 - Slack, 5 + 3 + 2 + 60 + Slack);
            Assert.Equal((1, 1), (s.Debits, s.Refunds));
        }
    }

    // 4. No grant after an ending, and 6. none after the server's service stops; the owner then stops within C.
    [Theory]
    [InlineData("release")]
    [InlineData("deadline")]
    [InlineData("server scope disposed")]
    [InlineData("server service stopped")]
    public void TheServerSendsNoGrantOrRenewalAfterAnOperationEnds(string ending)
    {
        var s = new Setup();
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        var t = ending == "deadline" ? StartFor(s, 2) : s.Start();
        var body = s.Body.Loaded(s.Owner).Motion;
        Assert.True(s.Kit.RunUntil(() => false, 1.2f) || true);
        switch (ending)
        {
            case "release": Assert.True(s.ServerScope.Release(t.Id)); break;
            case "deadline": Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 3)); break;
            case "server scope disposed": s.ServerScope.Dispose(); break;
            case "server service stopped": s.Kit.Server.Holds.Service.Close(); break;
        }
        double ended = s.Kit.Elapsed;
        Assert.Contains(ServerGrants(s.Kit), g => g.Id == t.Id);
        s.Kit.RunUntil(() => false, 4);
        AssertEnding(reports, t, ending switch
        {
            "release" => "Released",
            "deadline" => "Deadline reached",
            "server scope disposed" => "Scope closed",
            _ => "Body hold service stopped"
        }, true, true);
        Assert.DoesNotContain(ServerGrants(s.Kit), g => g.Id == t.Id && g.Time > ended);
        double lastGrant = ServerGrants(s.Kit).Where(g => g.Id == t.Id).Max(g => g.Time);
        int writes = body.Writes;
        s.Kit.RunUntil(() => false, 1);
        Assert.Equal(writes, body.Writes);
        Assert.True(s.Kit.Elapsed - 1 <= lastGrant + 2 + 4);
    }

    // 5b. After an operation ends before payment, the owner's clear holds the body's fence until acknowledged: about a
    // round trip, never more than C even when the acknowledgement is lost. No claim drives the body, and the pause ends
    // when the clear arrives.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEndBeforePaymentDelaysTheNextHoldAtMostC(bool ackLost)
    {
        var s = new Setup(stationary: true, pause: true);
        var body = s.Body.Loaded(s.Owner).Motion;
        var server = s.Kit.Server.Holds.Service;
        double Now() => new KitMachine.OwnerWorld(s.Kit.Server).Now;
        var t = s.PayerScope.Request(s.Body.Key, new byte[] { 1 }, 5, () =>
        {
            if (ackLost) s.Kit.Link(s.Owner, s.Kit.Server).Hold();
            return false;
        }, _ => { }, o => s.Results.Add(o));
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 3));
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Results).Kind);
        // The server still learns the payer declined over the payer's own link.
        double ended = s.Kit.Elapsed, longest = 0, opened = double.NaN;
        while (s.Kit.Elapsed < ended + 70)
        {
            double wait = server.Authority.Wait(s.Body.Key, Now());
            longest = Math.Max(longest, wait);
            if (wait == 0 && double.IsNaN(opened) && s.Kit.Elapsed > ended + Step) opened = s.Kit.Elapsed;
            s.Kit.Step();
        }
        Assert.InRange(longest, 0, 2);
        // Without a next hold, an unacknowledged clear keeps the fence until its lifetime, max(MaxSeconds, C), plus C.
        Assert.InRange(opened - ended, 0, ackLost ? 60 + 2 + Slack : .2);
        Assert.Equal(0, body.Writes);
        Assert.False(body.SuppressesAi);
        Assert.DoesNotContain(ServerGrants(s.Kit), g => g.Id == t.Id);
    }

    // With the owner's acknowledgements lost, the next request on the body withdraws the clear: from that admission the
    // fence wait only runs down, and is gone within C.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNextRequestWaitsAtMostCForAnUnacknowledgedClear(bool otherScope)
    {
        var s = new Setup(stationary: true);
        var other = new Source("example", "other");
        s.Kit.Server.Holds.Register(other, new Rules());
        s.Owner.Holds.Register(other, new Rules());
        var otherPayer = s.Payer.Holds.Register(other, new Rules());
        var server = s.Kit.Server.Holds.Service;
        double Now() => new KitMachine.OwnerWorld(s.Kit.Server).Now;
        var t = s.PayerScope.Request(s.Body.Key, new byte[] { 1 }, 5, () => { s.Kit.Link(s.Owner, s.Kit.Server).Hold(); return false; },
            _ => { }, o => s.Results.Add(o));
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 3));
        s.Kit.RunUntil(() => false, 1);
        Assert.True(server.Authority.Wait(s.Body.Key, Now()) > 0);
        if (otherScope) otherPayer.Request(s.Body.Key, new byte[] { 1 }, 5, () => true, _ => { }, _ => { });
        else s.Request();
        s.Kit.Step();
        double admitted = s.Kit.Elapsed, last = server.Authority.Wait(s.Body.Key, Now());
        Assert.InRange(last, Step, 2);
        while (server.Authority.Wait(s.Body.Key, Now()) > 0)
        {
            s.Kit.Step();
            double wait = server.Authority.Wait(s.Body.Key, Now());
            Assert.True(wait <= last, $"the fence grew from {last:F3} to {wait:F3}");
            last = wait;
            Assert.True(s.Kit.Elapsed <= admitted + 2 + Step);
        }
    }

    // 5. No drive grant before payment: an operation refused or abandoned before payment was never granted.
    [Theory]
    [InlineData("payment declined")]
    [InlineData("pause refused")]
    [InlineData("owner refused")]
    public void NoGrantIsSentBeforePayment(string refusal)
    {
        var s = new Setup(stationary: true, pause: refusal == "pause refused");
        bool veto = false;
        using var gate = Gate(s.Body.Loaded(s.Owner), () => veto);
        if (refusal == "pause refused") s.O.Prepared = _ => veto = true;
        if (refusal == "owner refused") s.O.Allow = false;
        bool declined = refusal == "payment declined";
        int grantsAtPayment = -1;
        var t = s.PayerScope.Request(s.Body.Key, new byte[] { 1 }, 5, () =>
        {
            grantsAtPayment = ServerGrants(s.Kit).Count(g => g.Id != Guid.Empty);
            return !declined;
        }, _ => { }, o => s.Results.Add(o));
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 3));
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Results).Kind);
        s.Kit.RunUntil(() => false, 2);
        Assert.DoesNotContain(ServerGrants(s.Kit), g => g.Id == t.Id);
        if (declined) Assert.Equal(0, grantsAtPayment);
        Assert.Equal(0, s.Body.Loaded(s.Owner).Motion.Writes);
    }
}

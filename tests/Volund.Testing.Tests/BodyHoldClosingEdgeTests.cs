using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Edge cases of closing-scope timing and committed-ticket local end bounds.
public partial class BodyHoldTests
{
    [Fact]
    public void IsClosingRemainsTrueInsideFinalOutcomeCallbackUntilCloseRuns()
    {
        var s = new Setup();
        bool? closingInCallback = null;
        Exception registerInCallback = null;
        var outcomes = new List<HoldOutcomeKind>();
        s.PayerScope.Request(s.Body.Key, new byte[] { 1 }, 10, () => true, _ => { }, o =>
        {
            outcomes.Add(o.Kind);
            if (o.Kind == HoldOutcomeKind.Ended)
            {
                closingInCallback = s.Payer.Holds.IsClosing(Source);
                try { s.Payer.Holds.Register(Source, new Rules()); }
                catch (Exception ex) { registerInCallback = ex; }
            }
        });
        Assert.True(s.Kit.RunUntil(() => outcomes.Count == 1, 3));
        s.PayerScope.Dispose();
        Assert.True(s.Payer.Holds.IsClosing(Source));
        Assert.True(s.Kit.RunUntil(() => outcomes.Count == 2, 3));
        Assert.Equal(true, closingInCallback);
        Assert.IsType<ArgumentException>(registerInCallback);
        Assert.False(s.Payer.Holds.IsClosing(Source));
        s.Payer.Holds.Register(Source, new Rules());
    }

    [Fact]
    public void DuplicateCommittedFrameDoesNotExtendLocalEndBound()
    {
        var s = new Setup();
        var ticket = s.Start();
        double committed = s.Kit.Elapsed;
        s.Kit.RunUntil(() => false, 5);

        var serverConn = s.Payer.Protocol.Connection(s.Payer.Protocol.Server);
        var duplicate = new HoldFrame
        {
            Op = HoldOp.Committed, Id = ticket.Id, Receipt = ticket.Frame.Receipt, Target = s.Body.Key,
            Session = s.Payer.Protocol.Server, WorldUid = s.Kit.WorldUid, Deadline = s.Payer.WorldTime + 10
        };
        s.PayerScope.Receive(serverConn, true, duplicate);
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;

        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 10));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.InRange(s.Kit.Elapsed - committed, 11.7, 12.2);
    }

    [Fact]
    public void CommittedTicketWithNoServerUsesRemainingWorldTimeAtCommit()
    {
        var s = new Setup();
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        s.Paying = () => toPayer.QueuedBytes = 10240;
        var ticket = s.Request(10);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Server.Protocol.KeptCount == 1, 3));
        // Hold Committed for 4 seconds while the hold runs on the owner.
        s.Kit.RunUntil(() => false, 4);
        toPayer.QueuedBytes = 0;
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 2));
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Outcomes));
        double committed = s.Kit.Elapsed;

        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 10));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        // Only ~6s remained at commit, plus C=2s => ~8s, well short of S+C=12s.
        Assert.InRange(s.Kit.Elapsed - committed, 7.5, 8.6);
    }

    [Fact]
    public void CommittedTicketLocalEndBoundClampsRemainingTimeToRequestedSeconds()
    {
        var s = new Setup();
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        s.Paying = () => toPayer.Hold();
        var ticket = s.Request(4);
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 3));

        // Deliver a Committed frame whose deadline is far ahead of local WorldTime + S (e.g. clock skew).
        var serverConn = s.Payer.Protocol.Connection(s.Payer.Protocol.Server);
        var skewed = new HoldFrame
        {
            Op = HoldOp.Committed, Id = ticket.Id, Receipt = ticket.Frame.Receipt, Target = s.Body.Key,
            Session = s.Payer.Protocol.Server, WorldUid = s.Kit.WorldUid, Deadline = s.Payer.WorldTime + 50
        };
        double committed = s.Kit.Elapsed;
        s.PayerScope.Receive(serverConn, true, skewed);
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;

        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 8));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        // Clamped to S (4) + C (2) = 6s, never 52s.
        Assert.InRange(s.Kit.Elapsed - committed, 5.8, 6.2);
    }
}

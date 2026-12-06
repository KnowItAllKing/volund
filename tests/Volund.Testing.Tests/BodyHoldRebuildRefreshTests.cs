using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    private static bool RenewalArrived(KitTrace e, KitMachine at) => e.Kind == "receive" && e.To == at.Peer && IsRenewal(e);
    private static bool RefreshSent(KitTrace e, KitMachine by) =>
        e.Kind == "send" && e.From == by.Peer && !IsRenewal(e) && Message(e)?.Op == HoldOp.Refresh;

    private static void UnloadThroughRenewals(Setup s, int renewals)
    {
        s.Kit.Unload(s.Owner, s.Body);
        int cut = s.Kit.Trace.Count;
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Skip(cut).Count(e => RenewalArrived(e, s.Owner)) >= renewals,
            renewals * .6f));
    }

    [Fact]
    public void ABodyRebuiltAfterARenewalGetsItsTermsBeforeTheNextRenewal()
    {
        var s = new Setup(stationary: true); s.Start();
        UnloadThroughRenewals(s, 1);
        s.Kit.Load(s.Owner, s.Body);
        var rebuilt = s.Body.Loaded(s.Owner);
        int cut = s.Kit.Trace.Count;
        double loaded = s.Kit.Elapsed;
        Assert.True(s.Kit.RunUntil(() => s.O.Restorations == 1, .4f));
        Assert.Same(rebuilt, s.O.Restored);
        var since = s.Kit.Trace.Skip(cut).ToList();
        Assert.DoesNotContain(since, e => RenewalArrived(e, s.Owner));
        Assert.InRange(s.Kit.Elapsed - loaded, 0, .15);
        Assert.Single(since, e => RefreshSent(e, s.Owner));
        Assert.True(s.Kit.RunUntil(() => rebuilt.Motion.Writes > 0, .2f));
        Assert.Equal(1, s.Debits); Assert.Equal(0, s.Refunds);
    }

    [Fact]
    public void NoRefreshIsSentOnceTheRememberedRenewalHasExpired()
    {
        var s = new Setup(stationary: true); s.Start();
        UnloadThroughRenewals(s, 1);
        var down = s.Kit.Link(s.Kit.Server, s.Owner);
        down.Loss = 1;
        s.Kit.RunUntil(() => false, 2.2f);
        s.Kit.Load(s.Owner, s.Body);
        int cut = s.Kit.Trace.Count;
        s.Kit.RunUntil(() => false, .3f);
        Assert.DoesNotContain(s.Kit.Trace.Skip(cut), e => RefreshSent(e, s.Owner));
        Assert.Equal(0, s.O.Restorations);
    }

    [Fact]
    public void ARebuiltBodyWhoseNoteArrivesLaterStillAsksOnce()
    {
        var s = new Setup(stationary: true); s.Start();
        var note = s.Body.DataSeenBy(s.Owner, HoldNote.Name);
        Assert.NotNull(note);
        UnloadThroughRenewals(s, 1);
        s.Kit.Link(s.Kit.Server, s.Owner).Loss = 1;
        s.Kit.Load(s.Owner, s.Body);
        s.Kit.RemoveData(s.Body, s.Owner, HoldNote.Name);
        int cut = s.Kit.Trace.Count;
        s.Kit.RunUntil(() => false, .3f);
        Assert.DoesNotContain(s.Kit.Trace.Skip(cut), e => RefreshSent(e, s.Owner));
        s.Kit.SetData(s.Body, s.Owner, HoldNote.Name, note);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Skip(cut).Any(e => RefreshSent(e, s.Owner)), .3f));
        s.Kit.RunUntil(() => false, .5f);
        Assert.Single(s.Kit.Trace.Skip(cut), e => RefreshSent(e, s.Owner));
    }

    [Fact]
    public void ABodyNeverSeenUnloadedSendsNoRefresh()
    {
        var s = new Setup(stationary: true); s.Start();
        int cut = s.Kit.Trace.Count;
        s.Kit.RunUntil(() => false, 2);
        Assert.Contains(s.Kit.Trace.Skip(cut), e => RenewalArrived(e, s.Owner));
        Assert.DoesNotContain(s.Kit.Trace.Skip(cut), e => RefreshSent(e, s.Owner));
        Assert.Equal(0, s.O.Restorations);
    }

    [Fact]
    public void SeveralRenewalsWhileUnloadedDrawOneRefresh()
    {
        var s = new Setup(stationary: true); s.Start();
        UnloadThroughRenewals(s, 3);
        s.Kit.Load(s.Owner, s.Body);
        int cut = s.Kit.Trace.Count;
        Assert.True(s.Kit.RunUntil(() => s.O.Restorations == 1, .4f));
        s.Kit.RunUntil(() => false, 1.5f);
        Assert.Single(s.Kit.Trace.Skip(cut), e => RefreshSent(e, s.Owner));
        Assert.Equal(1, s.O.Restorations);
    }
}

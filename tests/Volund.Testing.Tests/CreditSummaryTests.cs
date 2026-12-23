using Volund.Control;
using Volund.Contracts;

namespace Volund.Testing.Tests;

public class CreditSummaryTests
{
    [Fact]
    public void MeasuredSizesForTheReviewFightAndTheLargestSummary()
    {
        var creature = new CreditSummary();
        for (int i=1; i<=3; i++) creature.Add(i,ContributionKind.Hit,i,30);
        creature.Add(1,ContributionKind.StatusTick,4,5);
        creature.Effect(77,1,4);
        var player = new CreditSummary();
        for (int i=1; i<=16; i++) player.Add(0,ContributionKind.Hit,i,3);
        var full = new CreditSummary();
        for (int i=1; i<=5; i++) full.Add(i,ContributionKind.Hit,i,1);
        for (int i=1; i<=4; i++) full.Effect(i,10+i,6);
        Assert.Equal(122,full.Encode(6).Length);
        Assert.Equal(52,creature.Encode(4).Length);
        Assert.Equal(10,player.Encode(16).Length);
        Assert.Equal(550,10*creature.Encode(4).Length+3*player.Encode(16).Length);
        Assert.Equal(48,Assert.Single(Rows(player)).Damage);
        Assert.Equal(full.Encode(6),CreditSummary.Decode(full.Encode(6),6).Encode(6));
    }

    private static List<Contribution> Rows(CreditSummary summary)
    {
        var entries = new List<Contribution>();
        summary.Read(entries);
        return entries;
    }

    [Fact]
    public void DistinctPlayersHavePriorityAndOmittedEffectsDoNotGetCreditAfterHandoff()
    {
        var summary = new CreditSummary();
        for (int i=1; i<=5; i++) summary.Add(i,ContributionKind.Hit,i,3.2f);
        summary.Add(1,ContributionKind.StatusTick,7,2.8f);
        for (int i=1; i<=5; i++) summary.Effect(i,100+i,7);
        var restored = CreditSummary.Decode(summary.Encode(7),7);
        var rows = Rows(restored);
        Assert.Equal(new long[]{2,3,4,5,1},rows.Select(e=>e.PlayerId));
        Assert.All(rows,e=>{Assert.Equal(3,e.Damage); Assert.True(e.SummaryOnly); Assert.Equal(0,e.Count);});
        var owner = new CreditLedger(); restored.Inherit(owner);
        Assert.Equal(0,owner.Applier(1));
        for (int i=2; i<=5; i++) Assert.Equal(i+100,owner.Applier(i));
        owner.Add(1,default,ContributionKind.StatusTick,"","","",8,2);
        var id = Guid.NewGuid();
        owner.Freeze(id,new ObjectKey(1,2),1,0,8,default);
        var report = owner.Report(new LethalHit(id,"Fall","",0,""));
        var delivered = Net.KillWire.Decode(Net.KillWire.Encode(report),default);
        Assert.Equal(report.Contributions.ToArray(),delivered.Contributions.ToArray());
        Assert.False(delivered.Contributions[^1].SummaryOnly);
        Assert.Equal(5,delivered.Contributions.Count(e=>e.SummaryOnly));
    }

    [Fact]
    public void UntouchedAndExpiredSummariesHaveNoValue()
    {
        var s=new CreditSummary();
        Assert.Null(s.Encode(0));
        s.Add(40,ContributionKind.Hit,5,3);
        s.Effect(77,40,10);
        var first=s.Encode(10);
        Assert.Single(Rows(CreditSummary.Decode(first,64)));
        Assert.Empty(Rows(CreditSummary.Decode(first,65)));
        Assert.False(CreditSummary.Decode(first,69).Empty);
        Assert.True(CreditSummary.Decode(first,70).Empty);
        Assert.Null(s.Encode(70));
    }

    [Theory]
    [InlineData(3700u)]
    [InlineData(uint.MaxValue)]
    public void ASummaryDatedAheadCountsFromItsArrival(uint written)
    {
        var s = new CreditSummary();
        s.Add(40,ContributionKind.Hit,written-7d,3);
        s.Add(41,ContributionKind.Hit,written,4);
        s.Effect(77,40,written-2d);
        var bytes = s.Encode(written);
        Assert.Equal(new[] { 93d, 100d },Rows(CreditSummary.Decode(bytes,100,100.5)).Select(r => r.LastAt));
        Assert.Equal(new[] { 93d, 100d },Rows(CreditSummary.Decode(bytes,152,100.5)).Select(r => r.LastAt));
        Assert.Equal(new[] { 100d },Rows(CreditSummary.Decode(bytes,153,100.5)).Select(r => r.LastAt));
        Assert.Equal(160,CreditSummary.Decode(bytes,130,100.5).Expires);
        Assert.False(CreditSummary.Decode(bytes,159,100.5).Empty);
        Assert.True(CreditSummary.Decode(bytes,160,100.5).Empty);
        var early = Rows(CreditSummary.Decode(bytes,3,3));
        Assert.Equal(new[] { 0d, 3d },early.Select(r => r.LastAt));
    }

    [Fact]
    public void AnHonestSummaryKeepsItsOwnSecondsHoweverLateItArrives()
    {
        var s = new CreditSummary();
        s.Add(40,ContributionKind.Hit,95,3);
        s.Add(41,ContributionKind.Hit,100,4);
        foreach (double arrival in new[] { 100, 100.9, 130 })
            Assert.Equal(new[] { 95d, 100d },Rows(CreditSummary.Decode(s.Encode(100),130,arrival)).Select(r => r.LastAt));
    }

    [Fact]
    public void AnAgeOlderThanItsOwnSummaryIsStillRefusedWhateverTheArrival()
    {
        var s = new CreditSummary();
        s.Add(40,ContributionKind.Hit,5,3);
        var bytes = s.Encode(5);
        bytes[^3] = 6;
        Assert.True(CreditSummary.Decode(bytes,5,5).Empty);
        Assert.True(CreditSummary.Decode(bytes,100,100).Empty);
    }

    [Fact]
    public void QuietOwnerRemovesThePublishedValueWithoutAnotherHit()
    {
        var victim = new HealthKit();
        victim.Hit("Fall", 3);
        Assert.Equal(1,victim.Writes);
        victim.WorldTime = 59;
        victim.Advance(59);
        Assert.Equal(1,victim.Writes);
        victim.WorldTime = 60;
        victim.Advance(1);
        Assert.Equal(2,victim.Writes);
        victim.Advance(1);
        Assert.Equal(2,victim.Writes);
        var received = new List<Contribution>();
        Assert.Equal(1,victim.ReadContributions(received));
        victim.Owned = false;
        Assert.Equal(0,victim.ReadContributions(received));
    }

    [Fact]
    public void HandoffOmitsExpiredEffectInstancesRemovedFromAFullOwnerTable()
    {
        var ledger = new CreditLedger();
        var summary = new CreditSummary();
        for (int hash = 1; hash <= 16; hash++)
        {
            ledger.AppliedEffect(hash,hash,1);
            summary.Effect(hash,hash,1);
        }
        Assert.True(ledger.AppliersFull);
        summary.Published(1);
        ledger.ForgetInactive(hash => hash != 15);
        summary.ForgetMissingAppliers(ledger);
        Assert.True(summary.Due(1));
        var successor = new CreditLedger();
        CreditSummary.Decode(summary.Encode(1),1).Inherit(successor);
        Assert.Equal(0,successor.Applier(15));
        Assert.Equal(16,successor.Applier(16));
    }

    [Fact]
    public void RepeatWritesUseOneElapsedSecondButANewApplierPublishesAtOnce()
    {
        var summary=new CreditSummary();
        summary.Add(7,ContributionKind.Hit,0,2);
        Assert.True(summary.Due(4));
        summary.Published(4);
        Assert.False(summary.Due(10));
        summary.Add(7,ContributionKind.Hit,0,2);
        Assert.False(summary.Due(4.999));
        Assert.True(summary.Due(5));
        summary.Published(5);
        summary.Effect(12,7,1);
        Assert.True(summary.Due(5));
        var owner=new CreditLedger(); owner.AppliedEffect(12,7,1); owner.AppliedEffect(12,8,1);
        Assert.Equal(8,owner.Applier(12));
    }
    [Theory]
    [InlineData("extra row")][InlineData("extra effect")][InlineData("zero effect player")]
    [InlineData("duplicate effect")][InlineData("duplicate row")][InlineData("duplicate player")]
    [InlineData("bad kind")][InlineData("bad age")][InlineData("bad index")][InlineData("trailing")]
    public void InvalidSummaryCannotPartiallyRestoreAPlayerOrApplier(string problem)
    {
        using var s=new MemoryStream(); using var w=new BinaryWriter(s);
        w.Write(100u);
        int nr=problem=="extra row" ? 6 : problem=="duplicate row" ? 2 : 1;
        int ne=problem=="extra effect" ? 5 : problem=="duplicate effect" ? 2 : 1;
        w.Write((byte)(nr | ne<<4));
        bool duplicateId=problem=="duplicate player";
        w.Write((byte)(duplicateId ? 2 : 1)); w.Write(73L); if(duplicateId) w.Write(73L);
        for(int i=0;i<nr;i++)
        {
            w.Write((byte)(problem=="bad index" ? 2 : problem=="bad kind" ? 81 :
                problem=="duplicate row" ? 1 : (i%5)<<4 | (i==5 ? 0 : 1)));
            w.Write((byte)(problem=="bad age" ? 60 : 5)); w.Write((ushort)3);
        }
        for(int i=0;i<ne;i++)
        {
            w.Write((byte)(problem=="zero effect player"?0:1)); w.Write((byte)3);
            w.Write(problem=="duplicate effect"?1:i+1);
        }
        if(problem=="trailing") w.Write((byte)4);
        Assert.True(CreditSummary.Decode(s.ToArray(),100).Empty);
    }
}

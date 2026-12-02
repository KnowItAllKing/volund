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
}

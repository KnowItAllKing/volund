using Volund.Control;

namespace Volund.Testing.Tests;

public class StatusCreditTests
{
    [Theory]
    [InlineData(CreditEffectChange.Poison,true,4,5,10)]
    [InlineData(CreditEffectChange.Poison,true,5,5,20)]
    [InlineData(CreditEffectChange.Poison,true,6,6,20)]
    [InlineData(CreditEffectChange.Poison,false,6,6,10)]
    [InlineData(CreditEffectChange.Fire,false,.1,0,10)]
    [InlineData(CreditEffectChange.Fire,true,.1,0,20)]
    [InlineData(CreditEffectChange.Spirit,false,.1,0,10)]
    [InlineData(CreditEffectChange.Spirit,true,.1,0,20)]
    [InlineData(CreditEffectChange.HitAdd,false,0,0,10)]
    [InlineData(CreditEffectChange.HitAdd,true,0,0,20)]
    [InlineData(CreditEffectChange.HitReset,true,0,0,20)]
    [InlineData(CreditEffectChange.FreshInstance,true,0,0,0)]
    [InlineData(CreditEffectChange.EnvironmentReset,true,0,0,10)]
    public void TickCreditFollowsTheObservedNativeResult(CreditEffectChange change,bool present,float dose,float remaining,long expected)
    {
        var kit=new HealthKit();
        kit.ApplyEffect(41,10,true);
        kit.ObserveEffect(41,20,change,present,dose,remaining);
        kit.HitWithCredit("tick",1,null,statusTick:true,effect:41);
        var rows=new List<Contribution>();
        kit.ReadContributions(rows);
        Assert.Equal((expected,ContributionKind.StatusTick),(rows[0].PlayerId,rows[0].Kind));
    }
    [Theory]
    [InlineData(true,true,true,true,ContributionKind.StatusTick)]
    [InlineData(false,true,true,true,ContributionKind.Fall)]
    [InlineData(false,false,false,true,ContributionKind.Hit)]
    [InlineData(false,false,true,false,ContributionKind.Hit)]
    [InlineData(false,false,false,false,ContributionKind.Environment)]
    public void DamageClassificationUsesTheObservedPath(bool tick,bool fall,bool attacker,bool tag,ContributionKind kind)
        => Assert.Equal(kind,StatusCredit.Kind(tick,fall,attacker,tag));
}

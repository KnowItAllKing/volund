using Volund.Control;

namespace Volund.Testing.Tests;

public class CreditRetentionTests
{
    [Fact]
    public void OnlyRowForOldestPlayerSurvivesAheadOfAnotherPlayersSecondRow()
    {
        var summary = new CreditSummary();
        summary.Add(1,ContributionKind.Fall,1,1);
        summary.Add(2,ContributionKind.Hit,2,1);
        summary.Add(2,ContributionKind.Fall,3,1);
        for (int player=3; player<=5; player++) summary.Add(player,ContributionKind.Hit,player+1,1);
        var rows = new List<Contribution>();
        CreditSummary.Decode(summary.Encode(7),7).Read(rows);
        Assert.Equal(new long[] {1,2,3,4,5},rows.Select(r => r.PlayerId));
        Assert.Equal(ContributionKind.Fall,rows[1].Kind);
    }

    [Fact]
    public void ARefreshedRowUsesLatestSecondAndSaturatesWhileAnOlderRowExpiresImmediately()
    {
        var summary = new CreditSummary();
        summary.Add(1,ContributionKind.Hit,0,1);
        summary.Add(2,ContributionKind.Hit,3,45000);
        summary.Add(2,ContributionKind.Hit,59,40000);
        summary.Published(100);
        summary.Expire(60);
        Assert.True(summary.Due(100));
        var rows = new List<Contribution>();
        CreditSummary.Decode(summary.Encode(60),60).Read(rows);
        var row = Assert.Single(rows);
        Assert.Equal((59d,65535f),(row.LastAt,row.Damage));
    }

    [Fact]
    public void SurplusIdentityTableInvalidatesTheWholeSummary()
    {
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write(1u); w.Write((byte)1); w.Write((byte)2); w.Write(1L); w.Write(2L);
        w.Write((byte)1); w.Write((byte)0); w.Write((ushort)1);
        Assert.True(CreditSummary.Decode(s.ToArray(),1).Empty);
    }

    [Fact]
    public void ADisposedPendingFloorNeverActivatesAndADuplicateNeverCallsItsPredicate()
    {
        var guard = new CallbackGuard(_ => {});
        var warnings = new List<string>();
        var floors = new HealthFloors(guard,warnings.Add);
        var source = new Source("test","floor");
        object subject = new();
        floors.Observe(subject,_ => true);
        new ConsumerAction<int>(_ => floors.Add(source,_ => true,50).Dispose()).Notify(guard,0,out var error);
        Assert.Null(error);
        Assert.False(floors.Any);
        using var first = floors.Add(source,_ => true,12);
        int calls = 0;
        using var duplicate = floors.Add(source,_ => { calls++; return true; },25);
        Assert.Equal(0,calls);
        Assert.Single(warnings);
        Assert.Equal(12,floors.Minimum(subject,_ => true));
    }

    [Fact]
    public void SubjectIsProvisionallyProtectedDuringItsOwnFirstSelection()
    {
        var floors = new HealthFloors(new CallbackGuard(_ => {}),_ => {});
        float nested = -1;
        using var rule = floors.Add(new Source("test","rule"),s =>
        {
            nested = floors.Minimum(s,_ => true);
            return false;
        },20);
        Assert.Equal(0,floors.Minimum(new object(),_ => true));
        Assert.Equal(20,nested);
    }
}

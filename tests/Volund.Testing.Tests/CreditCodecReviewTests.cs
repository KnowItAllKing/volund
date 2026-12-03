using System.Numerics;
using Volund.Contracts;
using Volund.Control;

namespace Volund.Testing.Tests;

public class CreditCodecReviewTests
{
    private static readonly Source Source = new("fixture","credit");
    private static readonly Guid Id = new("7266f6f0-788f-482c-8dea-12059881428f");
    private static readonly ObjectKey Victim = new(11,12);
    private static readonly LethalHit Hit = new(Id,"Fall","1:2",3,"lethal");

    [Fact]
    public void MergeKeyUsesObjectAndSourceAndUpdatesTheLatestSkill()
    {
        var l = new CreditLedger();
        var a = new ObjectKey(1,2); var b = new ObjectKey(1,3);
        l.Add(1,a,ContributionKind.Hit,"one","m","A",2,3);
        l.Add(1,b,ContributionKind.Hit,"one","m","A",3,4);
        l.Add(1,a,ContributionKind.Hit,"two","m","A",4,5);
        l.Add(1,a,ContributionKind.Hit,"one","n","B",5,6);
        var rows = new List<Contribution>(); l.Read(rows);
        Assert.Equal(3,rows.Count);
        var row = rows[^1];
        Assert.Equal((a,"one","n","B",2d,5d,9f,2),(row.Contributor,row.SourceKey,row.Marker,row.Skill,row.FirstAt,row.LastAt,row.Damage,row.Count));
    }

    [Fact]
    public void DeathIsImmutableUntilRecoveryAndRequiresItsLethalId()
    {
        var l = new CreditLedger();
        for (int i=1; i<=16; i++) l.Add(i,default,ContributionKind.Hit,"","","",20,1);
        l.Add(1,default,ContributionKind.Hit,"","","",19,2);
        l.Add(99,default,ContributionKind.Hit,"","","",1,40);
        l.AppliedEffect(2,7,3);
        var pos = new Vector3(4,-5,6);
        l.Freeze(Id,Victim,41,85,92,pos,(2,215.75f,true));
        Assert.Equal(0,l.Applier(2));
        l.AppliedEffect(2,9,5);
        Assert.Equal(0,l.Applier(2));
        var bytes = l.Encode();
        l.Add(123,default,ContributionKind.Hit,"x","y","z",1000,10);
        l.Freeze(Guid.NewGuid(),default,0,0,0,default);
        Assert.Equal(bytes,l.Encode());
        Assert.Null(l.Report(new LethalHit(Guid.NewGuid(),"x","",0,"")));
        var copy = CreditLedger.Decode(bytes).Report(Hit);
        Assert.Equal((Id,Victim,41,85L,92d,pos),(copy.KillId,copy.Victim,copy.VictimPrefab,copy.VictimPlayerId,copy.At,copy.Position));
        Assert.Equal((2,215.75f,true),(copy.VictimLevel,copy.VictimMaxHealth,copy.VictimTamed));
        Assert.Equal(99,copy.Contributions[^1].PlayerId);
        Assert.DoesNotContain(copy.Contributions,e=>e.PlayerId==2);
        Assert.Equal(l.Report(Hit).Contributions.ToArray(),copy.Contributions.ToArray());
        l.Recover();
        Assert.Equal(0,l.Read(new()));
        Assert.Equal(Guid.Empty,l.DeathId);
        Assert.Null(l.Report(Hit));
        l.Add(9,default,ContributionKind.Hit,"","","",1,1);
        l.AppliedEffect(3,9,1);
        l.Recover();
        Assert.Equal(0,l.Applier(3));
        Assert.Equal(0,l.Read(new()));
    }

    private static byte[] Frozen(string fault)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write((byte)(fault == "flag" ? 3 : 1));
        w.Write((fault == "uuid" ? Guid.Empty : Id).ToByteArray());
        w.Write(fault == "victim" ? 0L : Victim.User); w.Write(fault == "victim" ? 0u : Victim.Id); w.Write(41); w.Write(85L);
        w.Write(fault == "death time" ? double.NaN : 92d);
        w.Write(fault == "position" ? float.PositiveInfinity : 4f); w.Write(-5f); w.Write(6f);
        int n = fault switch { "rows" => 17, "bytes" => 16, "duplicate" => 2, _ => 1 };
        w.Write((byte)n);
        for (int i=0; i<n; i++)
        {
            w.Write(fault == "duplicate" ? 1L : (long)i+1); w.Write(0L); w.Write(0u);
            w.Write((byte)(fault == "kind" ? 5 : fault is "false summary" or "inherited tag" ? 128 : 0));
            w.Write(fault == "source" ? new string('s',65) : fault == "inherited tag" ? "unavailable" : "");
            if (fault == "utf8") { w.Write((byte)1); w.Write((byte)0xff); }
            else w.Write(fault == "marker" ? new string('m',65) : "");
            w.Write(fault == "skill" ? new string('k',33) : fault == "bytes" ? new string('k',16) : "");
            w.Write(fault == "first" ? double.NegativeInfinity : 1d); w.Write(fault == "last" ? double.NaN : fault == "inherited tag" ? 1d : 2d);
            w.Write(fault == "nan" ? float.NaN : fault == "infinite" ? float.PositiveInfinity : 2f);
            w.Write(fault is "count" or "inherited tag" ? 0 : 1);
        }
        w.Write((byte)(fault == "appliers" ? 1 : 0));
        if (fault == "trailing") w.Write((byte)0);
        return buffer.ToArray();
    }

    [Theory]
    [InlineData("victim")][InlineData("inherited tag")][InlineData("flag")][InlineData("uuid")][InlineData("rows")][InlineData("bytes")]
    [InlineData("duplicate")][InlineData("kind")][InlineData("source")][InlineData("marker")]
    [InlineData("skill")][InlineData("utf8")][InlineData("first")][InlineData("last")]
    [InlineData("count")][InlineData("nan")][InlineData("infinite")][InlineData("death time")]
    [InlineData("position")][InlineData("appliers")][InlineData("trailing")][InlineData("false summary")]
    public void FrozenReaderRejectsTheWholeInvalidValue(string fault)
    {
        var legacy = CreditLedger.Decode(Frozen("valid")).Report(Hit);
        Assert.NotNull(legacy);
        Assert.Equal((0,0f,false),(legacy.VictimLevel,legacy.VictimMaxHealth,legacy.VictimTamed));
        var invalid = CreditLedger.Decode(Frozen(fault));
        Assert.Equal(0,invalid.Read(new()));
        Assert.False(invalid.Victim.IsValid);
        Assert.Null(invalid.Report(Hit));
    }

    [Fact]
    public void MarkerLimitIncludesTheFirstByteOver64()
    {
        Assert.True(new CreditTag(1,Source,new string('m',64)).Fits);
        Assert.False(new CreditTag(1,Source,new string('m',65)).Fits);
        Assert.Equal("a%2Fb/c%25d",new CreditTag(1,new Source("a/b","c%d")).Key);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("tamed")]
    [InlineData("maximum")]
    public void TheFrozenReaderChecksTheVictimFacts(string fault)
    {
        var ledger = new CreditLedger();
        ledger.Freeze(Id, Victim, 5, 0, 10, new Vector3(1, 2, 3), (2, 100f, true));
        byte[] bytes = ledger.Encode();
        // Version, kill ID, victim key, prefab, player, time and position take 61 bytes; then level, maximum, tamed.
        if (fault == "tamed") bytes[69] = 2;
        if (fault == "maximum") BitConverter.GetBytes(float.NaN).CopyTo(bytes, 65);
        var read = CreditLedger.Decode(bytes);
        Assert.Equal(fault == "valid", read.DeathId != Guid.Empty);
    }
}

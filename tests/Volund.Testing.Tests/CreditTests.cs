using Volund.Contracts;
using Volund.Control;

namespace Volund.Testing.Tests;

public class CreditTests
{
    private static readonly Source Source = new("mod", "shove");
    private static List<Contribution> Read(HealthKit kit)
    {
        var entries = new List<Contribution>();
        Assert.Equal(kit.ReadContributions(entries), entries.Count);
        return entries;
    }

    [Fact]
    public void TaggedHitCarriesSkillAndCreditThroughBothStagesAndFreezesActualLoss()
    {
        var kit = new HealthKit(12) { Victim = new ObjectKey(42, 7), VictimPlayerId = 33, Prefab = 123,
            Position = new System.Numerics.Vector3(1, 2, 3), WorldTime = 21 };
        var stages = new List<(string Skill,long Player,object Attacker)>();
        var attacker = new object();
        foreach (var stage in new[] { DamageStage.Final, DamageStage.BeforeResistance })
            kit.Intercept(Source, stage, (cause, _) =>
            {
                stages.Add((cause.Skill, cause.CreditPlayerId, cause.Attacker));
                return DamageChange.Keep;
            });
        var body = new ObjectKey(90, 91);
        Assert.True(kit.RecordContribution(new CreditTag(10, Source, "push"), body));
        kit.WorldTime = 22;
        kit.HitWithCredit("Fall", 4, new CreditTag(10, Source, "a"), attacker: attacker, contributor: body, skill: "Clubs");
        kit.WorldTime = 23;
        kit.HitWithCredit("Fall", 200, new CreditTag(10, Source, "b"), attacker: attacker, contributor: body, skill: "Clubs");
        Assert.Equal(4, stages.Count);
        Assert.All(stages, entry => Assert.Equal(("Clubs", 10L, attacker), entry));
        var report = kit.Kill;
        Assert.NotEqual(Guid.Empty, report.KillId);
        Assert.Equal(report.Lethal.HitId, report.KillId);
        Assert.Equal(kit.Victim, report.Victim);
        Assert.Equal((33L, 123, 23d, kit.Position), (report.VictimPlayerId, report.VictimPrefab, report.At, report.Position));
        Assert.Collection(report.Contributions, e => Assert.Equal((ContributionKind.Displacement, 0f, 21d), (e.Kind,e.Damage,e.FirstAt)),
            e => Assert.Equal((ContributionKind.Fall, 12f, 2, 22d, 23d, body, "b", "mod/shove"), (e.Kind,e.Damage,e.Count,e.FirstAt,e.LastAt,e.Contributor,e.Marker,e.SourceKey)));
        Assert.False(kit.RecordContribution(new CreditTag(10, Source)));
        kit.Advance(1);
        kit.TransferToNewOwner();
        Assert.Null(kit.Kill); // The frozen report is owner memory until copied to a corpse.
        var restored = CreditLedger.Decode(CreditLedger.EncodeFrozen(report)).Report(report.Lethal);
        Assert.Equal(report.KillId,restored.KillId);
        Assert.Equal(report.Contributions.ToArray(),restored.Contributions.ToArray());
    }

    [Fact]
    public void EntryLimitAndByteLimitEvictOldestIncludingWithClockCorrections()
    {
        var kit = new HealthKit();
        for (uint i = 0; i < 17; i++)
        {
            kit.WorldTime = i == 3 ? -1 : i;
            kit.RecordContribution(new CreditTag(i, Source));
        }
        var entries = Read(kit);
        Assert.Equal(16, entries.Count);
        Assert.DoesNotContain(entries, e => e.PlayerId == 0);
        var ledger = new CreditLedger();
        for (int i = 0; i < 5; i++)
            ledger.Add(i, default, ContributionKind.Hit, new string('s',64), new string('m',64), new string('k',32), i, 1);
        var bytes = ledger.Encode();
        var restored = new List<Contribution>();
        Assert.Equal(4, CreditLedger.Decode(bytes).Read(restored));
        Assert.Equal(new long[] {1,2,3,4}, restored.Select(e => e.PlayerId));
        Assert.Equal(1 + 1 + 4 * 208 + 1, bytes.Length);
        Assert.True(bytes.Length <= CreditLedger.MaxBytes);
        foreach (int cut in new[] { 0, 3, bytes.Length - 1 })
            Assert.Equal(0, CreditLedger.Decode(bytes[..cut]).Read(new()));
    }

    [Fact]
    public void LimitsUseUtf8AndTheFullUnambiguousSourceKey()
    {
        var kit = new HealthKit();
        var valid = new Source("g", new string('a', 62));
        Assert.True(kit.RecordContribution(new CreditTag(7, valid, new string('é',32))));
        Assert.False(kit.RecordContribution(new CreditTag(7, valid, new string('é',33))));
        Assert.False(kit.RecordContribution(new CreditTag(7, new Source("g",new string('a',63)))));
        Assert.False(kit.RecordContribution(new CreditTag(7, valid, "\ud800")));
        Assert.NotEqual(new CreditTag(7, new Source("a/b","c")).Key, new CreditTag(7, new Source("a","b/c")).Key);
        Assert.Equal(0, kit.HitWithCredit("Hit", 1, null, skill:new string('x',33)));
        Assert.Equal(100, kit.Health);
    }

    [Theory]
    [InlineData(false,3)]
    [InlineData(true,5)]
    public void SuccessorSeesTheLastWholeSnapshot(bool published, int inherited)
    {
        var kit = new HealthKit();
        kit.ApplyEffect(1, 9, true);
        kit.ApplyEffect(1, 12, true);
        kit.ApplyEffect(1, 13, false);
        kit.HitWithCredit("Poisoned", 3, null, direct:true, statusTick:true, effect:1);
        Assert.Equal(12, Assert.Single(Read(kit)).PlayerId);
        kit.HitWithCredit("Poisoned", 2, null, direct:true, statusTick:true, effect:1);
        if (published) kit.Advance(1.01);
        kit.TransferToNewOwner();
        kit.HitWithCredit("Poisoned", 2, null, direct:true, statusTick:true, effect:1);
        var entries = Read(kit);
        Assert.Equal(new[] {true,false},entries.Select(e => e.SummaryOnly));
        Assert.All(entries,e => Assert.Equal(12,e.PlayerId));
        Assert.Equal(new float[] {inherited,2},entries.Select(e => e.Damage));
    }

    [Fact]
    public void LeastRecentlyRefreshedEffectBecomesAnonymous()
    {
        var kit = new HealthKit();
        for (int i = 1; i <= 16; i++) kit.ApplyEffect(i, i, true);
        kit.ApplyEffect(1, 900, true);
        kit.ApplyEffect(17, 17, true);
        kit.HitWithCredit("Smoke", 2, null, direct:true, statusTick:true, effect:2);
        kit.HitWithCredit("Water", 2, null, statusTick:true, effect:1);
        Assert.Equal(new long[] {0,900}, Read(kit).Select(e => e.PlayerId));
        Assert.All(Read(kit), e => Assert.Equal(ContributionKind.StatusTick, e.Kind));
    }

    [Fact]
    public void DirtyWritesCoalesceWithoutWorldTimeOrAnotherHit()
    {
        var kit = new HealthKit();
        for (int i = 0; i < 100; i++)
        {
            kit.WorldTime--;
            kit.RecordContribution(new CreditTag(1,Source));
            kit.Advance(.0099);
        }
        Assert.InRange(kit.Writes, 1, 5);
        kit.Advance(.21);
        int flushed = kit.Writes;
        kit.Advance(12);
        Assert.Equal(flushed,kit.Writes);
        kit.TransferToNewOwner();
        var row = Assert.Single(Read(kit));
        Assert.Equal(0,row.Count);
        Assert.True(row.SummaryOnly);
    }

    [Theory]
    [InlineData("Impact", false, false)]
    [InlineData("Impact", true, false)]
    [InlineData("Poisoned", true, true)]
    [InlineData("Burning", true, true)]
    [InlineData("Smoke", true, true)]
    [InlineData("Water", false, true)]
    [InlineData("Undefined", false, true)]
    [InlineData("Fall", false, false)]
    [InlineData("EdgeOfWorld", false, false)]
    public void FloorAppliesAfterOtherRulesAndCreditsOnlyHpLost(string kind, bool direct, bool tick)
    {
        var kit = new HealthKit();
        kit.Intercept(Source, DamageStage.Final, (_,_) => DamageChange.Replace(1e10f));
        using var lower = kit.Floor(new Source("a","low"), _ => true, 2);
        using (kit.Floor(Source, subject => ReferenceEquals(subject, kit), 11))
        {
            Assert.Equal(89, kit.Hit(kind, 300, direct:direct, statusTick:tick));
            Assert.Equal(11, kit.Health);
            Assert.Equal(0, kit.Hit(kind, 300, direct:direct, statusTick:tick));
            Assert.Equal(89, Assert.Single(Read(kit)).Damage);
        }
        Assert.Equal(9, kit.Hit(kind, 300, direct:direct, statusTick:tick));
        lower.Dispose();
        Assert.Equal(2, kit.Hit(kind, 300, direct:direct, statusTick:tick));
        Assert.NotNull(kit.Kill);
    }

    [Fact]
    public void NativeAttackerFlagsAndBothRegistrationPathsAgreeWithObservationOff()
    {
        HealthKit Fight(bool observe)
        {
            var kit = new HealthKit { CreditEnabled = observe };
            object local = new(), remote = new();
            kit.AddPlayer(local, "local", true);
            kit.AddPlayer(remote, "remote", false);
            kit.AddPlayer(new object(), "credited-only", false);
            kit.HitWithCredit("PlayerHit", 3, null, attacker:local, attackerPlayerId:7);
            kit.HitWithCredit("PlayerHit", 4, observe ? new CreditTag(77, Source) : null, attacker:remote, attackerPlayerId:9);
            Assert.Equal(93, kit.Health);
            kit.ApplyEffect(77, 9, true);
            kit.HitWithCredit("Poisoned", 100, null, direct:true, statusTick:true, effect:77);
            return kit;
        }
        var on = Fight(true);
        var off = Fight(false);
        Assert.Equal(off.Health, on.Health);
        Assert.Equal(off.AttackerFlags.ToArray(),on.AttackerFlags.ToArray());
        Assert.Equal((1,1),(on.LocalRegistrations,on.RemoteRegistrations));
        Assert.Equal((off.LocalRegistrations,off.RemoteRegistrations),(on.LocalRegistrations,on.RemoteRegistrations));
        Assert.Equal(new long[] {7,77,9},Read(on).Select(e => e.PlayerId));
        Assert.Equal(new[] {"","mod/shove",""}, Read(on).Select(e => e.SourceKey));
        Assert.DoesNotContain("credited-only", on.AttackerFlags);
        Assert.Empty(Read(off));
    }

    [Fact]
    public void NestedFloorSelectionUsesTheLastAnswerAndProtectsOnlyAnUnknownSubjectConservatively()
    {
        var guard = new CallbackGuard(_ => { });
        var floors = new HealthFloors(guard, _ => { });
        object selected = new(), other = new(), unknown = new();
        int calls = 0;
        var first = floors.Add(Source, subject => { calls++; return subject == selected; }, 8);
        Assert.Equal(8, floors.Minimum(selected, _ => true));
        Assert.Equal(0, floors.Minimum(other, _ => true));
        using var second = floors.Add(new Source("b", "other"), s => s == other, 11);
        var nested = new ConsumerFunc<bool>(() =>
        {
            Assert.Equal(8, floors.Minimum(selected, _ => true));
            Assert.Equal(0, floors.Minimum(other, _ => true));
            Assert.Equal(11, floors.Minimum(unknown, _ => true));
            return true;
        });
        Assert.True(nested.Call(guard, _ => true, selected, out bool completed, out string error));
        Assert.Null(error);
        Assert.True(completed);
        Assert.Equal(2, calls);
        Assert.Equal(11, floors.Minimum(other, _ => true));
        Assert.Equal(11, floors.Minimum(other, _ => true));
        Assert.Equal(3, calls);
        first.Dispose();
        Assert.Equal(0, floors.Minimum(selected, _ => true));
    }

    [Fact]
    public void FullTablesRoundTripInOnePublicationAtTheirExactByteLimit()
    {
        var ledger = new CreditLedger();
        for (int i = 1; i <= 16; i++)
        {
            ledger.Add(i, default, ContributionKind.Hit, "", "", new string('x', i == 16 ? 30 : 15), i, 1);
            ledger.AppliedEffect(i, 100 + i, i);
        }
        var bytes = ledger.Encode();
        Assert.Equal(1346, bytes.Length);
        var restored = CreditLedger.Decode(bytes);
        Assert.Equal(16, restored.Read(new()));
        for (int i = 1; i <= 16; i++) Assert.Equal(100 + i, restored.Applier(i));
        Assert.Equal(bytes, restored.Encode());

        var death = Guid.NewGuid();
        restored.Freeze(death, new ObjectKey(10, 4), 100, 0, 55, default);
        Assert.Equal(1086, restored.Encode().Length);
        Assert.Equal(death, CreditLedger.Decode(restored.Encode()).DeathId);
        restored.Add(42, default, ContributionKind.Hit, "", "", "", 57, 1);
        Assert.Equal(16, restored.Read(new()));
    }

    [Fact]
    public void IdenticalApplierDoesNotDirtyTheSnapshot()
    {
        var ledger = new CreditLedger();
        ledger.AppliedEffect(5, 77, 3);
        ledger.Published(0);
        ledger.AppliedEffect(5, 77, 3);
        Assert.False(ledger.Due(1));
        ledger.AppliedEffect(5, 0, 4);
        Assert.True(ledger.Due(1));
        Assert.Equal(0, ledger.Applier(5));
    }
}

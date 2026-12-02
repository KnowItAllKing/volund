using System.Numerics;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing.Tests;

public class CreditReplicaTests
{
    private static readonly Source Source = new("test","replica");
    private static readonly CreditTag Tag = new(17,Source,"private");
    private const string Summary = CreditSummary.Key;

    [Fact]
    public void NewerDataRemovesOnlyTheVolundSummaryWhenAReplicaReturnsToRange()
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        var reader = kit.Clients[1];
        var body = kit.Spawn("victim", default, owner);
        Assert.True(kit.RunUntilServerHas(body));
        var hp = body.Loaded(owner).Health;
        hp.HitWithCredit("Hit", 4, Tag);
        kit.SetData(body,owner,"other",new byte[] { 42 });
        Assert.Null(body.DataSeenBy(kit.Server,Summary));
        Assert.Null(body.DataSeenBy(reader,Summary));
        Assert.True(kit.RunUntil(() => body.DataSeenBy(reader,"other") != null, 3));
        var original = body.DataSeenBy(owner,Summary);
        Assert.Equal(original,body.DataSeenBy(reader,Summary));
        reader.ReferencePosition = new Vector3(1024,0,0);
        kit.RemoveData(body,owner,"other");
        hp.Hit("Fall",200);
        Assert.Null(body.DataSeenBy(owner,Summary));
        Assert.True(kit.RunUntil(() => body.DataSeenBy(kit.Server,"volund.health.death.v1") != null, 3));
        Assert.Null(body.DataSeenBy(kit.Server,Summary));
        Assert.Equal(original,body.DataSeenBy(reader,Summary));
        Assert.Null(body.DataSeenBy(reader,"volund.health.death.v1"));
        reader.ReferencePosition = default;
        Assert.True(kit.RunUntil(() => body.DataSeenBy(reader,"volund.health.death.v1") != null, 3));
        Assert.Null(body.DataSeenBy(reader,Summary));
        Assert.Equal(new byte[] { 42 },body.DataSeenBy(reader,"other"));
    }

    [Theory]
    [InlineData("pending",10)]
    [InlineData("in flight",10)]
    [InlineData("received",23)]
    public void SuccessorInheritsExactlyItsLastCompleteValue(string state, float expected)
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        var next = kit.Clients[1];
        var body = kit.Spawn("victim", default, owner);
        Assert.True(kit.RunUntilServerHas(body));
        var hp = body.Loaded(owner).Health;
        hp.HitWithCredit("Hit", 10.25f, Tag);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(next,Summary) != null, 2));
        var original = body.DataSeenBy(next,Summary);
        if (state == "in flight") kit.Link(kit.Server,next).Hold();
        hp.HitWithCredit("Hit",13,Tag);
        if (state == "pending") Assert.Equal(original,body.DataSeenBy(owner,Summary));
        else
        {
            var receiver = state == "received" ? next : kit.Server;
            Assert.True(kit.RunUntil(() => !original.SequenceEqual(body.DataSeenBy(receiver,Summary)), 3));
        }
        var last = body.DataSeenBy(next,Summary);
        if (state != "received") kit.Disconnect(owner);
        kit.Handoff(body,next);
        kit.Load(next,body);
        Assert.Equal(last,body.DataSeenBy(next,Summary));
        var rows = new List<Contribution>();
        var successor = body.Loaded(next).Health;
        Assert.Equal(1,successor.ReadContributions(rows));
        var inherited = Assert.Single(rows);
        Assert.Equal(expected,inherited.Damage);
        Assert.Equal(Tag.PlayerId,inherited.PlayerId);
        Assert.True(inherited.SummaryOnly);
        Assert.Empty(inherited.Marker);
        Assert.Equal(0,inherited.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormerOwnerSweepsOnlySummariesReceivedFromTheSuccessor(bool receivedUpdate)
    {
        var kit = new NetKit(2);
        var former = kit.Clients[0];
        var successor = kit.Clients[1];
        var body = kit.Spawn("victim",default,former);
        Assert.True(kit.RunUntilServerHas(body));
        var formerHealth = body.Loaded(former).Health;
        formerHealth.HitWithCredit("Hit",4,Tag);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(successor,Summary) != null,3));
        kit.Handoff(body,successor);
        kit.Load(successor,body);
        Assert.True(kit.RunUntil(() => body.OwnerSeenBy(former) == successor.Peer,3));
        if (receivedUpdate)
        {
            var next = body.Loaded(successor).Health;
            next.HitWithCredit("Hit",2,new CreditTag(18,Source));
            var published = body.DataSeenBy(successor,Summary);
            Assert.True(kit.RunUntil(() => published.SequenceEqual(body.DataSeenBy(former,Summary)),3));
        }

        var last = body.DataSeenBy(former,Summary);
        Assert.NotNull(last);
        kit.Link(kit.Server,former).Hold();
        kit.JumpWorldTime(61);
        kit.Step(.21f);
        Assert.Null(body.DataSeenBy(successor,Summary));
        Assert.Equal(0,formerHealth.ReadContributions(new List<Contribution>()));
        Assert.Equal(receivedUpdate ? null : last,body.DataSeenBy(former,Summary));

        kit.JumpWorldTime(-30);
        kit.Step();
        var rows = new List<Contribution>();
        Assert.Equal(receivedUpdate ? 0 : 1,formerHealth.ReadContributions(rows));
        if (!receivedUpdate) Assert.Equal(Tag.PlayerId,Assert.Single(rows).PlayerId);

        kit.SetData(body,successor,"after-expiry",new byte[] { 1 });
        kit.Link(kit.Server,former).Release();
        Assert.True(kit.RunUntil(() => body.DataSeenBy(former,"after-expiry") != null,3));
        Assert.Null(body.DataSeenBy(former,Summary));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpeningTheInheritedLedgerTransfersExpiryFromReceiverToOwner(bool openLedger)
    {
        var kit = new NetKit(2);
        var first = kit.Clients[0];
        var second = kit.Clients[1];
        var body = kit.Spawn("victim",default,first);
        Assert.True(kit.RunUntilServerHas(body));
        body.Loaded(first).Health.HitWithCredit("Hit",4,Tag);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(second,Summary) != null,3));
        var inherited = body.DataSeenBy(second,Summary);
        kit.Handoff(body,second);
        kit.Load(second,body);
        Assert.True(kit.RunUntil(() => body.OwnerSeenBy(kit.Server) == second.Peer,3));
        var health = body.Loaded(second).Health;
        if (openLedger) Assert.Equal(1,health.ReadContributions(new List<Contribution>()));

        kit.Handoff(body,first,kit.Server);
        Assert.True(kit.RunUntil(() => body.OwnerSeenBy(second) == first.Peer,3));
        kit.Link(kit.Server,second).Hold();
        kit.JumpWorldTime(61);
        kit.Step(.21f);
        Assert.Equal(0,health.ReadContributions(new List<Contribution>()));
        Assert.Equal(openLedger ? inherited : null,body.DataSeenBy(second,Summary));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAServerWithVolundExcludesLiveSummariesFromSaves(bool installed)
    {
        var kit = new NetKit(1,options:new NetKitOptions { ServerVersion = installed ? PeerProtocol.Version : 0 });
        var owner = kit.Clients[0];
        var body = kit.Spawn("victim", default, owner);
        Assert.True(kit.RunUntilServerHas(body));
        body.Loaded(owner).Health.HitWithCredit("Hit",5,Tag);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(kit.Server,Summary) != null, 2));
        byte[] sent = body.DataSeenBy(kit.Server,Summary);
        kit.RestartServer();
        if (installed) Assert.Null(body.DataSeenBy(kit.Server,Summary));
        else Assert.Equal(sent,body.DataSeenBy(kit.Server,Summary));
        kit.JumpWorldTime(61);
        Assert.True(kit.RunUntil(() => body.PositionSeenBy(owner).HasValue, 3));
        Assert.Null(body.DataSeenBy(owner,Summary));
        if (!installed) Assert.Equal(sent,body.DataSeenBy(kit.Server,Summary));
    }

    [Fact]
    public void ALoadedCorpseBecomesReadableOnEachReplicasOwnDataArrival()
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        var reader = kit.Clients[1];
        var body = kit.Spawn("victim",default,owner);
        Assert.True(kit.RunUntilServerHas(body));
        var corpse = kit.Spawn("corpse",default,owner);
        Assert.True(kit.RunUntilServerHas(corpse));
        Assert.True(kit.RunUntil(() => corpse.PositionSeenBy(reader).HasValue, 3));
        kit.Load(reader,corpse);
        var copy = corpse.Loaded(reader).Health;
        var hp = body.Loaded(owner).Health;
        hp.HitWithCredit("Hit",100,Tag);
        var id = hp.Kill.KillId;
        kit.Link(kit.Server,reader).Hold();
        kit.CopyKillTo(owner,body,corpse);
        Assert.Equal(id,corpse.Loaded(owner).Health.Kill.KillId);
        Assert.True(kit.RunUntil(() => kit.Server.TryReadKill(corpse.Key,out _),3));
        var rows = new List<Contribution>();
        Assert.Null(copy.Kill);
        Assert.Equal(0,copy.ReadContributions(rows));
        kit.Link(kit.Server,reader).Release();
        Assert.True(kit.RunUntil(() => copy.Kill?.KillId == id, 3));
        Assert.Equal(1,copy.ReadContributions(rows));
        Assert.Equal(Tag.Marker,Assert.Single(rows).Marker);
        Assert.False(rows[0].SummaryOnly);
    }

    [Fact]
    public void HeldReplicaExpiresLocallyWhileVanillaServerKeepsTheOmittedField()
    {
        var kit = new NetKit(2,options:new NetKitOptions { ServerVersion = 0 });
        var owner = kit.Clients[0];
        var reader = kit.Clients[1];
        var body = kit.Spawn("victim",default,owner);
        Assert.True(kit.RunUntilServerHas(body));
        var hp = body.Loaded(owner).Health;
        hp.HitWithCredit("Hit",7,Tag);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(reader,Summary) != null, 3));
        kit.Link(kit.Server,reader).Hold();
        hp.Hit("Fall",200);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(kit.Server,"volund.health.death.v1") != null, 3));
        Assert.NotNull(body.DataSeenBy(kit.Server,Summary));
        Assert.NotNull(body.DataSeenBy(reader,Summary));
        kit.JumpWorldTime(61);
        kit.Step(.21f);
        Assert.Null(body.DataSeenBy(reader,Summary));
        Assert.Null(body.DataSeenBy(reader,"volund.health.death.v1"));
        kit.Link(kit.Server,reader).Release();
        Assert.True(kit.RunUntil(() => body.DataSeenBy(reader,"volund.health.death.v1") != null, 3));
        Assert.Null(body.DataSeenBy(reader,Summary));
        Assert.NotNull(body.DataSeenBy(kit.Server,Summary));
    }

    [Fact]
    public void UnloadedOwnerPublishesPendingRepeatAndLaterRemovesTheExpiredField()
    {
        var kit = new NetKit(1);
        var owner = kit.Clients[0];
        var body = kit.Spawn("victim", default, owner);
        Assert.True(kit.RunUntilServerHas(body));
        var hp = body.Loaded(owner).Health;
        hp.HitWithCredit("Hit",4,Tag);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(kit.Server,Summary) != null, 2));
        var first = body.DataSeenBy(kit.Server,Summary);
        hp.HitWithCredit("Hit",2.5f,Tag);
        kit.Unload(owner,body);
        Assert.True(kit.RunUntil(() => !first.SequenceEqual(body.DataSeenBy(kit.Server,Summary)), 3));
        var rows = new List<Contribution>();
        Assert.Equal(1,kit.Server.ReadContributions(body.Key,rows));
        Assert.Equal(7,Assert.Single(rows).Damage);
        kit.JumpWorldTime(61);
        Assert.True(kit.RunUntil(() => body.DataSeenBy(owner,Summary) == null && body.DataSeenBy(kit.Server,Summary) == null, 2));
        Assert.Null(body.Loaded(owner));
        kit.Load(owner,body);
        rows.Clear();
        body.Loaded(owner).Health.ReadContributions(rows);
        var exact = Assert.Single(rows);
        Assert.False(exact.SummaryOnly);
        Assert.Equal(6.5f,exact.Damage);
        Assert.Equal(Tag.Marker,exact.Marker);
    }
}

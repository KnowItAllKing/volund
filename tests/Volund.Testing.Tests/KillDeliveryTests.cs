using System.Numerics;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing.Tests;

public class KillDeliveryTests
{
    private static readonly Source Source = new("fixture", "credit");
    private static NetKit World(int clients)
    {
        var k = new NetKit(clients, seed:71);
        for (int i = 0; i < 12; i++) k.Step();
        return k;
    }
    private static KillReport Kill(NetKit k, KitMachine owner, params long[] players)
    {
        var victim = k.Spawn("victim", Vector3.One, owner);
        if (owner != k.Server && !k.Link(owner, k.Server).Held) Assert.True(k.RunUntilServerHas(victim));
        var hp = victim.Loaded(owner).Health;
        for (int i = 0; i < players.Length; i++)
            hp.RecordContribution(new CreditTag(players[i], Source), new ObjectKey(1,(uint)(i + 1)));
        hp.Hit("Fall", 120);
        return hp.Kill;
    }

    [Theory]
    [InlineData(false, 312.5f, 312.5f)]
    [InlineData(true, 312.5f, 312.5f)]
    [InlineData(false, float.NaN, 0f)]
    [InlineData(false, float.PositiveInfinity, 0f)]
    [InlineData(true, float.NegativeInfinity, 0f)]
    public void VictimFactsFreezeAtDeathAndReachTheCorpseServerAndContributor(bool serverOwned, float maximum, float expectedMaximum)
    {
        var kit = World(1);
        var contributor = kit.Clients[0];
        var owner = serverOwned ? kit.Server : contributor;
        var victim = kit.Spawn("victim", Vector3.One, owner);
        var corpse = kit.Spawn("corpse", Vector3.One, owner);
        kit.Load(owner, victim);
        var health = victim.Loaded(owner).Health;
        var reported = new List<KillReport>();
        var credited = new List<KillReport>();
        kit.Server.Kills.Reported += reported.Add;
        contributor.Kills.Credited += credited.Add;
        health.HitWithCredit("Hit", 10, new CreditTag(contributor.ReportedPlayerId, Source));
        health.VictimLevel = 3;
        health.Maximum = maximum;
        health.VictimTamed = !serverOwned;
        health.Hit("Fall", 200);
        var frozen = health.Kill;
        health.VictimLevel = 1;
        health.Maximum = 100;
        health.VictimTamed = serverOwned;

        kit.CopyKillTo(owner, victim, corpse);
        Assert.True(kit.RunUntil(() => credited.Count == 1 && kit.Server.TryReadKill(corpse.Key, out _), 3));
        Assert.True(kit.Server.TryReadKill(corpse.Key, out var stored));
        foreach (var report in new[] { frozen, health.Kill, stored, Assert.Single(reported), Assert.Single(credited) })
        {
            Assert.Equal(frozen.KillId, report.KillId);
            Assert.Equal((3, expectedMaximum, !serverOwned), (report.VictimLevel, report.VictimMaxHealth, report.VictimTamed));
        }
    }

    [Fact]
    public void DelayedDuplicateAndReorderedReportsReachDistinctContributorsOnce()
    {
        var k = World(3);
        var owner = k.Clients[0]; var helper = k.Clients[1]; var spectator = k.Clients[2];
        // Count no identity republication: the server sends a changed identity at most once a second.
        Assert.True(k.RunUntilServerHasCharacters());
        k.RunUntil(() => false, 1.1f);
        k.Link(owner, k.Server).Duplicate = 1;
        k.Link(owner, k.Server).Reorder = .15;
        foreach (var c in k.Clients) { k.Link(k.Server,c).Duplicate = 1; k.Link(k.Server,c).Reorder = .15; }
        var reported = new List<KillReport>(); var local = new List<Guid>(); var remote = new List<Guid>();
        int leaks = 0;
        k.Server.Kills.Reported += reported.Add;
        owner.Kills.Credited += r => local.Add(r.KillId);
        helper.Kills.Credited += r => remote.Add(r.KillId);
        spectator.Kills.Credited += _ => leaks++;
        owner.Kills.Reported += _ => leaks++;
        int before = k.Trace.Count;
        var first = Kill(k, owner, owner.ReportedPlayerId, helper.ReportedPlayerId, helper.ReportedPlayerId);
        var second = Kill(k, owner, helper.ReportedPlayerId);
        Assert.True(k.RunUntil(() => remote.Count == 2, 2));
        k.Step(1);
        Assert.Equal(new[] {first.KillId,second.KillId}.Order(), reported.Select(r => r.KillId).Order());
        Assert.All(reported, r => Assert.Equal(k.Server.Protocol.Connection(owner.Peer), r.ReportingConnection));
        Assert.Equal(new[] {first.KillId}, local);
        Assert.Equal(new[] {first.KillId,second.KillId}.Order(), remote.Order());
        Assert.Equal(0, leaks);
        // Count submissions before the link duplicates packets or either recipient deduplicates.
        var sends = k.Trace.Skip(before).Where(t => t.Kind == "send").ToArray();
        Assert.Equal(2,sends.Count(t => t.From == owner.Peer && t.To == k.Server.Peer));
        Assert.Equal(1,sends.Count(t => t.From == k.Server.Peer && t.To == owner.Peer));
        Assert.Equal(2,sends.Count(t => t.From == k.Server.Peer && t.To == helper.Peer));
        Assert.Equal(5,sends.Length);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public void ResolveTheContributorsCurrentConnectionWhenTheReportArrives(bool relog, bool reusePeer)
    {
        var k = World(2); var owner = k.Clients[0]; var contributor = k.Clients[1];
        k.Link(owner,k.Server).Hold();
        var old = k.Server.Protocol.Connection(contributor.Peer);
        int reports = 0, notices = 0;
        k.Server.Kills.Reported += _ => reports++;
        contributor.Kills.Credited += _ => notices++;
        Kill(k,owner,contributor.ReportedPlayerId);
        k.Step();
        if (!relog) k.Disconnect(contributor);
        else if (reusePeer) k.Relog(contributor, old.Peer);
        else k.Relog(contributor);
        for (int i = 0; i < 8; i++) k.Step();
        Assert.False(k.Server.Protocol.IsCurrent(old));
        k.Link(owner,k.Server).Release();
        for (int i = 0; i < 12; i++) k.Step();
        Assert.Equal(1,reports);
        Assert.Equal(relog ? 1 : 0,notices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OwnerDepartureDiscardsUnsentOrInFlightReports(bool inFlight)
    {
        var k = World(2); var owner = k.Clients[0]; int reports = 0;
        k.Server.Kills.Reported += _ => reports++;
        k.Link(owner,k.Server).Hold();
        Kill(k,owner,k.Clients[1].ReportedPlayerId);
        if (inFlight) k.Step();
        k.Relog(owner);
        k.Link(owner,k.Server).Release();
        for (int i = 0; i < 12; i++) k.Step();
        Assert.Equal(0,reports);
    }

    [Fact]
    public void ServerDedupExpiresEvenWhileIdleAndClientHasItsOwnWindow()
    {
        var k = World(0);
        var events = new List<Guid>(); int credits = 0;
        k.Server.Kills.Reported += r => events.Add(r.KillId);
        k.Server.Kills.Credited += _ => credits++;
        var report = Kill(k,k.Server,k.Server.ReportedPlayerId);
        for (int i = 0; i < 4; i++) k.Step();
        // Replay through the same supported protocol registration, independent of the owner's submit guard.
        var wire = KillWire.Encode(report);
        k.Server.Kills.Delivery.Submission.ToServer(wire);
        k.Step(1799);
        Assert.Single(events);
        Assert.Equal(1,k.Server.Kills.Delivery.Reports.Count);
        k.Step(2);
        Assert.Equal(0,k.Server.Kills.Delivery.Reports.Count);
        k.Server.Kills.Delivery.Submission.ToServer(wire);
        for (int i = 0; i < 3; i++) k.Step();
        Assert.Equal(new[] { report.KillId, report.KillId },events);
        Assert.Equal(1,credits);
    }

    [Fact]
    public void ServerHistoryAtSustainedCapacityExpiresByAgeAndReleasesItsStorage()
    {
        var window = new KillDelivery.ReportWindow();
        var oldest = Guid.NewGuid();
        var newest = Guid.NewGuid();
        for (int second = 0; second < 1800; second++)
        {
            Assert.True(window.Admit(second == 0 ? oldest : second == 1799 ? newest : Guid.NewGuid(), second));
            for (int i = 1; i < 64; i++) Assert.True(window.Admit(Guid.NewGuid(), second));
            Assert.False(window.Admit(Guid.NewGuid(), second + .999));
        }
        Assert.Equal(115200,window.Count);
        Assert.True(window.Capacity >= 115200);
        Assert.True(window.Admit(oldest,1800));
        Assert.False(window.Admit(newest,1800));
        Assert.Equal(115200 - 64 + 1,window.Count);
        window.Expire(2700);
        Assert.InRange(window.Capacity,window.Count,115199);
        window.Expire(3600);
        Assert.Equal(0,window.Count);
        Assert.InRange(window.Capacity,0,3);
    }

    private static KillReport Report(Guid id) => new(new ObjectKey(1,2),0,0,0,default,
        new LethalHit(id,"Fall","",0,""),Array.Empty<Contribution>());

    [Fact]
    public void HandoffPreservesInheritedAndLocalRowsAcrossCorpseAndBothDeliveryEvents()
    {
        var k = World(2);
        var first = k.Clients[0];
        var next = k.Clients[1];
        var tag = new CreditTag(first.ReportedPlayerId,Source,"sword strike");
        var target = k.Spawn("victim",Vector3.One,first);
        Assert.True(k.RunUntilServerHas(target));
        var previous = target.Loaded(first).Health;
        previous.HitWithCredit("PlayerHit",12.25f,tag,skill:"Swords");
        k.Unload(first,target);
        k.Load(first,target);
        var rows = new List<Contribution>();
        target.Loaded(first).Health.ReadContributions(rows);
        Assert.Equal(("sword strike",12.25f,false),(rows[0].Marker,rows[0].Damage,rows[0].SummaryOnly));
        Assert.True(k.RunUntil(() => target.PositionSeenBy(next).HasValue && target.DataSeenBy(next,CreditSummary.Key) != null,2));
        k.Handoff(target,next);
        k.Load(next,target);
        var current = target.Loaded(next).Health;
        var reports = new List<KillReport>();
        var notices = new List<KillReport>();
        k.Server.Kills.Reported += reports.Add;
        first.Kills.Credited += notices.Add;
        k.Link(next,k.Server).Duplicate = 1;
        k.Link(k.Server,first).Duplicate = 1;
        current.HitWithCredit("PlayerHit",100,new CreditTag(first.ReportedPlayerId,Source,"lethal hit"),skill:"Clubs");
        var frozen = current.Kill;
        var corpse = k.Spawn("corpse",default,next);
        Assert.True(k.RunUntilServerHas(corpse));
        k.CopyKillTo(next,target,corpse);
        Assert.True(k.RunUntil(() => k.Server.TryReadKill(corpse.Key,out _),2));
        Assert.True(k.Server.TryReadKill(corpse.Key,out var saved));
        Assert.True(k.RunUntil(() => notices.Count != 0,3));
        k.Step(1);
        foreach (var r in new[] {frozen,saved,Assert.Single(reports),Assert.Single(notices)})
        {
            Assert.Equal(frozen.KillId,r.KillId);
            Assert.Equal(target.Key,r.Victim);
            Assert.Collection(r.Contributions,
                old => Assert.Equal((first.ReportedPlayerId,true,0,12f,"",""),(old.PlayerId,old.SummaryOnly,old.Count,old.Damage,old.Marker,old.Skill)),
                last => Assert.Equal((first.ReportedPlayerId,false,1,87.75f,"lethal hit","Clubs"),(last.PlayerId,last.SummaryOnly,last.Count,last.Damage,last.Marker,last.Skill)));
        }
    }

    [Fact]
    public void ServerReadsPublishedDataWithoutLoadingTheBodyAndReceivesClaimsAfterRemoval()
    {
        var k = World(1); var owner = k.Clients[0];
        var persistent = k.Spawn("persistent",Vector3.One,owner);
        Assert.True(k.RunUntilServerHas(persistent));
        var hp = persistent.Loaded(owner).Health;
        hp.RecordContribution(new CreditTag(5,Source));
        var live = new List<Contribution>();
        Assert.Equal(0,k.Server.ReadContributions(persistent.Key,live));
        Assert.True(k.RunUntil(() => persistent.DataSeenBy(k.Server,CreditSummary.Key) != null,2));
        Assert.Equal(1,k.Server.ReadContributions(persistent.Key,live));
        Assert.True(live[0].SummaryOnly);
        hp.Hit("Fall",120);
        var original = hp.Kill;
        Assert.False(k.Server.TryReadKill(persistent.Key,out _));
        var corpse = k.Spawn("corpse",Vector3.One,owner);
        Assert.True(k.RunUntilServerHas(corpse));
        k.CopyKillTo(owner,persistent,corpse);
        k.Unload(owner,corpse);
        k.Step(.21f);
        k.Unload(owner,persistent);
        Assert.Null(persistent.Loaded(k.Server));
        Assert.True(k.RunUntil(() => k.Server.TryReadKill(corpse.Key,out _),2));
        Assert.True(k.Server.TryReadKill(corpse.Key,out var received));
        Assert.Equal(original.KillId,received.KillId);
        var entries = new List<Contribution>();
        Assert.Equal(2,k.Server.ReadContributions(corpse.Key,entries));
        Assert.Equal(original.Contributions.ToArray(),entries.ToArray());
        Assert.False(owner.TryReadKill(persistent.Key,out _));

        var transient = k.Spawn("transient",default,owner,persistent:false);
        Assert.True(k.RunUntilServerHas(transient));
        var results = new List<Guid>();
        k.Server.Kills.Reported += report => results.Add(report.KillId);
        var other = transient.Loaded(owner).Health;
        other.Hit("Fall",120);
        k.Unload(owner,transient);
        Assert.False(k.Server.TryReadKill(transient.Key,out _));
        Assert.True(k.RunUntil(() => results.Contains(other.Kill.KillId),2));
    }

    [Fact]
    public void RestartClearsServerAndClientKillHistory()
    {
        var k = World(1); var contributor = k.Clients[0];
        var credits = new List<Guid>();
        contributor.Kills.Credited += r => credits.Add(r.KillId);
        var report = Kill(k,contributor,contributor.ReportedPlayerId);
        Assert.True(k.RunUntil(() => credits.Count > 0,2));
        var old = k.Server.Kills.Delivery;
        k.RestartServer();
        Assert.Equal(0,old.Reports.Count);
        for (int i = 0; i < 12; i++) k.Step();
        var reports = new List<Guid>();
        k.Server.Kills.Reported += r => reports.Add(r.KillId);
        contributor.Kills.Delivery.Submission.ToServer(KillWire.Encode(report));
        Assert.True(k.RunUntil(() => credits.Count == 2,2));
        Assert.Equal(new[] {report.KillId},reports);
        Assert.All(credits,id => Assert.Equal(report.KillId,id));
    }

    // Notices go to the connection whose character carries the contributor's player ID. A contributor whose character
    // has not reached the server (dead, respawning) is player 0 then: the server holds the notice and sends it once the
    // new character arrives (KillNoticeHoldTests covers the hold).
    [Fact]
    public void AContributorWithoutACharacterGetsTheNoticeOnceItReturns()
    {
        var k = World(2); var owner = k.Clients[0]; var helper = k.Clients[1];
        Assert.True(k.RunUntilServerHasCharacters());
        int notices = 0, reports = 0;
        helper.Kills.Credited += _ => notices++;
        k.Server.Kills.Reported += _ => reports++;
        k.CharacterDelay = double.PositiveInfinity;
        k.Respawn(helper);
        Kill(k, owner, helper.ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 1, 2));
        k.CharacterDelay = .1;
        k.Respawn(helper);
        Assert.True(k.RunUntilServerHasCharacter(helper));
        k.RunUntil(() => false, 6);
        Assert.Equal(1, notices);
        Kill(k, owner, helper.ReportedPlayerId);
        Assert.True(k.RunUntil(() => notices == 2, 2));
    }

    [Fact]
    public void AnAmbiguousPlayerIdentityReceivesNoNotice()
    {
        var k = World(3); var owner = k.Clients[0];
        k.Clients[2].ReportedPlayerId = k.Clients[1].ReportedPlayerId;
        Assert.True(k.RunUntilServerHasCharacter(k.Clients[2]));
        int notices = 0, reports = 0;
        foreach (var c in k.Clients) c.Kills.Credited += _ => notices++;
        k.Server.Kills.Reported += _ => reports++;
        Kill(k,owner,k.Clients[1].ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 1,2));
        for (int i = 0; i < 10; i++) k.Step();
        Assert.Equal(0,notices);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public void ADeferredNoticeStaysBoundToTheOriginalConnectionAndPlayer(bool replace, bool changePlayer)
    {
        var k = World(2); var owner = k.Clients[0]; var helper = k.Clients[1];
        var link = k.Link(k.Server,helper);
        link.QueuedBytes = 8192;
        int notices = 0, reports = 0;
        helper.Kills.Credited += _ => notices++;
        k.Server.Kills.Reported += _ => reports++;
        Kill(k,owner,helper.ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 1,2));
        Assert.Equal(0,notices);
        if (replace)
        {
            var old = k.Server.Protocol.Connection(helper.Peer);
            k.Relog(helper,helper.Peer);
            for (int i = 0; i < 10; i++) k.StepTransport();
            var current = k.Server.Protocol.Connection(helper.Peer);
            Assert.True(k.Server.Protocol.IsCurrent(current));
            Assert.Equal(old.Peer,current.Peer);
            Assert.NotEqual(old,current);
        }
        if (changePlayer) helper.ReportedPlayerId++;
        link.QueuedBytes = 0;
        for (int i = 0; i < 12; i++) k.Step();
        Assert.Equal(replace || changePlayer ? 0 : 1,notices);
    }

    [Fact]
    public void ContributorKeepsExactlyTheLast2048DistinctIds()
    {
        var k = World(0); var host = k.Server;
        var notices = new List<Guid>();
        host.Kills.Credited += r => notices.Add(r.KillId);
        var ledger = new CreditLedger();
        ledger.Add(host.ReportedPlayerId,default,ContributionKind.Hit,"","","",0,1);
        var entry = new List<Contribution>();
        ledger.Read(entry);
        void Send(Guid id)
        {
            var report = new KillReport(new ObjectKey(1,2),0,0,0,default,
                new LethalHit(id,"Fall","",0,""),entry.ToArray());
            Assert.Equal(SendResult.Queued,host.Kills.Delivery.Submission.ToServer(KillWire.Encode(report)));
        }
        var oldest = Guid.NewGuid();
        for (int i = 0; i < 2048; i++)
        {
            Send(i == 0 ? oldest : Guid.NewGuid());
            if ((i + 1) % 20 == 0) { k.Step(1); k.Step(); }
        }
        k.Step(1); k.Step();
        Assert.Equal(2048,notices.Count);
        k.Step(1801);
        Send(oldest);
        k.Step(); k.Step();
        Assert.Equal(2048,notices.Count);
        Send(Guid.NewGuid());
        k.Step(); k.Step();
        k.Step(1801);
        Send(oldest);
        k.Step(); k.Step();
        Assert.Equal(2050,notices.Count);
        Assert.Equal(oldest,notices[^1]);
    }

    [Fact]
    public void ServerAppliesThePerConnectionRateAndSharesTheGlobalBudget()
    {
        var k = World(4);
        var reported = new List<PeerConnection>();
        k.Server.Kills.Reported += r => reported.Add(r.ReportingConnection);
        foreach (var client in k.Clients)
            for (int i = 0; i < 26; i++)
                Assert.Equal(SendResult.Sent,client.Kills.Delivery.Submission.ToServer(KillWire.Encode(Report(Guid.NewGuid()))));
        for (int i = 0; i < 12; i++) k.Step();
        Assert.Equal(64,reported.Count);
        Assert.All(reported.GroupBy(c => c),group => Assert.InRange(group.Count(),1,20));
        Assert.Equal(4,reported.Distinct().Count());
        k.Step(1);
        var first = k.Clients[0];
        for (int i = 0; i < 26; i++)
            first.Kills.Delivery.Submission.ToServer(KillWire.Encode(Report(Guid.NewGuid())));
        for (int i = 0; i < 12; i++) k.Step();
        k.Step(1); k.Step();
        Assert.Equal(100,reported.Count);
    }

    [Theory]
    [InlineData(255,true)]
    [InlineData(256,true)]
    [InlineData(257,false)]
    public void BoundedWireOmitsAllOfAnOversizedLethalMarker(int length, bool complete)
    {
        var marker = new string('é',length / 2) + (length % 2 == 0 ? "" : "x");
        var id = Guid.NewGuid();
        var report = new KillReport(new ObjectKey(1,2), 123, 7, 9, new Vector3(3,4,5),
            new LethalHit(id,"Fall","1:2",3,marker), Array.Empty<Contribution>());
        var bytes = KillWire.Encode(report);
        var got = KillWire.Decode(bytes, default);
        Assert.Equal(id,got.KillId);
        Assert.Equal(complete,got.LethalMarkerComplete);
        Assert.Equal(complete ? marker : "",got.Lethal.Marker);
        Assert.Equal(marker,report.Lethal.Marker);
        Assert.True(report.LethalMarkerComplete);
        Assert.Equal((report.Victim,report.VictimPrefab,report.VictimPlayerId,report.Position,report.At),
            (got.Victim,got.VictimPrefab,got.VictimPlayerId,got.Position,got.At));
        for (int i = 0; i < bytes.Length; i++) Assert.Null(KillWire.Decode(bytes[..i],default));
        Assert.Null(KillWire.Decode(bytes.Append((byte)0).ToArray(),default));
    }

    [Fact]
    public void LargestDeliveryRoundTripsEveryFieldAndRejectsAnExtraByte()
    {
        var ledger = new CreditLedger();
        for (int i = 1; i <= 16; i++)
            ledger.Add(i,new ObjectKey(i,4),ContributionKind.Hit,"src","tag",new string('x',i == 16 ? 24 : 9),i,1);
        var id = Guid.NewGuid();
        ledger.Freeze(id,new ObjectKey(20,5),12,42,85,new Vector3(1,2,3),(3,725.5f,true));
        var lethal = new LethalHit(id,new string('k',32),new string('a',32),short.MinValue,new string('é',128));
        var original = ledger.Report(lethal);
        var bytes = KillWire.Encode(original);
        Assert.Equal(1416 + 9,bytes.Length);
        var copy = KillWire.Decode(bytes,default);
        Assert.Equal(original.Contributions.ToArray(),copy.Contributions.ToArray());
        Assert.Equal(lethal,copy.Lethal);
        Assert.Equal((3,725.5f,true),(copy.VictimLevel,copy.VictimMaxHealth,copy.VictimTamed));
        Assert.True(copy.LethalMarkerComplete);
        Assert.Null(KillWire.Decode(bytes.Append((byte)7).ToArray(),default));
        bytes[1] = 0;
        Assert.Null(KillWire.Decode(bytes,default));
    }

    [Fact]
    public void GateChecksOnALocalOwnerStayOutsideTheOrdinaryHealthPipeline()
    {
        var k = World(0); var host = k.Server;
        var body = k.Spawn("victim",default,host);
        var hp = body.Loaded(host).Health;
        var stages = new List<string>();
        using var first = host.Kills.AcceptCredit(new Source("fixture","first",10),r =>
        { stages.Add("first"); return null; });
        using var second = host.Kills.AcceptCredit(new Source("fixture","second",0),r =>
        { stages.Add("second"); return null; });
        hp.Intercept(Source,DamageStage.Final, (_,damage) =>
        { stages.Add("final"); return DamageChange.Replace(damage / 2); });
        var answer = new List<OwnerAnswer>();
        var ticket = host.Kills.RequestHit(body.Key,30,new CreditTag(222,Source),answer.Add);
        Assert.True(ticket.Pending);
        Assert.Empty(answer);
        k.Step();
        Assert.False(ticket.Pending);
        Assert.Equal(OwnerAnswerKind.Admitted,Assert.Single(answer).Kind);
        Assert.Equal(host.Protocol.Connection(host.Peer),answer[0].Connection);
        Assert.Equal(new[] {"first","second","final"},stages);
        Assert.Equal(85,hp.Health);
        Assert.Equal(host.Peer,body.Owner);
    }

    [Fact]
    public void OversizedCreditGetsOneLocalRefusalBeforeOwnerValidation()
    {
        var k = World(2); var owner = k.Clients[0]; var caller = k.Clients[1];
        var body = k.Spawn("victim",default,owner);
        Assert.True(k.RunUntilServerHas(body));
        int gates = 0;
        owner.Kills.AcceptCredit(Source,_ => { gates++; return null; });
        var answers = new List<OwnerAnswer>();
        var ticket = caller.Kills.RequestHit(body.Key,100,new CreditTag(2,Source,new string('é',33)),answers.Add);
        Assert.True(ticket.Pending);
        Assert.Empty(answers);
        k.Step();
        Assert.False(ticket.Pending);
        var answer = Assert.Single(answers);
        Assert.Equal((OwnerAnswerKind.Refused,"CreditTooLarge"),(answer.Kind,answer.Reason));
        Assert.Equal(0,gates);
        Assert.Equal(100,body.Loaded(owner).Health.Health);
    }

    [Fact]
    public void ValidateTheNativeHitLayoutIncludingItsOptionalFields()
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write(0x1ffffu);
        for (int i = 0; i < 12; i++) w.Write(1f);
        w.Write(short.MinValue);
        for (int i = 0; i < 3; i++) w.Write(2f);
        w.Write((byte)15);
        for (int i = 0; i < 6; i++) w.Write(-2f);
        w.Write(731);
        w.Write(-123L); w.Write(42u);
        w.Write((short)2); w.Write(.5f); w.Write((char)ushort.MaxValue); w.Write(50f);
        w.Write((short)4); w.Write((byte)1); w.Write((byte)2);
        w.Write(.5f); w.Write(.1f); w.Write(1f); w.Write((short)2);
        var packet = buffer.ToArray();
        Assert.True(CreditRequests.InspectHit(packet,out var attacker));
        Assert.Equal(new ObjectKey(-123,42),attacker);
        for (int i = 0; i < packet.Length; i++) Assert.False(CreditRequests.InspectHit(packet[..i],out _));
        Assert.False(CreditRequests.InspectHit(packet.Append((byte)0).ToArray(),out _));
        packet[3] = 0x80;
        Assert.False(CreditRequests.InspectHit(packet,out _));
        packet[3] = 0;
        BitConverter.GetBytes(float.NaN).CopyTo(packet,4);
        Assert.False(CreditRequests.InspectHit(packet,out _));
    }

    [Fact]
    public void RequestedHitUsesTheNewOwnerGateAndNormalHealthRulesOnce()
    {
        var k = World(2); var caller = k.Clients[0]; var old = k.Clients[1];
        var victim = k.Spawn("victim", default, old);
        Assert.True(k.RunUntilServerHas(victim));
        int oldCalls = 0;
        var inspected = new List<CreditRequest>();
        var observed = new List<long>();
        old.Kills.AcceptCredit(Source, _ => { oldCalls++; return null; });
        var answers = new List<OwnerAnswer>();
        var tag = new CreditTag(777,Source,"requested");
        Assert.True(k.RunUntil(() => victim.PositionSeenBy(caller).HasValue,2));
        var ticket = caller.Kills.RequestHit(victim.Key,14,tag,answers.Add);
        k.Step(.001f);
        k.OwnerSyncDelay = 0;
        k.Handoff(victim,caller); k.Load(caller,victim);
        var hp = victim.Loaded(caller).Health;
        hp.Intercept(Source, DamageStage.Final,(cause,amount) =>
        { observed.Add(cause.CreditPlayerId); return DamageChange.Replace(amount - 2); });
        caller.Kills.AcceptCredit(Source,r => { inspected.Add(r); return null; });
        Assert.True(k.RunUntil(() => !ticket.Pending,3));
        Assert.Equal(OwnerAnswerKind.Admitted,Assert.Single(answers).Kind);
        Assert.Equal(0,oldCalls);
        Assert.Equal(777,Assert.Single(observed));
        var request = Assert.Single(inspected);
        Assert.Same(victim.Loaded(caller),request.Request.Body);
        Assert.Equal(14f,request.Hit);
        Assert.Equal(caller.ReportedPlayerId,request.Request.From.ReportedPlayerId);
        Assert.Equal(88,hp.Health);
        var entries = new List<Contribution>(); hp.ReadContributions(entries);
        Assert.Equal((777L,12f,"requested"), (entries[0].PlayerId,entries[0].Damage,entries[0].Marker));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NoGateARefusingGateOrALostInstancePreventsDamage(int scenario)
    {
        var k = World(2); var owner = k.Clients[1]; var o = k.Spawn("victim",default,owner);
        Assert.True(k.RunUntilServerHas(o));
        var hp = o.Loaded(owner).Health;
        if (scenario != 0) owner.Kills.AcceptCredit(Source,_ =>
        {
            if (scenario == 2) k.Unload(owner,o);
            return scenario == 1 ? "forbidden" : null;
        });
        var answers = new List<OwnerAnswer>();
        var ticket = k.Clients[0].Kills.RequestHit(o.Key,50,new CreditTag(4,Source),answers.Add);
        Assert.True(k.RunUntil(() => !ticket.Pending,3));
        Assert.Equal(OwnerAnswerKind.Refused,Assert.Single(answers).Kind);
        Assert.Equal(100,hp.Health);
    }
}

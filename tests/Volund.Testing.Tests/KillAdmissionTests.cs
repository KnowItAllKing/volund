using System.Numerics;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing.Tests;

public class KillAdmissionTests
{
    private static NetKit Network(int clients)
    {
        var k=new NetKit(clients,seed:10);
        for (int i=0;i<20;i++) k.Step();
        return k;
    }
    private static KillReport Report(params long[] players)
    {
        var ledger=new CreditLedger();
        foreach (long player in players) ledger.Add(player,default,ContributionKind.Hit,"","","",1,2);
        var id=Guid.NewGuid();
        ledger.Freeze(id,new ObjectKey(1,2),1,0,1,Vector3.One);
        return ledger.Report(new LethalHit(id,"Fall","",0,""));
    }
    private static void Stage(KitMachine receiver,KitMachine from,KillReport report)
    {
        var connection=receiver.Protocol.Connection(from.Peer);
        receiver.Kills.Delivery.Receive(false,new ChannelMessage(connection,receiver==from,KillWire.Encode(report)));
    }

    [Theory]
    [InlineData(true)][InlineData(false)]
    public void ClientRejectsCreditMessagesRelayedFromAnotherClient(bool notice)
    {
        var k=Network(2); var receiver=k.Clients[0]; var sender=k.Clients[1];
        var msg=new ChannelMessage(receiver.Protocol.Connection(sender.Peer),false,KillWire.Encode(Report()));
        Assert.True(receiver.Protocol.IsCurrent(msg.Connection));
        receiver.Kills.Delivery.Receive(notice,msg);
        Assert.Equal(0,receiver.Kills.Delivery.Staged);
    }

    [Fact]
    public void IngressChecksConnectionGenerationAtArrivalAndAgainBeforeDispatch()
    {
        var k=Network(1); var peer=k.Clients[0]; var d=k.Server.Kills.Delivery;
        var msg=new ChannelMessage(k.Server.Protocol.Connection(peer.Peer),false,KillWire.Encode(Report()));
        int calls=0;
        k.Server.Kills.Reported+=_=>calls++;
        d.Receive(false,msg);
        Assert.Equal((1,1),(d.Staged,d.Reporters));
        k.Disconnect(peer);
        d.Receive(false,msg);
        Assert.Equal(1,d.Staged);
        d.Update();
        Assert.Equal((0,0,0),(d.Staged,d.Reporters,calls));
    }

    [Fact]
    public void UpdateKeepsReportsOutsideConsumerCallbacks()
    {
        var k=Network(1); var d=k.Server.Kills.Delivery;
        Stage(k.Server,k.Clients[0],Report());
        new ConsumerAction<int>(_=>d.Update()).Notify(k.Server.Guard,0,out var error);
        Assert.Null(error);
        Assert.Equal(1,d.Staged);
        Assert.Equal(0,d.Reports.Count);
        d.Update();
        Assert.Equal(1,d.Reports.Count);
    }

    [Fact]
    public void EndingTheSessionInAListenerStopsOtherListenersAndForwards()
    {
        var k=Network(0); var host=k.Server; var d=host.Kills.Delivery;
        int later=0, notices=0;
        host.Kills.Credited+=_=>notices++;
        host.Kills.Reported+=_=>
        {
            host.Protocol.Reset();
            host.Protocol.Local=host.Protocol.Server=host.Peer;
        };
        host.Kills.Reported+=_=>later++;
        Stage(host,host,Report(host.ReportedPlayerId));
        d.Update();
        for(int i=0;i<4;i++) k.Step();
        Assert.Equal((0,0),(later,notices));
    }

    [Fact]
    public void SingleListenerChangingSessionCannotForwardIntoTheNewSession()
    {
        var k=Network(0); var host=k.Server;
        int notices=0;
        host.Kills.Credited+=_=>notices++;
        host.Kills.Reported+=_=>
        {
            host.Protocol.Reset();
            host.Protocol.Local=host.Protocol.Server=host.Peer;
        };
        Stage(host,host,Report(host.ReportedPlayerId));
        host.Kills.Delivery.Update();
        for(int i=0;i<4;i++) k.Step();
        Assert.Equal(0,notices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PendingShutdownInReportedStopsForwardingToTheContributor(bool shutdown)
    {
        var kit = Network(1);
        var server = kit.Server;
        var contributor = kit.Clients[0];
        var notices = new List<Guid>();
        contributor.Kills.Credited += r => notices.Add(r.KillId);
        server.Kills.Reported += _ =>
        {
            if (shutdown) server.Guard.RequestShutdown(() => { });
        };
        var report = Report(contributor.ReportedPlayerId);
        Stage(server,contributor,report);
        server.Kills.Delivery.Update();
        Assert.Equal(1,server.Kills.Delivery.Reports.Count);
        Assert.Equal(shutdown,server.Guard.ShutdownPending);
        for (int i = 0; i < 50; i++) kit.Step();
        Assert.Equal(shutdown ? Array.Empty<Guid>() : new[] { report.KillId },notices);
    }

    [Fact]
    public void AnonymousContributionsNeverNotifyAConnectionWithNoPlayerId()
    {
        var k=Network(1); k.Server.ReportedPlayerId=0;
        int notices=0,reports=0;
        k.Server.Kills.Credited+=_=>notices++;
        k.Server.Kills.Reported+=_=>reports++;
        Stage(k.Server,k.Clients[0],Report(0));
        for(int i=0;i<5;i++) k.Step();
        Assert.Equal((1,0),(reports,notices));
    }

    [Fact]
    public void OwnerKeeps64AndPaces20SuccessfulSubmissionsPerSlidingSecond()
    {
        var k=Network(0); var owner=k.Server; var d=owner.Kills.Delivery;
        for(int i=0;i<65;i++) d.Submit(Report());
        Assert.Equal(64,d.PendingSends);
        using var channel=owner.Protocol.Open(new Source("fixture","loopback"),1,_=>{});
        for(int i=0;i<200;i++) channel.ToServer(Array.Empty<byte>());
        d.Update();
        Assert.Equal(64,d.PendingSends);
        k.StepTransport(1.01f);
        d.Update(); d.Update();
        Assert.Equal(44,d.PendingSends);
        k.StepTransport(.99f); d.Update();
        Assert.Equal(44,d.PendingSends);
        k.StepTransport(.02f); d.Update();
        Assert.Equal(24,d.PendingSends);
    }

    [Fact]
    public void ClientStagesAtMost256VerifiedNotices()
    {
        var k=Network(1); var c=k.Clients[0]; var d=c.Kills.Delivery;
        var msg=new ChannelMessage(c.Protocol.Connection(k.Server.Peer),true,KillWire.Encode(Report()));
        for(int i=0;i<257;i++) d.Receive(true,msg);
        Assert.Equal(256,d.Staged);
        d.Update();
        Assert.Equal(0,d.Staged);
    }

    [Fact]
    public void AReceivedNoticeStillDispatchesAfterAClientUpdateStall()
    {
        var k=Network(1); var client=k.Clients[0];
        var report=Report(client.ReportedPlayerId);
        var events=new List<Guid>();
        client.Kills.Credited+=r=>events.Add(r.KillId);
        client.Kills.Delivery.Receive(true,new ChannelMessage(client.Protocol.Connection(k.Server.Peer),true,KillWire.Encode(report)));
        k.StepTransport(6);
        client.Kills.Delivery.Update();
        Assert.Equal(report.KillId,Assert.Single(events));
    }

    [Fact]
    public void ExpiredReportsFreeTheirWaitingSlotsWithoutRaisingEvents()
    {
        var k=Network(1); var server=k.Server; var d=server.Kills.Delivery;
        int events=0;
        server.Kills.Reported+=_=>events++;
        Stage(server,k.Clients[0],Report());
        k.StepTransport(5);
        d.Update();
        Assert.Equal((0,0),(d.Staged,events));
    }

    [Fact]
    public void GlobalSaturationDefersTheNextReporterAndSharesTheNextGrants()
    {
        var k=Network(5); var host=k.Server; var d=host.Kills.Delivery;
        var seen=new List<KillReport>(); host.Kills.Reported+=seen.Add;
        for(int c=0;c<4;c++)
            for(int i=0;i<20;i++) Stage(host,k.Clients[c],Report());
        d.Update();
        Assert.Equal(64,seen.Count);
        Assert.All(seen.GroupBy(r=>r.ReportingConnection),g=>Assert.Equal(16,g.Count()));
        var next=Report();
        Stage(host,k.Clients[4],next); d.Update();
        Assert.Equal(17,d.Staged);
        k.StepTransport(1.01f);
        for(int c=0;c<4;c++) for(int i=0;i<20;i++) Stage(host,k.Clients[c],Report());
        d.Update();
        Assert.Contains(next.KillId,seen.Skip(64).Take(5).Select(r=>r.KillId));
        Assert.Equal(128,seen.Count);
    }

    [Fact]
    public void OneConnectionCanWaitWith32ReportsAndReceive20GrantsPerSlidingSecond()
    {
        var kit = Network(1);
        var server = kit.Server;
        var reporter = kit.Clients[0];
        var delivered = new List<Guid>();
        server.Kills.Reported += r => delivered.Add(r.KillId);
        var reports = Enumerable.Range(0,33).Select(_ => Report()).ToArray();
        foreach (var r in reports.Take(20)) Stage(server,reporter,r);
        kit.StepTransport(1.01f);
        foreach (var r in reports.Skip(20)) Stage(server,reporter,r);
        var delivery = server.Kills.Delivery;
        Assert.Equal(32,delivery.Staged);
        delivery.Update();
        Assert.Equal(reports.Take(20).Select(r => r.KillId),delivered);
        kit.StepTransport(.99f);
        delivery.Update();
        Assert.Equal(12,delivery.Staged);
        kit.StepTransport(.02f);
        delivery.Update();
        Assert.Equal(reports.Take(32).Select(r => r.KillId),delivered);
        Assert.Equal(0,delivery.Staged);
    }

    [Fact]
    public void DisplacementDropsTheLargestBacklogsNewestReportAndReleasesItsSlot()
    {
        var kit = Network(10);
        var server = kit.Server;
        var largest = kit.Clients[0];
        var connection = server.Protocol.Connection(largest.Peer);
        var delivered = new List<Guid>();
        server.Kills.Reported += r => { if (r.ReportingConnection == connection) delivered.Add(r.KillId); };
        var reports = Enumerable.Range(0,32).Select(_ => Report()).ToArray();
        foreach (var r in reports.Take(20)) Stage(server,largest,r);
        foreach (var peer in kit.Clients.Skip(1).Take(7))
            for (int i = 0; i < 20; i++) Stage(server,peer,Report());
        kit.StepTransport(1.01f);
        foreach (var r in reports.Skip(20)) Stage(server,largest,r);
        foreach (var peer in kit.Clients.Skip(1).Take(7))
            for (int i = 0; i < 11; i++) Stage(server,peer,Report());
        for (int i = 0; i < 7; i++) Stage(server,kit.Clients[8],Report());

        // 32 + 7 × 31 + 7 gives one unambiguous largest backlog in a full queue.
        var delivery = server.Kills.Delivery;
        Assert.Equal(256,delivery.Staged);
        Stage(server,kit.Clients[9],Report());
        delivery.Update();
        Assert.InRange(delivered.Count,1,19);
        Assert.Equal(reports.Take(delivered.Count).Select(r => r.KillId),delivered);

        kit.StepTransport(1.01f);
        int freeSlots = delivered.Count + 1; // granted reports plus the displaced report
        var replacements = Enumerable.Range(0,freeSlots).Select(_ => Report()).ToArray();
        int waiting = delivery.Staged;
        foreach (var r in replacements) Stage(server,largest,r);
        Assert.Equal(waiting + freeSlots,delivery.Staged);
        for (int i = 0; i < 4; i++)
        {
            delivery.Update();
            kit.StepTransport(1.01f);
        }
        Assert.Equal(0,delivery.Staged);
        Assert.Equal(reports.Take(31).Concat(replacements).Select(r => r.KillId),delivered);
    }

    // A newcomer displaces only a strictly larger backlog than its own would become: a tie keeps the queue as it is.
    [Fact]
    public void ABacklogOnlyAsLargeAsTheNewcomersWouldBeIsNotDisplaced()
    {
        var kit = Network(9);
        var server = kit.Server; var delivery = server.Kills.Delivery;
        var newcomer = kit.Clients[8];
        var delivered = new List<Guid>();
        server.Kills.Reported += r => delivered.Add(r.KillId);
        int Backlog(int client) => client < 4 ? 29 : 28;
        var staged = new List<Guid>();
        for (int burst = 0; burst < 2; burst++)
        {
            for (int c = 0; c < 9; c++)
                for (int i = 0; i < (burst == 0 ? 15 : Backlog(c) - 15); i++)
                {
                    var r = Report();
                    staged.Add(r.KillId);
                    Stage(server,kit.Clients[c],r);
                }
            kit.StepTransport(1.01f);
        }
        // Four backlogs of 29, four of 28 and the newcomer's 28 fill the queue; its next report would make 29.
        Assert.Equal(256,delivery.Staged);
        var extra = Report();
        Stage(server,newcomer,extra);
        Assert.Equal(256,delivery.Staged);
        for (int i = 0; i < 20 && delivery.Staged > 0; i++)
        {
            delivery.Update();
            kit.StepTransport(1.01f);
        }
        Assert.Equal(staged.OrderBy(id => id),delivered.OrderBy(id => id));
        Assert.DoesNotContain(extra.KillId,delivered);
    }

    [Fact]
    public void NewReporterCanEnterEvenWhenEightBacklogsFillTheStagingQueue()
    {
        var k=Network(9); var host=k.Server; var d=host.Kills.Delivery;
        var delivered=new List<Guid>();
        host.Kills.Reported+=r=>delivered.Add(r.KillId);
        for (int burst=0;burst<2;burst++)
        {
            for (int c=0;c<8;c++) for(int i=0;i<16;i++) Stage(host,k.Clients[c],Report());
            k.StepTransport(1.01f);
        }
        Assert.Equal(256,d.Staged);
        var report=Report();
        Stage(host,k.Clients[8],report);
        Assert.Equal(256,d.Staged);
        d.Update();
        Assert.Contains(report.KillId,delivered.Take(9));
    }

    [Fact]
    public void PendingNoticesAreBoundedAndExpireAfterFiveSeconds()
    {
        var k=Network(16); var host=k.Server; var d=host.Kills.Delivery;
        foreach(var c in k.Clients) k.Link(host,c).QueuedBytes=8192;
        var players=k.Clients.Select(c=>c.ReportedPlayerId).ToArray();
        for(int c=0;c<4;c++) for(int i=0;i<16;i++) Stage(host,k.Clients[c],Report(players));
        d.Update();
        Assert.Equal(1024,d.PendingNotices);
        k.StepTransport(1.01f);
        Stage(host,k.Clients[0],Report(players)); d.Update();
        Assert.Equal(1024,d.PendingNotices);
        k.StepTransport(4.01f); d.Update();
        Assert.Equal(0,d.PendingNotices);
    }

    [Fact]
    public void WireRejectsUnknownVersionAndAnOverlongKindInOtherwiseValidReport()
    {
        var valid=KillWire.Encode(Report());
        valid[0]=2;
        Assert.Null(KillWire.Decode(valid,default));
        valid[0]=1;
        int kind=4+BitConverter.ToUInt16(valid,2);
        var longer=valid.Take(kind).Append((byte)33).Concat(Enumerable.Repeat((byte)'x',33))
                        .Concat(valid.Skip(kind+1+valid[kind])).ToArray();
        Assert.Null(KillWire.Decode(longer,default));
    }
}

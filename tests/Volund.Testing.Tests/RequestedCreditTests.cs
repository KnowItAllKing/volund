using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing.Tests;

public class RequestedCreditTests
{
    private static readonly Source Source = new("test","hit");
    private static readonly CreditTag Tag = new(7,Source);
    private sealed class HitFixture : ICreditHits
    {
        internal int Checks, Applies, Warnings;
        internal int LoseAt = int.MaxValue;
        public bool Live(OwnerRequest request) => ++Checks < LoseAt;
        public object Decode(byte[] data,ObjectKey attacker) => data.ToArray();
        public bool Apply(OwnerRequest request,byte[] data,ObjectKey attacker,CreditTag credit)
        { Applies++; return true; }
        public void Warn(string text) => Warnings++;
    }
    private static OwnerRequest Request(byte[] payload) => new(Guid.NewGuid(),default,new ObjectKey(1,2),new object(),payload);

    [Theory]
    [InlineData("throw")]
    [InlineData("lost just before apply")]
    [InlineData("admit")]
    public void OwnerValidatesAfterGatesAndEachGateHasAPrivateHit(string outcome)
    {
        var hits = new HitFixture();
        var gates = new CreditRequests(hits,new CallbackGuard(_ => {}));
        byte[] first = null, second = null;
        using var a = gates.Accept(new Source("test","a",1),r =>
        {
            first = (byte[])r.Hit;
            first[0] = 99;
            if (outcome == "throw") throw new ArgumentException("bad gate");
            return null;
        });
        using var b = gates.Accept(new Source("test","b"),r => { second = (byte[])r.Hit; return null; });
        if (outcome == "lost just before apply") hits.LoseAt = 4;
        var verdict = gates.Apply(Request(CreditRequests.Encode(Tag,KitKills.HitBytes(10))));
        Assert.Equal(outcome == "admit",verdict.Accepted);
        Assert.Equal(outcome == "admit" ? 1 : 0,hits.Applies);
        if (outcome == "throw") { Assert.Null(second); Assert.Equal(1,hits.Warnings); }
        else { Assert.NotSame(first,second); Assert.Equal(1,second[0]); }
    }

    // A requested hit is judged only by the gates registered under its credit source's plugin GUID.
    [Fact]
    public void OnlyTheGatesOfTheCreditSourcesPluginJudgeAHit()
    {
        var hits = new HitFixture();
        var gates = new CreditRequests(hits,new CallbackGuard(_ => {}));
        var seen = new List<string>();
        using var other = gates.Accept(new Source("other.plugin","catch-all",100),r => { seen.Add("other"); return null; });
        byte[] Payload(string guid) => CreditRequests.Encode(new CreditTag(7,new Source(guid,"hit")),KitKills.HitBytes(10));
        var refused = gates.Apply(Request(Payload("test")));
        Assert.Equal((false,"No credit gate"),(refused.Accepted,refused.Reason));
        Assert.Empty(seen);
        Assert.Equal(0,hits.Applies);
        using var own = gates.Accept(new Source("test","mine"),r => { seen.Add("test:" + r.Credit.Source.PluginGuid); return null; });
        using var strict = gates.Accept(new Source("third.plugin","strict"),r => { seen.Add("third"); return "never"; });
        Assert.True(gates.Apply(Request(Payload("test"))).Accepted);
        Assert.Equal(new[] { "test:test" },seen);
        Assert.Equal(1,hits.Applies);
        // GUIDs compare exactly, as plugin GUIDs do.
        var cased = gates.Apply(Request(Payload("Test")));
        Assert.Equal((false,"No credit gate"),(cased.Accepted,cased.Reason));
        seen.Clear();
        Assert.True(gates.Apply(Request(Payload("other.plugin"))).Accepted);
        Assert.Equal(new[] { "other" },seen);
        var third = gates.Apply(Request(Payload("third.plugin")));
        Assert.Equal((false,"never"),(third.Accepted,third.Reason));
    }

    [Fact]
    public void ACatchAllGateOfAnotherPluginNoLongerAdmitsARequestedHit()
    {
        var k = new NetKit(2); for (int i = 0; i < 5; i++) k.Step();
        var owner = k.Clients[0]; var caller = k.Clients[1];
        var victim = k.Spawn("victim",default,owner);
        Assert.True(k.RunUntilServerHas(victim));
        Assert.True(k.RunUntil(() => victim.OwnerSeenBy(k.Server) == owner.Peer && victim.PositionSeenBy(caller).HasValue,2));
        int otherCalls = 0;
        using var catchAll = owner.Kills.AcceptCredit(new Source("other.plugin","everything"),_ => { otherCalls++; return null; });
        OwnerAnswer Hit()
        {
            var answers = new List<OwnerAnswer>();
            var t = caller.Kills.RequestHit(victim.Key,10,Tag,answers.Add);
            Assert.True(k.RunUntil(() => !t.Pending,3));
            return Assert.Single(answers);
        }
        var refused = Hit();
        Assert.Equal((OwnerAnswerKind.Refused,"No credit gate"),(refused.Kind,refused.Reason));
        Assert.Equal(100,victim.Loaded(owner).Health.Health);
        using var own = owner.Kills.AcceptCredit(new Source(Source.PluginGuid,"gate"),_ => null);
        Assert.Equal(OwnerAnswerKind.Admitted,Hit().Kind);
        Assert.Equal(90,victim.Loaded(owner).Health.Health);
        Assert.Equal(0,otherCalls);
    }

    [Fact]
    public void InvalidNativeFieldsAreRefusedIncludingOnTheSubmittingEndpoint()
    {
        var data = KitKills.HitBytes(5);
        data[10] = 16; // native boolean mask
        Assert.False(CreditRequests.InspectHit(data,out _));
        Assert.Null(CreditRequests.Encode(Tag,data));
        data[10] = 0;
        BitConverter.GetBytes(float.NaN).CopyTo(data,11); // vector coordinate, outside the damage sum
        Assert.False(CreditRequests.InspectHit(data,out _));
        Assert.Null(CreditRequests.Encode(Tag,data));
    }

    [Fact]
    public void CombinedSourceLimitAndVersionAreCheckedOnReceipt()
    {
        var hits = new HitFixture();
        var gates = new CreditRequests(hits,new CallbackGuard(_ => {}));
        using var rule = gates.Accept(Source,_ => null);
        byte[] payload = CreditRequests.Encode(Tag,KitKills.HitBytes(2));
        payload[0] = 2;
        Assert.False(gates.Apply(Request(payload)).Accepted);
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write((byte)1); w.Write(7L); w.Write(new string('a',32)); w.Write(new string('b',32));
        w.Write(0); w.Write(""); w.Write(KitKills.HitBytes(2));
        Assert.False(gates.Apply(Request(s.ToArray())).Accepted);
        Assert.Equal(0,hits.Applies);
    }

    [Fact]
    public void OverlongTextIsRejectedBeforeItsContentsAreRead()
    {
        using var s = new MemoryStream(new byte[66]);
        s.WriteByte(65); s.Position = 0;
        using var r = new BinaryReader(s);
        Assert.Throws<FormatException>(() => CreditRequests.ReadText(r));
        Assert.Equal(1,s.Position);
    }

    [Fact]
    public void TwoMachinesThatBothSeeThemselvesAsOwnerCannotBothApplyTheSameRequest()
    {
        var k = new NetKit(3,seed:11);
        for (int i=0;i<20;i++) k.Step();
        var old = k.Clients[0]; var next = k.Clients[1]; var caller = k.Clients[2];
        var victim = k.Spawn("victim",default,old);
        Assert.True(k.RunUntilServerHas(victim));
        Assert.True(k.RunUntil(()=>victim.PositionSeenBy(next).HasValue && victim.PositionSeenBy(caller).HasValue,2));
        k.Link(k.Server,old).Hold();
        k.Handoff(victim,next); k.Load(next,victim);
        Assert.True(k.RunUntil(() => victim.OwnerSeenBy(k.Server)==next.Peer,2));
        Assert.Equal(old.Peer,victim.OwnerSeenBy(old));
        Assert.Equal(next.Peer,victim.OwnerSeenBy(next));
        int oldCalls = 0, newCalls = 0;
        old.Kills.AcceptCredit(Source,_ => { oldCalls++; return null; });
        next.Kills.AcceptCredit(Source,_ => { newCalls++; return null; });
        k.Link(k.Server,next).Duplicate = 1;
        var answers = new List<OwnerAnswer>();
        var t = caller.Kills.RequestHit(victim.Key,10,Tag,answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending,3));
        k.Link(k.Server,old).Release();
        for (int i=0;i<20;i++) k.Step();
        Assert.Equal(OwnerAnswerKind.Admitted,Assert.Single(answers).Kind);
        Assert.Equal(caller.Protocol.Connection(next.Peer),answers[0].Connection);
        Assert.Equal((0,1),(oldCalls,newCalls));
        Assert.Equal(90,victim.Loaded(next).Health.Health);
    }

    [Fact]
    public void AClientRequestAnsweredOnTheHostCarriesTheHostConnection()
    {
        var kit = new NetKit(1) { DedicatedServer = false };
        var caller = kit.Clients[0];
        var victim = kit.Spawn("victim",default,kit.Server);
        Assert.True(kit.RunUntil(() => victim.PositionSeenBy(caller).HasValue, 2));
        kit.Server.Kills.AcceptCredit(Source,_ => null);
        var answers = new List<OwnerAnswer>();
        var ticket = caller.Kills.RequestHit(victim.Key,8,Tag,answers.Add);
        Assert.True(kit.RunUntil(() => !ticket.Pending, 3));
        var answer = Assert.Single(answers);
        Assert.Equal(OwnerAnswerKind.Admitted,answer.Kind);
        Assert.Equal(caller.Protocol.Connection(kit.Server.Peer),answer.Connection);
        Assert.Equal(92,victim.Loaded(kit.Server).Health.Health);
    }

    [Fact]
    public void AnOwnerWhoMissedTheIntermediateRevisionInheritsTheSummaryOnReturn()
    {
        var k=new NetKit(2); var owner=k.Clients[0]; var temporary=k.Clients[1];
        var victim=k.Spawn("victim",default,owner);
        Assert.True(k.RunUntilServerHas(victim));
        victim.Loaded(owner).Health.HitWithCredit("Hit",3,new CreditTag(5,Source,"private"));
        Assert.True(k.RunUntil(()=>victim.DataSeenBy(k.Server,CreditSummary.Key)!=null,2));
        k.OwnerSyncDelay=.2;
        k.Handoff(victim,temporary,k.Server);
        k.OwnerSyncDelay=0;
        k.Handoff(victim,owner,k.Server);
        Assert.True(k.RunUntil(()=>victim.RevisionSeenBy(owner)==3,2));
        var rows=new List<Contribution>();
        victim.Loaded(owner).Health.ReadContributions(rows);
        var inherited=Assert.Single(rows);
        Assert.True(inherited.SummaryOnly);
        Assert.Equal("",inherited.Marker);
        Assert.Equal(3,inherited.Damage);
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("cancel")]
    [InlineData("session")]
    [InlineData("callback")]
    public void DeferredOperationHonoursLifetimeAndDoesNotRunInACallback(string scenario)
    {
        var k = new NetKit(0); var host = k.Server;
        var victim = k.Spawn("victim",default,host);
        host.Kills.AcceptCredit(Source,_ => null);
        var router = host.Requests.Router;
        bool valid = true;
        var answers = new List<OwnerAnswer>();
        var m = new OwnerWire { Id=Guid.NewGuid(),Key=CreditRequests.Key,Target=victim.Key,Payload=CreditRequests.Encode(Tag,KitKills.HitBytes(10)) };
        new ConsumerAction<int>(_ =>
        {
            router.InvokeWhenReady(m,new KitMachine.OwnerWorld(host).Now+.5,()=>valid,answers.Add);
            if (scenario=="callback") router.Update();
        }).Notify(host.Guard,0,out var error);
        Assert.Null(error);
        Assert.Empty(answers);
        Assert.Equal(100,victim.Loaded(host).Health.Health);
        if (scenario=="cancel") valid=false;
        if (scenario=="deadline") k.StepTransport(1);
        if (scenario=="session") { host.Protocol.Reset(); router.Update(); }
        router.Update();
        Assert.Equal(scenario=="callback" ? 90 : 100,victim.Loaded(host).Health.Health);
        Assert.Equal(scenario=="callback" ? 1 : 0,answers.Count);
    }

    [Fact]
    public void CancellingALocalTicketWhileItsHitIsDeferredPreventsApplication()
    {
        var k=new NetKit(0); var host=k.Server; var body=k.Spawn("victim",default,host);
        int gates=0;
        host.Kills.AcceptCredit(Source,_=>{ gates++; return null; });
        var answers=new List<OwnerAnswer>();
        var ticket=host.Kills.RequestHit(body.Key,30,Tag,answers.Add);
        new ConsumerAction<int>(_=>
        {
            host.Requests.Router.Update();
            ticket.Cancel();
        }).Notify(host.Guard,0,out var error);
        Assert.Null(error);
        k.Step();
        Assert.Equal(OwnerAnswerKind.Unavailable,Assert.Single(answers).Kind);
        Assert.Equal(0,gates);
        Assert.Equal(100,body.Loaded(host).Health.Health);
    }

    [Fact]
    public void FullDeferredQueueRefusesImmediatelyAndTheInternalKeyIsReserved()
    {
        var k = new NetKit(0); var host = k.Server; var router = host.Requests.Router;
        Assert.Throws<ArgumentException>(() => host.Requests.Handle(CreditRequests.Key,_ => OwnerVerdict.Admit()));
        var answers = new List<OwnerAnswer>();
        new ConsumerAction<int>(_ =>
        {
            for (int i=0;i<129;i++)
                router.InvokeWhenReady(new OwnerWire { Id=Guid.NewGuid(),Key=CreditRequests.Key },10,()=>false,answers.Add);
        }).Notify(host.Guard,0,out var error);
        Assert.Null(error);
        Assert.Equal(OwnerAnswerKind.Refused,Assert.Single(answers).Kind);
        router.Update();
        Assert.Single(answers);
    }
}

using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class SingleShotRefillTests
{
    private static readonly Source RecordSource = new("example.refill", "records");
    private static readonly Source HoldSource = new("example.refill", "holds");
    private static readonly byte[] One = { 1 };

    private sealed class Rules : BodyHoldRules
    {
        public Func<HoldRequest, string> Admit = _ => null;
        public Func<HoldRequest, HoldPrepare> Prepare = _ => HoldPrepare.Ready();
        public override string ServerAdmit(HoldRequest r) => Admit(r);
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => Prepare(r);
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => Vector3.Zero;
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void RecordMissingReadAnswerSurvivesJoinRefill(SyncRefillMode mode)
    {
        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 30720, QueueDrainBytesPerSecond = 20480, SyncRefill = mode });
        var client = kit.Clients[0];
        for (int i = 0; i < 4; i++) kit.Step();
        // Asked before its character reaches the server, a client is player 0: no own record, no latch.
        Assert.True(kit.RunUntilServerHasCharacter(client));
        KeptSendTests.Busy(kit, kit.Link(kit.Server, client));

        using var server = kit.Server.Records(RecordSource);
        using var scope = client.Records(RecordSource);

        bool answered = false;
        RecordView? view = new RecordView();
        scope.RequestOwn(v => { answered = true; view = v; });

        // Must arrive once join refill drains (~1.5 s), well before the 5-second query timeout.
        Assert.True(kit.RunUntil(() => answered, 3.5f));
        Assert.Null(view);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void RecordReadAnswerForExistingRecordSurvivesJoinRefill(SyncRefillMode mode)
    {
        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 30720, QueueDrainBytesPerSecond = 20480, SyncRefill = mode });
        var client = kit.Clients[0];
        for (int i = 0; i < 4; i++) kit.Step();
        // Asked before its character reaches the server, a client is player 0: no own record, no latch.
        Assert.True(kit.RunUntilServerHasCharacter(client));
        KeptSendTests.Busy(kit, kit.Link(kit.Server, client));

        using var server = kit.Server.Records(RecordSource);
        using var scope = client.Records(RecordSource);
        var payload = Enumerable.Range(0, 10000).Select(i => (byte)(i & 0xFF)).ToArray();
        Assert.Equal(RecordWrite.Applied, server.TryApply(RecordSubject.Character(client.ReportedPlayerId), Guid.NewGuid(), _ => payload));

        bool answered = false;
        RecordView? view = null;
        scope.RequestOwn(v => { answered = true; view = v; });

        Assert.True(kit.RunUntil(() => answered, 4.0f));
        Assert.NotNull(view);
        Assert.Equal(payload, view!.Value.Bytes);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void LatchAnswerSurvivesJoinRefill(SyncRefillMode mode)
    {
        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 30720, QueueDrainBytesPerSecond = 20480, SyncRefill = mode });
        var client = kit.Clients[0];
        for (int i = 0; i < 4; i++) kit.Step();
        // Asked before its character reaches the server, a client is player 0: no own record, no latch.
        Assert.True(kit.RunUntilServerHasCharacter(client));
        KeptSendTests.Busy(kit, kit.Link(kit.Server, client));

        var opts = new RecordOptions { ClientLatchKeys = new[] { "gate" } };
        using var server = kit.Server.Records(RecordSource, opts);
        using var scope = client.Records(RecordSource, opts);

        LatchAnswer? answer = null;
        scope.RequestLatch("gate", 10, a => answer = a);

        // Must arrive once join refill drains (~1.5 s), well before the 5-second query timeout.
        Assert.True(kit.RunUntil(() => answer.HasValue, 3.5f));
        Assert.Equal(LatchState.Claimed, answer!.Value.State);
        Assert.Equal(client.ReportedPlayerId, answer.Value.Holder);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void ConsumerKeptFramesDoNotStarveLatchAnswersDuringJoin(SyncRefillMode mode)
    {
        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 30720, QueueDrainBytesPerSecond = 20480, SyncRefill = mode });
        var client = kit.Clients[0];
        for (int i = 0; i < 4; i++) kit.Step();
        // Asked before its character reaches the server, a client is player 0: no own record, no latch.
        Assert.True(kit.RunUntilServerHasCharacter(client));
        KeptSendTests.Busy(kit, kit.Link(kit.Server, client));

        var source = new Source("mod.example", "join-state");
        var other = new Source("mod.example", "join-state-2");
        using var channel = kit.Server.Open(source, 64, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        using var second = kit.Server.Open(other, 64, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        using var receiver = client.Open(source, 64, _ => { });
        using var receiver2 = client.Open(other, 64, _ => { });
        // The whole per-connection budget, across two channels (one channel may hold half).
        for (int i = 0; i < 64; i++)
            Assert.Equal(SendResult.Queued, (i % 2 == 0 ? channel : second).ToPeer(client.Peer, One));
        Assert.Equal(SendResult.RateLimited, channel.ToPeer(client.Peer, One));

        var options = new RecordOptions { ClientLatchKeys = new[] { "gate" } };
        using var server = kit.Server.Records(RecordSource, options);
        using var scope = client.Records(RecordSource, options);
        LatchAnswer? answer = null;
        scope.RequestLatch("gate", 10, value => answer = value);
        Assert.True(kit.RunUntil(() => answer.HasValue, 7));
        // Other library services (owner identity publication) retry into the same full queue and are counted, so the
        // refusal counter is not asserted here; a kept reply itself is never counted (see LibraryRepliesHaveASeparateFrameLimit).
        Assert.Equal(LatchState.Claimed, answer!.Value.State);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void HoldAbortedReplyFromAdmitAndEndSurvivesJoinRefill(SyncRefillMode mode)
    {
        // Case 1: refusal in ServerAdmit (AbortRequest) during join refill preserves the refusal reason.
        var kit = new NetKit(2, options: new NetKitOptions { JoinSyncBytes = 30720, QueueDrainBytesPerSecond = 20480, SyncRefill = mode });
        var owner = kit.Clients[0];
        var payer = kit.Clients[1];
        foreach (var m in new[] { kit.Server, owner, payer }) m.Clock.SetEnvironment(1800);
        for (int i = 0; i < 4; i++) kit.Step();
        KeptSendTests.Busy(kit, kit.Link(kit.Server, payer));

        var body = kit.Spawn("boar", Vector3.Zero, owner);
        kit.Link(kit.Server, owner).SyncBacklogBytes = 0;
        Assert.True(kit.RunUntilServerHas(body, 2));

        var serverRules = new Rules { Admit = _ => "custom refusal" };
        using var serverScope = kit.Server.Holds.Register(HoldSource, serverRules);
        using var ownerScope = owner.Holds.Register(HoldSource, new Rules());
        using var payerScope = payer.Holds.Register(HoldSource, new Rules());

        var outcomes = new List<HoldOutcome>();
        var ticket = payerScope.Request(body.Key, One, 5, () => true, _ => { }, outcomes.Add);
        // Prevent payer from polling Request so only the server's single-shot Aborted can answer.
        kit.Step();
        kit.Link(payer, kit.Server).Hold();

        Assert.True(kit.RunUntil(() => !ticket.Pending, 3.5f));
        var outcome = Assert.Single(outcomes);
        Assert.Equal(HoldOutcomeKind.Aborted, outcome.Kind);
        Assert.Equal("custom refusal", outcome.Reason);

        // Case 2: pre-payment decline in OwnerPrepare (End -> Aborted) during refill preserves the decline reason.
        kit.Link(payer, kit.Server).Release();
        serverRules.Admit = _ => null;
        var declineSource = new Source("example.refill", "holds-decline");
        using var s2 = kit.Server.Holds.Register(declineSource, new Rules());
        using var o2 = owner.Holds.Register(declineSource, new Rules { Prepare = _ => HoldPrepare.Refuse("owner declined") });
        using var p2 = payer.Holds.Register(declineSource, new Rules());

        kit.Link(kit.Server, payer).StartSyncRefill(30720, 20480);
        var outcomes2 = new List<HoldOutcome>();
        var ticket2 = p2.Request(body.Key, One, 5, () => true, _ => { }, outcomes2.Add);
        // Let the request reach the server and the offer/decline round-trip complete with owner.
        for (int i = 0; i < 6; i++) kit.Step();
        kit.Link(payer, kit.Server).Hold();

        Assert.True(kit.RunUntil(() => !ticket2.Pending, 3.5f));
        var outcome2 = Assert.Single(outcomes2);
        Assert.Equal(HoldOutcomeKind.Aborted, outcome2.Kind);
        Assert.Equal("owner declined", outcome2.Reason);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void HoldCommittedReplySurvivesRefillWithoutClientQueryRetry(SyncRefillMode mode)
    {
        var kit = new NetKit(2, options: new NetKitOptions { SyncRefill = mode });
        var owner = kit.Clients[0];
        var payer = kit.Clients[1];
        foreach (var m in new[] { kit.Server, owner, payer }) m.Clock.SetEnvironment(1800);
        for (int i = 0; i < 6; i++) kit.Step();

        var body = kit.Spawn("boar", Vector3.Zero, owner);
        Assert.True(kit.RunUntilServerHas(body, 2));

        using var serverScope = kit.Server.Holds.Register(HoldSource, new Rules());
        using var ownerScope = owner.Holds.Register(HoldSource, new Rules());
        using var payerScope = payer.Holds.Register(HoldSource, new Rules());

        bool paid = false;
        var outcomes = new List<HoldOutcome>();
        var ticket = payerScope.Request(body.Key, One, 10, () => { paid = true; return true; }, _ => { }, outcomes.Add);
        Assert.True(kit.RunUntil(() => paid, 2));
        // Let Paid reach the server, then start world-sync refill on the server->payer link before owner's Started arrives,
        // and hold payer->server so no Query retry can mask a lost Committed reply.
        kit.Step();
        kit.Link(payer, kit.Server).Hold();
        kit.Link(kit.Server, payer).StartSyncRefill(30720, 20480);

        Assert.True(kit.RunUntil(() => ticket.Committed, 3.5f));
        var committed = Assert.Single(outcomes);
        Assert.Equal(HoldOutcomeKind.Committed, committed.Kind);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Fact]
    public void RetryingLibraryServicesDoNotDoubleQueueInKeptBuffer()
    {
        var kit = new NetKit(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        foreach (var m in new[] { kit.Server, a, b }) m.Clock.SetEnvironment(1800);
        for (int i = 0; i < 6; i++) kit.Step();

        var body = kit.Spawn("boar", Vector3.Zero, a);
        Assert.True(kit.RunUntilServerHas(body, 2));

        using var serverRecords = kit.Server.Records(RecordSource);
        using var clientRecords = a.Records(RecordSource);
        using var ownerHandler = a.Requests.Handle(HoldSource, _ => OwnerVerdict.Admit());
        using var serverHold = kit.Server.Holds.Register(HoldSource, new Rules());
        using var ownerHold = a.Holds.Register(HoldSource, new Rules());
        using var payerHold = b.Holds.Register(HoldSource, new Rules());

        // Block outbound queues to both clients while triggering each retrying service.
        kit.Link(kit.Server, a).QueuedBytes = 10240;
        kit.Link(kit.Server, b).QueuedBytes = 10240;

        // 1. Record push (retries in RecordScope outbox)
        Assert.Equal(RecordWrite.Applied, serverRecords.TryApply(RecordSubject.Character(a.ReportedPlayerId), Guid.NewGuid(), _ => new byte[] { 7 }));
        // 2. Owner request (retries in OwnerRouter outbox)
        OwnerAnswer? ownerAnswer = null;
        b.Requests.Send(HoldSource, body.Key, One, 5, ans => ownerAnswer = ans);
        // 3. Kill notice (retries in KillDelivery retries)
        var credited = new List<KillReport>();
        b.Kills.Credited += credited.Add;
        var victim = kit.Spawn("greydwarf", Vector3.Zero, a);
        Assert.True(kit.RunUntilServerHas(victim, 2));
        var inst = victim.Loaded(a);
        inst.Health.HitWithCredit("Hit", 100, new CreditTag(b.ReportedPlayerId, HoldSource, "finisher"));
        // 4. Hold offer to owner (retries every 0.25 s in TickServer)
        var holdOutcomes = new List<HoldOutcome>();
        payerHold.Request(body.Key, One, 5, () => true, _ => { }, holdOutcomes.Add);

        for (int i = 0; i < 8; i++) kit.Step();
        // None of these retrying services may place frames into PeerProtocol's kept buffer.
        Assert.Equal(0, kit.Server.Protocol.KeptCount);
        Assert.True(kit.Server.QueueRefusals > 0);

        // Once queues open, all four recover via their own existing retry paths.
        kit.Link(kit.Server, a).QueuedBytes = 0;
        kit.Link(kit.Server, b).QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => ownerAnswer.HasValue && credited.Count == 1 && holdOutcomes.Any(o => o.Kind == HoldOutcomeKind.Committed), 3));
    }
}

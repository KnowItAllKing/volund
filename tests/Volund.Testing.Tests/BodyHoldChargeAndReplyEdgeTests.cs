using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Edge cases of receipt retries, non-claim latch answer keeping, and PayerCharged across ending paths.
public partial class BodyHoldTests
{
    [Fact]
    public void ReceiptEndedRetriesAreNotKeptInTheReplyReserve()
    {
        var s = new Setup();
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        s.Paying = () => toPayer.QueuedBytes = 10240;
        s.Request(1);
        // Wait for the hold to commit and end while the queue stays full: 1 Committed + 1 Ended kept.
        Assert.True(s.Kit.RunUntil(() => s.Kit.Server.Protocol.KeptCount == 2, 6));
        long refusalsBefore = s.Kit.Server.QueueRefusals;
        // Let several 1-second receipt retries fire while the queue stays full.
        s.Kit.RunUntil(() => false, 3.5f);
        Assert.True(s.Kit.Server.Protocol.KeptCount <= 2);
        Assert.True(s.Kit.Server.QueueRefusals > refusalsBefore);
    }

    [Fact]
    public void NonClaimLatchAnswersWithZeroRemainingAreStillKeptUnderCongestion()
    {
        var kit = new NetKit(1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 1 && client.Ready.Count > 0, 2));
        Assert.True(kit.RunUntilServerHasCharacter(client));
        var recSource = new Source("example.nonclaim", "records");
        var options = new RecordOptions { ClientLatchKeys = new[] { "gate" } };
        using var server = kit.Server.Records(recSource, options);
        using var scope = client.Records(recSource, options);

        // Permanently latch the key first so the client's request produces AlreadyLatched (remaining == 0).
        Assert.Equal(LatchState.Latched, server.TryLatch("gate", 1).State);
        var toClient = kit.Link(kit.Server, client);
        toClient.QueuedBytes = 10240;

        LatchAnswer? answer = null;
        scope.RequestLatch("gate", 10, a => answer = a);
        Assert.True(kit.RunUntil(() => kit.Server.Protocol.KeptCount == 1, 2));
        toClient.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => answer.HasValue, 2));
        Assert.Equal(LatchState.AlreadyLatched, answer!.Value.State);
    }

    [Fact]
    public void PayerChargedMatchesChargeBoundaryOnServiceStopAndRelease()
    {
        var s = new Setup();
        var endings = new List<HoldEnding>();
        s.ServerScope.OperationEnded += endings.Add;
        s.Start();

        // Stop the server's hold service while the hold is running: PayerCharged must remain true.
        s.Kit.Server.StopHolds();
        var stopped = Assert.Single(endings);
        Assert.Equal("Body hold service stopped", stopped.Reason);
        Assert.True(stopped.PaymentConfirmed);
        Assert.True(stopped.DriveGrantSent);
        Assert.True(stopped.PayerCharged);

        // Now test starting-phase stop: PayerCharged must be false.
        var s2 = new Setup();
        var endings2 = new List<HoldEnding>();
        s2.ServerScope.OperationEnded += endings2.Add;
        s2.Paying = () => s2.Kit.Link(s2.Owner, s2.Kit.Server).Hold();
        s2.Request(5);
        Assert.True(s2.Kit.RunUntil(() => s2.Debits == 1, 3));
        s2.Kit.RunUntil(() => false, .3f);
        s2.Kit.Server.StopHolds();
        var startingStop = Assert.Single(endings2);
        Assert.True(startingStop.PaymentConfirmed);
        Assert.False(startingStop.PayerCharged);
    }
}

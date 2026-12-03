using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// A disposed scope drains before it closes. Until it has, IsClosing is true and registering the same source again is
// refused with a message that says so, leaving nothing behind. The window is bounded in each role, also with no server.
public partial class BodyHoldTests
{
    private static void RefusedWhileClosing(KitMachine machine)
    {
        Assert.True(machine.Holds.IsClosing(Source));
        Assert.True(machine.Holds.IsClosing(new Source(Source.PluginGuid, Source.Name, 5)));
        Assert.False(machine.Holds.IsClosing(new Source(Source.PluginGuid, "other")));
        var service = machine.Holds.Service;
        int scopes = service.ScopeCount, channels = machine.Protocol.ChannelCount;
        double longest = service.LongestConfirm;
        var e = Assert.Throws<ArgumentException>(() => machine.Holds.Register(Source, new Rules { ConfirmSeconds = longest + 5 }));
        Assert.Equal($"A body hold scope for {Source.PluginGuid}/{Source.Name} was disposed and is still closing; " +
            "register again once BodyHolds.IsClosing(source) is false. (Parameter 'source')", e.Message);
        Assert.Equal((scopes, channels, longest), (service.ScopeCount, machine.Protocol.ChannelCount, service.LongestConfirm));
    }

    // On the server: an ended operation's clear waits for the owner's acknowledgement. With the acknowledgement held
    // back, the scope closes max(MaxSeconds, C) after the dispose, and then the source registers again.
    [Fact]
    public void AServerScopeClosesOnceItsClearsLapseAndThenRegistersAgain()
    {
        var s = new Setup();
        s.Start();
        s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        double disposed = s.Kit.Elapsed;
        s.ServerScope.Dispose();
        RefusedWhileClosing(s.Kit.Server);
        Assert.True(s.Kit.RunUntil(() => !s.Kit.Server.Holds.IsClosing(Source), 62));
        // max(MaxSeconds, C) at the defaults: 60 seconds.
        Assert.InRange(s.Kit.Elapsed - disposed, 59.9, 60.1);
        var again = s.Kit.Server.Holds.Register(Source, new Rules());
        Assert.False(s.Kit.Server.Holds.IsClosing(Source));
        // A live scope for the same source is refused as a duplicate, with nothing left behind either.
        var duplicate = Assert.Throws<ArgumentException>(() => s.Kit.Server.Holds.Register(Source, new Rules()));
        Assert.Contains("is already registered on this machine", duplicate.Message);
        again.Dispose();
    }

    // With the owner's acknowledgement arriving, the server scope closes in about a round trip.
    [Fact]
    public void AServerScopeClosesInARoundTripWhenTheClearIsAcknowledged()
    {
        var s = new Setup();
        s.Start();
        double disposed = s.Kit.Elapsed;
        s.ServerScope.Dispose();
        Assert.True(s.Kit.Server.Holds.IsClosing(Source));
        Assert.True(s.Kit.RunUntil(() => !s.Kit.Server.Holds.IsClosing(Source), 2));
        Assert.True(s.Kit.Elapsed - disposed < .5);
        s.Kit.Server.Holds.Register(Source, new Rules());
    }

    // On a payer: a ticket the server has not answered keeps the scope closing until its bound, 3P + C for an unpaid
    // request; then the source registers again.
    [Fact]
    public void APayerScopeClosesOnceItsTicketsEndAndThenRegistersAgain()
    {
        var s = new Setup();
        s.Kit.Link(s.Payer, s.Kit.Server).Hold();
        double requested = s.Kit.Elapsed;
        s.Request();
        s.PayerScope.Dispose();
        RefusedWhileClosing(s.Payer);
        Assert.True(s.Kit.RunUntil(() => !s.Payer.Holds.IsClosing(Source), 6));
        Assert.InRange(s.Kit.Elapsed - requested, 4.9, 5.1);
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
        Assert.Equal((0, 0), (s.Debits, s.Refunds));
        s.Payer.Holds.Register(Source, new Rules());
    }

    // A committed ticket whose server connection is gone, here with no world loaded at all: it ends locally as Ended,
    // charge kept, once the hold must have ended on the server (the world seconds it had left at commit plus C), and no
    // world member is touched on the way. A late answer from the server after that changes nothing.
    [Fact]
    public void ACommittedTicketWithNoServerEndsAtItsBoundWithTheChargeKept()
    {
        var s = new Setup();
        var ticket = s.Start();
        double committed = s.Kit.Elapsed;
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 15));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal("Server connection ended", s.Results[1].Reason);
        Assert.InRange(s.Kit.Elapsed - committed, 11.8, 12.1);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));

        s.Payer.WorldGone = false;
        s.Kit.Connect(s.Payer);
        Assert.True(s.Kit.RunUntil(() => s.Payer.Ready.Count > 0, 3));
        var server = s.Payer.Protocol.Connection(s.Payer.Protocol.Server);
        foreach (var op in new[] { HoldOp.Ended, HoldOp.Missing, HoldOp.Committed, HoldOp.Aborted })
        {
            var late = new HoldFrame { Op = op, Id = ticket.Id, Receipt = Guid.Empty, Target = s.Body.Key,
                Session = s.Payer.Protocol.Server, WorldUid = s.Kit.WorldUid };
            s.PayerScope.Receive(server, true, late);
        }
        s.Kit.RunUntil(() => false, 2);
        Assert.Equal(2, s.Outcomes.Count);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }

    // Joining a server with a different peer ID before that bound: the old server is gone for good, so the ticket ends
    // at once, charge kept. (The kit's restarted server takes a new peer ID.)
    [Fact]
    public void ACommittedTicketEndsAtOnceOnJoiningADifferentServer()
    {
        var s = new Setup();
        s.Start();
        long before = s.Kit.Server.Peer;
        s.Kit.RestartServer();
        Assert.NotEqual(before, s.Kit.Server.Peer);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 1));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }

    // A payer scope disposed while it holds a committed ticket and has no server: it closes within the same bound, and
    // IsClosing turns false then. This is the path a consumer's session change takes.
    [Fact]
    public void APayerScopeDisposedWithNoServerClosesWithinTheCommittedBound()
    {
        var s = new Setup();
        s.Start();
        double committed = s.Kit.Elapsed;
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;
        s.PayerScope.Dispose();
        Assert.True(s.Payer.Holds.IsClosing(Source));
        Assert.True(s.Kit.RunUntil(() => !s.Payer.Holds.IsClosing(Source), 15));
        Assert.InRange(s.Kit.Elapsed - committed, 11.8, 12.1);
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
        s.Payer.WorldGone = false;
        s.Payer.Holds.Register(Source, new Rules());
    }

    // A rejoin to the same server before the bound leaves the decision to the server's answer, as before.
    [Fact]
    public void ACommittedTicketRejoiningTheSameServerHearsTheServer()
    {
        var s = new Setup();
        s.Start();
        s.Kit.Disconnect(s.Payer);
        s.Kit.RunUntil(() => false, 1);
        s.Kit.Connect(s.Payer);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 15));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.NotEqual("Server connection ended", s.Results[1].Reason);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }
    // Connected to the same server, whose scope has closed without the payer hearing its ending: the server answers
    // nothing for that hold any more, so the committed ticket ends one confirmation after the no-server bound, charge kept.
    [Fact]
    public void ACommittedTicketEndsWhenItsServerNoLongerAnswers()
    {
        var s = new Setup();
        s.Start();
        double committed = s.Kit.Elapsed;
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        toPayer.QueuedBytes = 10240;
        s.ServerScope.Dispose();
        Assert.True(s.Kit.RunUntil(() => !s.Kit.Server.Holds.IsClosing(Source), 8));
        toPayer.QueuedBytes = 0;
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 20));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal("No ending heard from the server", s.Results[1].Reason);
        Assert.InRange(s.Kit.Elapsed - committed, 13.8, 14.2);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
    }
}

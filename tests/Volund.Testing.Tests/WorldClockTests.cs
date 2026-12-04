using Volund.Contracts;
using Volund.Testing;

namespace Volund.Testing.Tests;

public class WorldClockTests
{
    [Fact]
    public void SlotsMatchFixedByteVectors()
    {
        Assert.Equal(0x12398e96d3959659UL, Schedule.Slot(0, "", 0));
        Assert.Equal(0x2bcd06199ea0241eUL, Schedule.Slot(42, "period", 17));
        Assert.Equal(0x93687c7b2b63608cUL, Schedule.Slot(-1, "é\0🌦", -42));
        Assert.Equal(0x5ac97273ce7fcb48UL, Schedule.Slot(int.MinValue, "\ud800", long.MinValue));
        Assert.Equal(0x431140a902afea36UL, Schedule.Slot(int.MaxValue, "e\u0301", long.MaxValue));
        Assert.Equal(0xe0fcb2a7d9569ab1UL, Schedule.Slot(1, " MiXeD ", -1));
        Assert.Throws<ArgumentNullException>(() => Schedule.Slot(0, null, 0));
    }

    // The game saves its clock with the world and reads it back on load, so a crash or a restored backup steps world
    // time back; an orderly restart saves first and continues.
    [Fact]
    public void ACrashOrRestoreStepsWorldTimeBackToTheSavedClock()
    {
        var kit = new NetKit(1);
        var client = kit.Clients[0];
        kit.RunUntil(() => false, 3);
        int early = kit.SaveWorld();
        double earlyTime = kit.WorldTime;
        kit.RunUntil(() => false, 5);
        kit.SaveWorld();
        double savedTime = kit.WorldTime;
        kit.RunUntil(() => false, 7);
        double before = kit.WorldTime;
        kit.CrashServer();
        Assert.Equal(savedTime, kit.WorldTime);
        Assert.True(kit.WorldTime < before - 6);
        Assert.Equal(savedTime, kit.Server.Clock.RawNow);
        // A client follows the server's clock once it hears it again.
        Assert.True(kit.RunUntil(() => client.Clock.RawNow is double t && t < before, 5));
        kit.RunUntil(() => false, 2);
        double running = kit.WorldTime;
        kit.RestartServer();
        Assert.Equal(running, kit.WorldTime);
        kit.RestoreBackup(early);
        Assert.Equal(earlyTime, kit.WorldTime);
    }

    [Fact]
    public void SmallCorrectionsHoldAndJumpsReportPreviousPublishedTimeOnce()
    {
        var kit = new NetKit(0);
        var clock = kit.Server.Clock;
        var jumps = new List<(double, double)>();
        clock.Jumped += jumps.Add;
        kit.JumpWorldTime(5);
        kit.JumpWorldTime(-4);
        Assert.Equal(1, clock.RawNow);
        Assert.Equal(5, clock.Now);
        kit.JumpWorldTime(3);
        Assert.Equal(5, clock.Now);
        kit.JumpWorldTime(-5);
        Assert.Equal(-1, clock.Now);
        kit.JumpWorldTime(5.5);
        kit.JumpWorldTime(0);
        clock.Update();
        Assert.Equal(new[] { (5d, -1d), (-1d, 4.5d) }, jumps);
        kit.JumpWorldTime(-1);
        kit.JumpWorldTime(2);
        Assert.Equal(5.5, clock.Now);
        Assert.Equal(2, jumps.Count);
    }

    [Fact]
    public void InputsBecomeValidSeparatelyAndRelogStartsANewClock()
    {
        var kit = new NetKit(1, options: new NetKitOptions { WorldSeed = 0, WorldUid = 0 });
        var client = kit.Clients[0];
        var clock = client.Clock;
        var ready = new List<bool>();
        var jumps = new List<(double, double)>();
        clock.ReadyChanged += ready.Add;
        clock.Jumped += jumps.Add;
        clock.SetEnvironment(1800);
        Assert.Null(clock.Now);
        Assert.Null(clock.Seed);
        Assert.Null(clock.WorldUid);
        Assert.Equal(1800, clock.DayLength);
        Assert.True(kit.RunUntil(() => clock.Ready, 2));
        Assert.Equal(0, clock.Seed);
        Assert.Equal(0, clock.WorldUid);
        clock.SetEnvironment(null);
        Assert.NotNull(clock.RawNow);
        Assert.False(clock.Ready);
        clock.SetEnvironment(0);
        Assert.Equal(0, clock.DayLength);
        Assert.False(clock.Ready);
        clock.SetEnvironment(1900);
        Assert.Equal(1900, clock.DayLength);
        kit.Disconnect(client);
        Assert.Null(clock.RawNow);
        Assert.Null(clock.WorldUid);
        Assert.Null(clock.Seed);
        Assert.Null(clock.DayLength);
        client.ClockOffset = -300;
        kit.Connect(client);
        clock.SetEnvironment(2400);
        Assert.True(kit.RunUntil(() => clock.Ready, 2));
        Assert.Empty(jumps);
        Assert.True(clock.Now < 0);
        Assert.Equal(new[] { true, false, true, false, true }, ready);
    }

    [Fact]
    public void CorrectionsDuringAHandlerArriveInOrderWithoutReentry()
    {
        var kit = new NetKit(0);
        var clock = kit.Server.Clock;
        var events = new List<(double, double)>();
        bool inside = false;
        bool nested = false;
        clock.Jumped += change =>
        {
            nested |= inside;
            inside = true;
            events.Add(change);
            if (change.New == 10)
            {
                kit.JumpWorldTime(-9);
                kit.JumpWorldTime(20);
            }
            inside = false;
        };
        kit.JumpWorldTime(10);
        clock.Update();
        Assert.Equal(new[] { (0d, 10d), (10d, 1d), (1d, 21d) }, events);
        Assert.False(nested);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void NativePeerInfoSuppliesClockRegardlessOfServerProtocol(int version)
    {
        var kit = new NetKit(1, options: new NetKitOptions { ServerVersion = version });
        var client = kit.Clients[0];
        client.Clock.SetEnvironment(1234);
        Assert.True(kit.RunUntil(() => client.Clock.Ready, 1));
        Assert.True(client.Connected);
        Assert.NotNull(client.Clock.Now);
        Assert.Equal(1234, client.Clock.DayLength);
    }

    [Fact]
    public void ClientsCanStraddleABoundaryAndAgreeOnEitherSlot()
    {
        var kit = new NetKit(2, options: new NetKitOptions { WorldSeed = -2026 });
        foreach (var client in kit.Clients) client.Clock.SetEnvironment(100);
        Assert.True(kit.RunUntil(() => kit.Clients.All(c => c.Clock.Ready), 1));
        kit.JumpWorldTime(198 - kit.WorldTime);
        kit.Clients[0].ClockOffset = -1;
        kit.Clients[1].ClockOffset = 1;
        kit.Step(2);
        Assert.Equal(-2026, kit.Clients[0].Clock.Seed);
        var a = kit.Clients[0].Clock;
        var b = kit.Clients[1].Clock;
        Assert.Equal(1, Math.Floor(a.Now.Value / a.DayLength.Value));
        Assert.Equal(2, Math.Floor(b.Now.Value / b.DayLength.Value));
        foreach (long index in new[] { 1L, 2L })
            Assert.Equal(Schedule.Slot(a.Seed.Value, "day", index), Schedule.Slot(b.Seed.Value, "day", index));
    }

    [Fact]
    public void ServerCallsInRankOrderAndAppliesEarliestFiniteBound()
    {
        var kit = new NetKit(1);
        kit.JumpWorldTime(100);
        var clock = kit.Server.Clock;
        var order = new List<string>();
        using var late = clock.Limit(new Source("z", "late", 10), now =>
        {
            Assert.Equal(100, now);
            order.Add("late");
            return 900;
        });
        using var early = clock.Limit(new Source("b", "early"), _ => { order.Add("early"); return 170; });
        clock.Limit(new Source("a", "failed"), _ => { order.Add("failed"); throw new Exception(); });
        clock.Limit(new Source("c", "abstain"), _ => null);
        clock.Limit(new Source("d", "invalid"), _ => double.NaN);
        Assert.Equal(170, clock.SkipTarget(800));
        Assert.Equal(new[] { "late", "failed", "early" }, order);
        order.Clear();
        early.Dispose();
        Assert.Equal(800, clock.SkipTarget(800));
        Assert.Equal(new[] { "late" }, order);
        clock.Limit(new Source("b", "past"), _ => 10);
        Assert.Equal(100, clock.SkipTarget(800));
        Assert.Equal(90, clock.SkipTarget(90));
        bool invoked = false;
        kit.Clients[0].Clock.SetEnvironment(1800);
        Assert.True(kit.RunUntil(() => kit.Clients[0].Clock.Ready, 2));
        Assert.NotNull(kit.Clients[0].Clock.Limit(new Source("a", "local"), _ => { invoked = true; return 200; }));
        Assert.Equal(800, kit.Clients[0].Clock.SkipTarget(800));
        Assert.False(invoked);
    }
}

using Volund.Control;
using Volund.Net;
using Volund.Contracts;

namespace Volund.Testing.Tests;

public class WorldClockCorrectionTests
{
    [Fact]
    public void ClientTicksWhileServerTimeMessagesAreHeld()
    {
        var kit = new NetKit(1);
        var client = kit.Clients.Single();
        kit.Step();
        double start = client.Clock.RawNow.Value;
        kit.Link(kit.Server, client).Hold();
        kit.JumpWorldTime(100);
        kit.Step(1);
        Assert.Equal(start + 1, client.Clock.RawNow.Value);
    }

    [Fact]
    public void JitteredTimeMessagesArriveInSendOrder()
    {
        var kit = new NetKit(1, seed: 1);
        var client = kit.Clients.Single();
        kit.Step();
        kit.Link(kit.Server, client).Jitter = 12;
        var received = new List<double>();
        client.Clock.Jumped += sample => received.Add(sample.New);
        // Each two-second sample carries a distinct large advance. Jitter spans six send intervals.
        for (int sample = 0; sample < 40; sample++)
        {
            kit.JumpWorldTime(1000);
            for (int frame = 0; frame < 8; frame++) kit.Step(.25f);
        }
        for (int frame = 0; frame < 48; frame++) kit.Step(.25f);
        var stamps = received.Select(time => (int)(time / 1000)).Distinct().ToArray();
        Assert.Equal(Enumerable.Range(1, 40), stamps);
        // Distinct alone would hide a late repeat of an already received stamp.
        Assert.True(received.Zip(received.Skip(1), (a, b) => b >= a).All(inOrder => inOrder));
    }

    [Fact]
    public void ClientSleepFlagIsNullOutsideAdmission()
    {
        var kit = new NetKit(1);
        var client = kit.Clients.Single();
        Assert.Null(client.Clock.Active);
        kit.Step();
        Assert.False(client.Clock.Active);
        kit.Disconnect(client);
        Assert.Null(client.Clock.Active);
    }

    [Fact]
    public void RestartDropsServerClockHistoryCallbacksAndLimits()
    {
        var kit = new NetKit(0);
        var clock = kit.Server.Clock;
        clock.SetEnvironment(1800);
        kit.JumpWorldTime(100);
        kit.Step();
        var events = new List<string>();
        var source = new Source("mod", "wake");
        using var oldLimit = clock.Limit(source, _ => 120);
        Assert.Equal(120, clock.SkipTarget(800));
        clock.ReadyChanged += ready => events.Add("old " + ready);
        clock.Jumped += _ => events.Add("old jump");
        kit.JumpWorldTime(10);
        kit.JumpWorldTime(-2);
        Assert.True(clock.Now > clock.RawNow);

        kit.ServerStarted += server =>
        {
            Assert.Null(server.Clock.Now);
            Assert.Null(server.Clock.LastSkipTarget);
            server.Clock.ReadyChanged += ready => events.Add("new " + ready);
            server.Clock.Jumped += _ => events.Add("new jump");
            server.Clock.Limit(source, _ => 180);
        };
        kit.RestartServer();
        oldLimit.Dispose();
        Assert.Equal(kit.WorldTime, clock.Now);
        Assert.Equal(180, clock.SkipTarget(800));
        clock.Update();
        Assert.Equal(new[] { "old False", "new True" }, events);
        kit.Step();
        kit.JumpWorldTime(30);
        clock.Update();
        Assert.Equal(new[] { "old False", "new True", "new jump" }, events);
    }

    [Fact]
    public void SequentialIndicesSeedsAndSimilarKeysMixAcrossAllBits()
    {
        const int count = 8192;
        var bits = new int[3, 64];
        var residues = new int[16];
        var sameAtLag = new int[5];
        var history = new ulong[count];
        for (int i = 0; i < count; ++i)
        {
            ulong h = history[i] = Schedule.Slot(123456789, "example.weather", i);
            residues[h % 16]++;
            for (int k = 1; k <= 4; ++k)
            {
                int period = 1 << k;
                if (i >= period && ((h ^ history[i - period]) % (ulong)period) == 0) sameAtLag[k]++;
            }
            ulong seedDiff = h ^ Schedule.Slot(123456790, "example.weather", i);
            ulong keyDiff = h ^ Schedule.Slot(123456789, "example.weathes", i);
            for (int bit = 0; bit < 64; bit++)
            {
                bits[0, bit] += (int)((h >> bit) & 1);
                bits[1, bit] += (int)((seedDiff >> bit) & 1);
                bits[2, bit] += (int)((keyDiff >> bit) & 1);
            }
        }
        foreach (int n in bits) Assert.InRange(n, count * .46, count * .54);
        foreach (int n in residues) Assert.InRange(n, 400, 620);
        for (int k = 1; k <= 4; ++k)
            Assert.InRange(sameAtLag[k], count * .85 / (1 << k), count * 1.15 / (1 << k));
    }

    [Fact]
    public void ForwardThresholdUsesRawAndAccumulatedLeadStaysBelowFive()
    {
        var kit = new NetKit(0);
        var clock = kit.Server.Clock;
        var jumps = new List<(double, double)>();
        clock.Jumped += jumps.Add;
        kit.JumpWorldTime(-3);
        kit.JumpWorldTime(6);
        kit.JumpWorldTime(-2);
        kit.JumpWorldTime(-3);
        Assert.Equal(-2, clock.Now);
        Assert.Empty(jumps);
        clock.Update();
        Assert.Equal(new[] { (0d, 3d), (3d, -2d) }, jumps);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonfiniteSamplesLoseReadinessThenRecover(double invalid)
    {
        var kit = new NetKit(1);
        var client = kit.Clients.Single();
        client.Clock.SetEnvironment(100);
        kit.Step();
        Assert.True(client.Clock.Ready);
        client.ClockOffset = invalid;
        Assert.Null(client.Clock.Now);
        Assert.Null(client.Clock.RawNow);
        Assert.False(client.Clock.Ready);
        client.ClockOffset = 4;
        Assert.True(client.Clock.Ready);
        Assert.Equal(client.ClientSeconds + 4, client.Clock.Now);
    }

    [Fact]
    public void NotificationsSnapshotSubscribersAndWaitForUpdateOutsideCallbacks()
    {
        var warnings = new List<string>();
        var guard = new CallbackGuard(warnings.Add);
        var state = new ClockState(guard, warnings.Add);
        var events = new List<string>();
        Action<bool> duplicate = _ => events.Add("duplicate");
        state.Readiness.Add(duplicate);
        state.Readiness.Add(duplicate);
        state.Readiness.Remove(duplicate);
        state.Readiness.Add(_ => { events.Add("ready"); state.Readiness.Add(duplicate); });
        state.Readiness.Add(_ => throw new Exception("notification failed"));
        state.Jumps.Add(_ => events.Add("jump"));
        state.Observe(0, 3, 5, -10);
        Assert.False(state.Ready);
        state.Observe(20, 3, 5, 100);
        var callback = new ConsumerAction<int>(_ =>
        {
            state.Deliver();
            events.Add("callback ended");
        });
        callback.Notify(guard, 0, out string error);
        Assert.Null(error);
        Assert.Equal(new[] { "callback ended", "duplicate", "ready", "jump" }, events);
        Assert.Contains(warnings, s => s.Contains("notification failed"));
        guard.RequestShutdown(() => { });
        state.Observe(50, 3, 5, 100);
        state.Deliver();
        Assert.Equal(4, events.Count);
    }

    [Fact]
    public void SkipRequestsFromJumpAndMessageCallbacksApplyAfterReturn()
    {
        var kit = new NetKit(0);
        var clock = kit.Server.Clock;
        var calls = new List<string>();
        clock.Limit(new Source("a","limit"), _ => { calls.Add("limit"); return 150; });
        void Request()
        {
            calls.Add("enter");
            kit.StartSleepSkip(800);
            calls.Add("exit");
        }
        clock.Jumped += _ => Request();
        kit.JumpWorldTime(10);
        clock.Update();
        Assert.Equal(150, clock.LastSkipTarget);
        using var channel = kit.Server.Open(new Source("test","sleep"), 1, _ => Request());
        channel.ToServer(new byte[] { 1 });
        kit.Step();
        kit.Step();
        Assert.Equal(new[] { "enter","exit","limit","enter","exit","limit" }, calls);
        Assert.Equal(150, clock.LastSkipTarget);
        // An independent preview cannot change the target of the active skip.
        clock.SkipTarget(120);
        Assert.True(kit.RunUntil(() => clock.Active == false, 12));
        Assert.Equal(150, kit.WorldTime);
    }

    [Fact]
    public void ShutdownRefusesLimitsAndDropsNewRegistrations()
    {
        var warnings = new List<string>();
        var guard = new CallbackGuard(warnings.Add);
        var limits = new SkipLimits(guard, warnings.Add);
        int calls = 0;
        using var first = limits.Add(new Source("a","stop"), _ =>
        {
            guard.RequestShutdown(() => { });
            return 200;
        });
        limits.Add(new Source("b","later"), _ => { calls++; return 300; });
        double result = 0;
        limits.Request(100, 800, v => result = v);
        Assert.Equal(800, result);
        Assert.Equal(0, calls);
        first.Dispose();
        limits.Request(100, 700, v => result = v);
        Assert.Equal(700, result);
        Assert.Equal(0, calls);
        limits.Add(new Source("c","rejected"), _ => 110);
        guard.Reopen();
        limits.Request(100, 800, v => result = v);
        Assert.Equal(300, result);
        Assert.Contains(warnings, s => s.Contains("could not be applied"));
    }

    [Fact]
    public void LimitWarningsNameSourcesAndLimitsUseRawStart()
    {
        var kit = new NetKit(0);
        var clock = kit.Server.Clock;
        kit.JumpWorldTime(-3);
        Assert.Equal(0, clock.Now);
        var key = new Source("a","rule");
        double? seen = null;
        Assert.Throws<ArgumentException>(() => clock.Limit(default, _ => 10));
        clock.Limit(key, t => { seen = t; return double.NegativeInfinity; });
        clock.Limit(key, _ => 100);
        clock.Limit(new Source("b","broken"), _ => throw new Exception("broken rule"));
        Assert.Equal(800, clock.SkipTarget(800));
        Assert.Equal(-3, seen);
        Assert.Contains(kit.Trace, e => e.Data.Contains("Duplicate sleep limit a/rule"));
        Assert.Contains(kit.Trace, e => e.Data.Contains("Removed sleep limit b/broken"));
    }

    [Fact]
    public void ClientsCatchUpAcrossSleepSlotsFromDelayedTimeMessages()
    {
        var kit = new NetKit(2);
        foreach (var c in kit.Clients) c.Clock.SetEnvironment(10);
        var link = kit.Link(kit.Server, kit.Clients[1]);
        link.Delay = .3;
        link.Jitter = .1;
        kit.Step();
        int hostJumps = 0;
        kit.Server.Clock.Jumped += _ => hostJumps++;
        var seen = kit.Clients.Select(_ => new List<long> { 0 }).ToArray();
        var jumps = new int[2];
        var slept = new bool[2];
        for (int i = 0; i < 2; i++)
        {
            int client = i;
            kit.Clients[i].Clock.Jumped += _ => jumps[client]++;
        }
        kit.StartSleepSkip(600);
        double largestLag = 0;
        for (int frame = 0; frame < 800; ++frame)
        {
            kit.Step();
            for (int i = 0; i < 2; i++)
            {
                var clock = kit.Clients[i].Clock;
                slept[i] |= clock.Active == true;
                largestLag = Math.Max(largestLag, kit.WorldTime - clock.RawNow.Value);
                long index = (long)(clock.Now.Value / clock.DayLength.Value);
                for (long slot = seen[i][^1] + 1; slot <= index; slot++) seen[i].Add(slot);
            }
        }
        Assert.Equal(0, hostJumps);
        Assert.True(largestLag > 50);
        Assert.All(jumps, n => Assert.True(n > 1));
        Assert.All(slept, Assert.True);
        Assert.All(kit.Clients, c => Assert.False(c.Clock.Active));
        Assert.All(seen, slots => Assert.Equal(Enumerable.Range(0, 61).Select(i => (long)i), slots));
    }
}

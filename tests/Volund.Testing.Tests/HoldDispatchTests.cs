using Volund.Contracts;
using Volund.Net;

namespace Volund.Tests;

public class HoldDispatchTests
{
    [Theory]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(103)]
    public void DispatchIsFairAndBoundedAcrossResends(int count)
    {
        var dispatch = new HoldDispatch();
        var owner = new PeerConnection(1, 1, new object());
        var history = new List<(int Tick, uint Id)>();
        for (uint i = 1; i <= count; i++) dispatch.Track(new ObjectKey(1, i), owner, 0, .5);
        for (int tick = 0; tick <= 700; tick++)
        {
            dispatch.Tick(tick / 100d, (_, key, remote) =>
            {
                Assert.Equal(owner, remote);
                history.Add((tick, key.Id));
                return true;
            });
            Assert.InRange(history.Count(x => x.Tick > tick - 100), 0, 50);
        }
        Assert.Equal(Enumerable.Range(1, count).Select(i => (uint)i), history.Take(count).Select(p => p.Id));
        foreach (var target in history.GroupBy(p => p.Id))
        {
            var ticks = target.Select(p => p.Tick).ToArray();
            Assert.True(ticks.Length >= 3);
            foreach (var gap in ticks.Zip(ticks.Skip(1), (a, b) => b - a))
                Assert.InRange(gap, 50, count <= 25 ? 50 : 100 * (int)Math.Ceiling(count / 50d) + 1);
        }
    }

    [Fact]
    public void ChangedConnectionIsEligibleImmediatelyAndHasItsOwnBudget()
    {
        var dispatch = new HoldDispatch();
        var scope = new object();
        var first = new PeerConnection(7, 1, scope);
        var second = new PeerConnection(7, 2, scope);
        for (uint i = 1; i <= 51; i++) dispatch.Track(new ObjectKey(1, i), first, 0, 2);
        int sent = 0;
        dispatch.Tick(0, (_, _, _) => { sent++; return true; });
        Assert.Equal(50, sent);
        var target = new ObjectKey(1, 1);
        dispatch.Track(target, second, .01, 2);
        dispatch.Tick(.01, (_, key, peer) => { Assert.Equal(target, key); Assert.Equal(second, peer); sent++; return true; });
        Assert.Equal(51, sent);
        dispatch.Refresh(target, first, .02);
        dispatch.Tick(.02, (_, _, _) => throw new InvalidOperationException());
        dispatch.Forget(target);
        dispatch.Refresh(target, second, .03);
        dispatch.Tick(.03, (_, _, _) => throw new InvalidOperationException());
    }
}

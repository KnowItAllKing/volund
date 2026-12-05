using Volund;
using Volund.Control;

namespace Volund.Tests
{
    public class ShutdownAndWalkCacheTests
    {
        private static readonly object Player = new object();

        [Fact]
        public void ARegistrationRequestedAfterShutdownInTheSameCallbackIsDropped()
        {
            var guard = new CallbackGuard(null);
            var set = new List<string>();
            var dropped = new List<string>();
            var callback = new ConsumerAction<int>(_ =>
            {
                guard.DeferRegistration(() => set.Add("before"), () => dropped.Add("before"));
                guard.RequestShutdown(() => set.Clear());
                guard.DeferRegistration(() => set.Add("after"), () => dropped.Add("after"));
                Assert.Empty(set);
            });
            Assert.False(callback.Call<object>(guard, 0, null, null, out _));
            Assert.Empty(set);
            Assert.Equal(new[] { "after", "before" }, dropped);
            guard.DeferRegistration(() => set.Add("later"), () => dropped.Add("later"));
            Assert.Empty(set);
            guard.Reopen();
            guard.DeferRegistration(() => set.Add("reopened"));
            Assert.Equal(new[] { "reopened" }, set);
        }

        [Fact]
        public void RepeatedShutdownRequestsAreOneTeardown()
        {
            var guard = new CallbackGuard(null);
            int teardowns = 0;
            var callback = new ConsumerAction<int>(_ =>
            {
                guard.RequestShutdown(() => teardowns++);
                guard.RequestShutdown(() => teardowns++);
            });
            callback.Call<object>(guard, 0, null, null, out _);
            guard.RequestShutdown(() => teardowns++);
            Assert.Equal(1, teardowns);
            guard.Reopen();
            guard.RequestShutdown(() => teardowns++);
            Assert.Equal(2, teardowns);
        }

        [Fact]
        public void MeasuringALeaseWhosePlayerIsGoneEndsItWithoutMeasuring()
        {
            bool alive = true;
            var ends = new List<MotionEnd>();
            var a = new MotionArbiter((l, r, s) => { }, null) { Authority = s => alive ? (MotionEnd?)null : MotionEnd.WorldLeft };
            a.TryStart(Player, new Source("mod", "x"), ends.Add, null, out LeaseCore lease);
            int measured = 0;
            Assert.True(a.TryMeasure(lease, l => { measured++; return true; }));
            alive = false;
            Assert.False(a.TryMeasure(lease, l => { measured++; return true; }));
            Assert.Equal(1, measured);
            Assert.False(lease.IsActive);
            Assert.Equal(new[] { MotionEnd.WorldLeft }, ends);
        }

        [Fact]
        public void MeasuringFromInsideACallbackDoesNothing()
        {
            var a = new MotionArbiter((l, r, s) => { }, null);
            a.TryStart(Player, new Source("mod", "x"), _ => { }, null, out LeaseCore lease);
            bool inner = true;
            int measured = 0;
            var callback = new ConsumerAction<int>(_ => inner = a.TryMeasure(lease, l => { measured++; return true; }));
            callback.Call<object>(a.Guard, 0, null, null, out _);
            Assert.False(inner);
            Assert.Equal(0, measured);
            Assert.True(lease.IsActive);
        }

        private sealed class Body
        {
        }

        [Fact]
        public void ASourceRegisteredDuringSamplingDoesNotCostThatTicksWind()
        {
            var cache = new WalkCache<Body, string, float>();
            var player = new Body();
            cache.EnsureCapacity(1);
            Assert.True(cache.Sample(player, 1.0, new[] { "gust" }, (string s, out float v) =>
            {
                cache.EnsureCapacity(2);
                v = 3f;
                return true;
            }));
            Assert.True(cache.Take(player, 1.0, out string[] sources, out float[] values));
            Assert.Equal(new[] { "gust" }, sources);
            Assert.Equal(3f, values[0]);
            Assert.False(cache.Take(player, 1.0, out _, out _));
        }

        [Fact]
        public void AFailedDecisionStopsSamplingAndCachesNothing()
        {
            var cache = new WalkCache<Body, string, float>();
            var player = new Body();
            cache.EnsureCapacity(2);
            var asked = new List<string>();
            Assert.False(cache.Sample(player, 2.0, new[] { "a", "b" }, (string s, out float v) =>
            {
                asked.Add(s);
                v = 1f;
                return false;
            }));
            Assert.Equal(new[] { "a" }, asked);
            Assert.False(cache.Take(player, 2.0, out _, out _));
        }

        [Fact]
        public void TheCacheIsOnlyForItsPlayerAndTick()
        {
            var cache = new WalkCache<Body, string, float>();
            Body player = new Body(), other = new Body();
            cache.EnsureCapacity(1);
            cache.Sample(player, 3.0, new[] { "a" }, (string s, out float v) => { v = 1f; return true; });
            Assert.False(cache.Take(other, 3.0, out _, out _));
            Assert.False(cache.Take(player, 3.02, out _, out _));
            Assert.True(cache.Take(player, 3.0, out _, out _));
        }

        [Fact]
        public void AFaultInSamplingLetsAnOwnedPlayerWalkWithoutWind()
        {
            var cache = new WalkCache<Body, string, float>();
            var player = new Body();
            cache.EnsureCapacity(1);
            bool usable = true, owned = true;
            cache.Sample(player, 4.0, new[] { "a" }, (string s, out float v) => { v = 1f; return true; });
            usable = false;
            Func<Body, bool> mayWalk = p => owned;
            Assert.True(cache.AfterFault(mayWalk, player));
            Assert.False(usable);
            Assert.False(cache.Take(player, 4.0, out _, out _));
            owned = false;
            Assert.False(cache.AfterFault(mayWalk, player));
        }
    }
}

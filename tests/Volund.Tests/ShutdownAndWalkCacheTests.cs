using Volund;
using Volund.Control;

namespace Volund.Tests
{
    /// <summary>
    /// Shutdown as a barrier (registrations after it are dropped, one teardown however often it is asked for),
    /// measuring a lease whose player is gone, and walking wind's sample-then-apply cache.
    /// </summary>
    public class ShutdownAndWalkCacheTests
    {
        private static readonly object Player = new object();

        // ------------------------------------------------------------------ shutdown ordering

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
                Assert.Empty(set); // nothing applies while the callback runs
            });
            Assert.False(callback.Call<object>(guard, 0, null, null, out _));
            Assert.Empty(set); // the teardown's clear is not undone by a queued registration
            // "after" is dropped at once (the shutdown is already pending); "before" when it would have applied.
            Assert.Equal(new[] { "after", "before" }, dropped);
            guard.DeferRegistration(() => set.Add("later"), () => dropped.Add("later"));
            Assert.Empty(set); // and none is applied until the provider is created again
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

        // ------------------------------------------------------------------ TryMeasure

        [Fact]
        public void MeasuringALeaseWhosePlayerIsGoneEndsItWithoutMeasuring()
        {
            bool alive = true;
            var ends = new List<MotionEnd>();
            var a = new MotionArbiter((l, r, s) => { }, null) { Authority = s => alive ? (MotionEnd?)null : MotionEnd.WorldLeft };
            a.TryStart(Player, new Source("mod", "x"), ends.Add, null, out LeaseCore lease);
            int measured = 0;
            Assert.True(a.TryMeasure(lease, l => { measured++; return true; }));
            alive = false; // the player object was destroyed between ticks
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

        // ------------------------------------------------------------------ walking wind's cache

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
                cache.EnsureCapacity(2); // the sample registers a second source: drained at its return, the storage grows
                v = 3f;
                return true;
            }));
            Assert.True(cache.Take(player, 1.0, out string[] sources, out float[] values));
            Assert.Equal(new[] { "gust" }, sources);
            Assert.Equal(3f, values[0]); // the array the samples went into, not the new empty one
            Assert.False(cache.Take(player, 1.0, out _, out _)); // once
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
            Assert.True(cache.Take(player, 3.0, out _, out _)); // a mismatch leaves it for its own player
        }

        [Fact]
        public void AFaultInSamplingLetsAnOwnedPlayerWalkWithoutWind()
        {
            var cache = new WalkCache<Body, string, float>();
            var player = new Body();
            cache.EnsureCapacity(1);
            bool usable = true, owned = true;
            cache.Sample(player, 4.0, new[] { "a" }, (string s, out float v) => { v = 1f; return true; });
            usable = false; // the fault switches the service off first
            Func<Body, bool> mayWalk = p => owned; // ownership (and no pending shutdown), not the usable flag
            Assert.True(cache.AfterFault(mayWalk, player));
            Assert.False(usable);
            Assert.False(cache.Take(player, 4.0, out _, out _)); // no wind this tick
            owned = false;
            Assert.False(cache.AfterFault(mayWalk, player));
        }
    }
}

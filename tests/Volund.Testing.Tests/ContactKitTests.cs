using System;
using System.Collections.Generic;
using Volund.Testing;
using Xunit;

namespace Volund.Testing.Tests
{
    public class ContactKitTests
    {
        [Fact]
        public void OverlapReportsEntryOncePerBodyUntilSeparationThroughTheCollisionDispatcher()
        {
            var kit = new ContactKit();
            var a = new object();
            var b = new object();
            var seen = new List<object>();
            using var watch = kit.Watch(new Source("test", "both"), c => { Assert.True(kit.InCallback); seen.Add(c.Other); });
            kit.OverlapStep(12, a, a, b);
            kit.OverlapStep(12, a, b);
            kit.OverlapStep(12, b);
            kit.OverlapStep(12, a);
            kit.Enter(b, 12);
            Assert.Equal(new[] { a, b, a, b }, seen);
        }

        [Fact]
        public void OnlyFiniteOwnedBodyContactsReachSubscribers()
        {
            var kit = new ContactKit();
            var other = new object();
            var seen = new List<PlayerBodyContact>();
            using var listener = kit.Watch(new Source("test", "body"), seen.Add);
            kit.Owned = false;
            kit.Enter(other, 10);
            kit.Owned = true;
            kit.Enter(null, 10);
            kit.Enter(kit.Player, 10);
            kit.Enter(other, float.NaN);
            kit.Enter(other, float.PositiveInfinity);
            kit.Enter(other, -1);
            kit.Enter(other, 12);
            var contact = Assert.Single(seen);
            Assert.Same(kit.Player, contact.Player);
            Assert.Same(other, contact.Other);
            Assert.Equal(12, contact.RelativeSpeed);
        }

        [Fact]
        public void CallbackChangesAreDeferredAndOwnerLossStopsDelivery()
        {
            var kit = new ContactKit();
            var log = new List<string>();
            var other = new object();
            IDisposable first = null;
            first = kit.Watch(new Source("a", "body"), _ =>
            {
                log.Add(kit.InCallback ? "guarded" : "unguarded");
                first.Dispose();
                kit.Enter(other, 10);
                kit.Owned = false;
            });
            using var second = kit.Watch(new Source("b", "body"), _ =>
            {
                log.Add("second");
                throw new InvalidOperationException();
            });
            kit.Watch(new Source("c", "body"), _ => log.Add("third"));
            kit.Enter(other, 10);
            kit.Owned = true;
            kit.Enter(other, 10);
            kit.Shutdown();
            kit.Enter(other, 10);
            Assert.Equal(new[] { "guarded", "second", "third" }, log);
        }
    }
}

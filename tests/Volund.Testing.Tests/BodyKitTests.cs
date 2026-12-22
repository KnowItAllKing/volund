using System;
using System.Numerics;
using Volund.Bodies;
using Volund.Testing;
using Xunit;

namespace Volund.Tests
{
    public class BodyKitTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReadyPausesOwnedLocomotionOnceWithoutStartingTheSpring(bool transfer)
        {
            var kit = new BodyKit();
            var lease = kit.Claim(new Source("consumer", "reservation"), (f, dt) => Vector3.UnitX, null);
            lease.DeferControlUntilActivation();
            kit.Owned = !transfer;
            Assert.Equal(!transfer, lease.PauseLocomotion());
            Assert.Equal(!transfer, lease.PauseLocomotion());
            Assert.Equal(transfer ? 0 : 1, kit.LocomotionStops);
            Assert.Equal(!transfer, kit.SuppressesAi);
            Assert.False(kit.Tick(.02f));
            Assert.Equal(0, kit.Writes);
            lease.Dispose();
            Assert.False(kit.SuppressesAi);
        }

        [Fact]
        public void PassivePinWaitsForCommitAndStopsBothCommandsOnLoss()
        {
            var kit = BodyKit.Loose(new BodyPathKit());
            var claim = kit.Claim(new Source("consumer", "pin"), (frame, dt) => Vector3.UnitZ, null);
            claim.DeferControlUntilActivation();
            claim.SuppressSpinWhileDriven();
            Assert.False(kit.SuppressesAi);
            Assert.False(kit.Tick(.02f));
            Assert.Equal(0, kit.SpinStops);
            Assert.True(claim.Activate());
            Assert.True(kit.SuppressesAi);
            Assert.True(kit.Tick(.02f));
            kit.Owned = false;
            kit.Tick(.02f);
            Assert.False(claim.IsActive);
            Assert.Equal(1, kit.Writes);
            Assert.Equal(1, kit.SpinStops);
            Assert.False(kit.SuppressesAi);
        }

        [Fact]
        public void TouchClaimExcludesOtherPushesFromReservationThroughCoast()
        {
            var kit = BodyKit.Loose(new BodyPathKit());
            var touch = new Source("consumer", "touch");
            var other = new Source("consumer", "reverse");
            Assert.False(kit.Subject.IsClaimedBy(touch));
            var claim = kit.Claim(touch, (frame, dt) => Vector3.UnitX, null);
            Assert.True(kit.Subject.IsClaimedBy(touch));
            Assert.False(kit.Subject.IsClaimedBy(other));
            Assert.True(claim.Activate());
            kit.Tick(.02f);
            Assert.True(kit.Subject.IsClaimedBy(touch));
            kit.Owned = false;
            Assert.False(kit.Subject.IsClaimedBy(touch));
            claim.Dispose();
            kit.Owned = true;
            Assert.False(kit.Subject.IsClaimedBy(touch));
        }

        [Fact]
        public void GateTransferDuringAdmissionCreatesNoWriter()
        {
            var kit = new BodyKit();
            var source = new Source("consumer", "drive");
            using var gate = kit.Subject.Gate(new Source("consumer", "gate"), new[] { source },
                body => { kit.Owned = false; return null; });
            Assert.Null(kit.Claim(source, (f, dt) => Vector3.Zero, null));
            Assert.Equal(0, kit.Writes);
        }

        [Fact]
        public void PreemptedCallbackCanImmediatelyEndSuccessorByShuttingDown()
        {
            var kit = new BodyKit();
            int ends = 0;
            var old = kit.Claim(new Source("a", "low"), (f, dt) => Vector3.UnitY,
                reason => { ++ends; kit.Shutdown(); });
            Assert.True(old.Activate());
            Assert.Null(kit.Claim(new Source("a", "high", 2), (f, dt) => Vector3.UnitZ, reason => ++ends));
            old.Dispose();
            Assert.Equal(2, ends);
            Assert.False(kit.Tick(.02f));
            Assert.Equal(0, kit.Writes);
        }

        [Fact]
        public void TwoBodiesHaveIndependentRanksAndRejectNestedAdmissionAcrossBodies()
        {
            var first = new BodyKit();
            var second = first.AnotherBody();
            var low = new Source("mod", "low");
            var high = new Source("mod", "high", 1);
            var a = first.Claim(low, (f, dt) =>
            {
                Assert.Null(second.Claim(high, (g, t) => Vector3.Zero, null));
                return Vector3.UnitY;
            }, null);
            var b = second.Claim(low, (f, dt) => Vector3.UnitX, null);
            Assert.True(a.Activate());
            Assert.True(b.Activate());
            first.Tick(.02f);
            second.Tick(.02f);
            Assert.Equal(Vector3.UnitY, first.Velocity);
            Assert.Equal(Vector3.UnitX, second.Velocity);
            var successor = first.Claim(high, (f, dt) => Vector3.Zero, null);
            Assert.False(a.IsActive);
            successor.Dispose();
            successor.Dispose();
            Assert.False(first.Tick(.02f));
            Assert.True(b.IsActive);
            Assert.Equal(1, first.Writes);
            first.Shutdown();
            Assert.False(b.IsActive);
        }

        [Theory]
        [InlineData(false, false)] [InlineData(true, false)] [InlineData(false, true)] [InlineData(true, true)]
        public void PickupOrMergeDuringADropDecisionCannotWriteToTheReplacement(bool moving, bool merge)
        {
            var path = new BodyPathKit();
            var kit = BodyKit.Loose(path);
            int ends = 0;
            var claim = kit.Claim(new Source("consumer", "drop"), (frame, dt) =>
            {
                Assert.Same(path, frame.Path);
                if (!moving || kit.Writes != 0)
                {
                    if (merge) kit.Stack = 2;
                    else kit.Present = false;
                }
                return Vector3.UnitX;
            }, reason => ++ends);
            Assert.True(claim.Activate());
            kit.Tick(.02f);
            kit.Tick(.02f);
            kit.Present = true;
            kit.Stack = 1;
            kit.Tick(.02f);
            Assert.False(claim.IsActive);
            Assert.Equal(1, ends);
            Assert.Equal(moving ? 1 : 0, kit.Writes);
        }

        [Fact]
        public void StepHandsAnAlreadyMovingCreatureToAnotherOwner()
        {
            var kit = new BodyKit();
            int ends = 0, steps = 0;
            var lease = kit.Claim(new Source("test", "transfer"), (frame, dt) =>
            {
                if (++steps == 1) return Vector3.UnitX;
                kit.Owned = false;
                return Vector3.UnitY;
            }, reason => { Assert.Equal(MotionEnd.OwnershipLost, reason); ++ends; });

            Assert.True(lease.Activate());
            Assert.True(kit.Tick(.02f));
            Assert.True(kit.Tick(.02f));
            Assert.False(kit.Tick(.02f));
            Assert.Equal(Vector3.UnitX, kit.Velocity);
            Assert.Equal(1, lease.CommandsApplied);
            Assert.Equal(1, ends);
        }

        [Theory]
        [InlineData(0, MotionEnd.OwnershipLost)]
        [InlineData(1, MotionEnd.Faulted)]
        [InlineData(2, MotionEnd.WorldLeft)]
        public void LosingDecisionConsumesBranchWithoutWriting(int fault, MotionEnd expected)
        {
            var kit = new BodyKit();
            var source = new Source("test", "body");
            MotionEnd? why = null;
            var lease = kit.Claim(source, (frame, dt) =>
            {
                if (fault == 0) kit.Owned = false;
                if (fault == 1) throw new Exception("step");
                if (fault == 2) kit.Shutdown();
                return Vector3.UnitY;
            }, reason => why = reason);
            Assert.False(kit.Tick(.02f));
            Assert.True(lease.Activate());
            Assert.True(kit.Tick(.02f));
            Assert.Equal(0, kit.Writes);
            Assert.Equal(expected, why);
            Assert.False(lease.IsActive);
        }

        private static readonly Source First = new Source("consumer", "first"), Second = new Source("consumer", "second", 1);
        private static readonly Source Gatekeeper = new Source("consumer", "gatekeeper");

        private static BodyLease Claim(BodyKit kit, Source source, Action<MotionEnd> ended = null) =>
            kit.Claim(source, (frame, dt) => Vector3.UnitX, ended);

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void AGateOutlivesTheLeaseItWasRegisteredThrough(bool loose, bool stackChanges)
        {
            var kit = loose ? BodyKit.Loose(null) : new BodyKit();
            var lease = Claim(kit, First);
            int asked = 0;
            var gate = lease.Subject.Gate(Gatekeeper, new[] { Second }, body => { asked++; return "mine"; });
            Assert.Null(Claim(kit, Second));
            Assert.Equal(1, asked);
            lease.Dispose();
            if (stackChanges) kit.Stack = 2;
            Assert.Null(Claim(kit, Second));
            Assert.Equal(2, asked);
            var again = Claim(kit, First);
            Assert.Same(lease.Subject, again.Subject);
            Assert.True(again.Activate());
            Assert.True(kit.Tick(.02f));
            Assert.Equal((1, 2), (kit.Writes, asked));
            again.Dispose();
            gate.Dispose();
            Assert.NotNull(Claim(kit, Second));
            Assert.Equal(2, asked);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ABodyLoadedAgainHasNoGateAndNoLease(bool ticksWhileUnloaded)
        {
            var kit = new BodyKit();
            var ends = new System.Collections.Generic.List<MotionEnd>();
            var lease = Claim(kit, First, ends.Add);
            var unloaded = lease.Subject;
            unloaded.Gate(Gatekeeper, null, body => "mine");
            kit.Present = false;
            if (ticksWhileUnloaded) kit.Tick(.02f);
            Assert.Null(Claim(kit, Second));
            kit.Present = true;
            Assert.False(lease.IsActive);
            Assert.Equal(new[] { MotionEnd.OwnershipLost }, ends);
            Assert.NotSame(unloaded, kit.Subject);
            var next = Claim(kit, Second);
            Assert.NotNull(next);
            Assert.Same(kit.Subject, next.Subject);
        }

        [Fact]
        public void ABodyLoadedAgainInTheStepIsNotWritten()
        {
            var kit = new BodyKit();
            MotionEnd? why = null;
            var lease = kit.Claim(First, (frame, dt) => { kit.Present = false; kit.Present = true; return Vector3.UnitX; }, reason => why = reason);
            Assert.True(lease.Activate());
            Assert.True(kit.Tick(.02f));
            Assert.Equal((0, MotionEnd.OwnershipLost), (kit.Writes, why));
            Assert.NotNull(Claim(kit, First));
        }

        [Fact]
        public void AGateInAWorldStaysWithTheLoadedBodyOnly()
        {
            var world = new NetKit(1);
            var client = world.Clients[0];
            var record = world.Spawn("Boar", default, client);
            Assert.True(world.RunUntilServerHas(record));
            var lease = Claim(record.Loaded(client).Motion, First);
            lease.Subject.Gate(Gatekeeper, null, body => "mine");
            Assert.Null(Claim(record.Loaded(client).Motion, Second));
            world.Handoff(record, world.Server, client);
            world.Step(.02f);
            Assert.False(lease.IsActive);
            Assert.True(world.RunUntil(() => record.OwnerSeenBy(world.Server) == world.Server.Peer, 2));
            world.Handoff(record, client, world.Server);
            Assert.True(world.RunUntil(() => record.OwnerSeenBy(client) == client.Peer, 2));
            world.Step(.02f);
            Assert.Null(Claim(record.Loaded(client).Motion, Second));
            world.Unload(client, record);
            world.Load(client, record);
            Assert.NotNull(Claim(record.Loaded(client).Motion, Second));
        }

        [Fact]
        public void ALooseDropOfTwoItemsCanBeClaimedAndDriven()
        {
            var kit = BodyKit.Loose(new BodyPathKit());
            kit.Stack = 2;
            var lease = kit.Claim(new Source("consumer", "drop"), (frame, dt) => Vector3.UnitX, null);
            Assert.NotNull(lease);
            Assert.True(lease.Activate());
            kit.Tick(.02f);
            Assert.True(lease.IsActive, "A lease on a two-item drop did not stay active.");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ALooseStackChangedAfterTheClaimEndsTheLease(bool sceneQueries)
        {
            var kit = BodyKit.Loose(sceneQueries ? new BodyPathKit() : null);
            kit.Stack = 3;
            MotionEnd? ended = null;
            var lease = kit.Claim(new Source("consumer", "drop"), (frame, dt) => Vector3.UnitX, why => ended = why);
            Assert.NotNull(lease);
            Assert.True(lease.Activate());
            kit.Tick(.02f);
            kit.Stack = 2;
            kit.Tick(.02f);
            Assert.False(lease.IsActive, "A lease stayed active after its stack was split.");
            Assert.Equal(MotionEnd.Blocked, ended);
        }
    }
}

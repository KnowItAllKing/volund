using System.Numerics;
using Volund;
using Volund.Testing;

namespace Volund.Testing.Tests
{
    /// <summary>The kit applies commands as the contract says and runs Volund's own claim rules.</summary>
    public class MotionKitTests
    {
        private static readonly Source A = new Source("mod.a", "a");
        private static readonly Source High = new Source("mod.h", "high", 10);

        private static KitCommand DriveUp(in KitFrame f) => KitCommand.Drive(new Vector3(0f, 5f, 0f), BodyMode.ControllerGravity, 0f, FallMode.TrackControllerImpact, MotionPose.Airborne);

        private static MotionKit Airborne(float height = 10f)
        {
            var kit = new MotionKit();
            kit.Player.Position = new Vector3(0f, height, 0f);
            return kit;
        }

        [Fact]
        public void ADriveWithControllerGravityHoldsItsVelocityAndEngineGravityAddsGravity()
        {
            MotionKit kit = Airborne();
            Assert.True(kit.TryStart(A, DriveUp, _ => { }, out KitLease lease));
            kit.Step(10);
            Assert.Equal(5f, kit.Player.Velocity.Y, 3);
            Assert.Equal(10f + 5f * 0.2f, kit.Player.Position.Y, 3);

            MotionKit kit2 = Airborne();
            kit2.TryStart(A, (in KitFrame f) => KitCommand.Drive(new Vector3(0f, 5f, 0f), BodyMode.EngineGravity, KitCommand.GameFriction, FallMode.Vanilla, MotionPose.Airborne), _ => { }, out _);
            kit2.Step();
            Assert.Equal(5f - 20f * 0.02f, kit2.Player.Velocity.Y, 3); // gravity added by the engine after the commanded velocity
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ContactOver150SolvesReturnsTheFirstVelocityAndOnlyTheBreakingPush(bool leaseLoss)
        {
            var kit = Airborne();
            var incoming = new Vector3(2, -7, 1);
            var noise = Vector3.UnitZ * .04f;
            var push = Vector3.UnitZ * 2;
            Vector3 handedBack = default;
            kit.Player.Velocity = incoming;
            var frames = new List<KitFrame>();
            kit.TryStart(A, (in KitFrame f) =>
            {
                frames.Add(f);
                return KitCommand.Hold();
            }, _ => handedBack = kit.Player.Velocity, out var lease);
            kit.Step();
            for (int i = 0; i < 149; ++i)
            {
                kit.Player.Velocity = noise;
                kit.Step();
                Assert.False(frames[^1].HoldDisplaced);
                Assert.Equal(incoming, frames[^1].Velocity);
                Assert.Equal(Vector3.Zero, kit.Player.Velocity);
            }
            Assert.True(lease.TryMeasure(out var outside));
            Assert.Equal(Vector3.Zero, outside.Velocity);
            kit.Player.Velocity = push;
            if (leaseLoss)
                Assert.True(kit.TryStart(High, DriveUp, _ => { }, out _));
            else
            {
                // A consumer that requests Hold again on a displaced frame hands back to native.
                kit.Step();
                Assert.True(frames[^1].HoldDisplaced);
                Assert.Equal(incoming + push, frames[^1].Velocity);
            }
            Assert.False(lease.IsActive);
            // The end callback sees the handback before native air control changes the velocity.
            Assert.Equal(incoming + push, handedBack);
        }

        [Theory]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        [InlineData(true, true, false)]
        public void MissingLandingBindingFinishesHoldAndLeavesOrdinaryLeasesUsable(bool hook, bool contactFlag, bool contactNormal)
        {
            var kit = Airborne();
            kit.World.HoldAvailable = hook;
            kit.World.GroundContactFlagAvailable = contactFlag;
            kit.World.GroundContactNormalAvailable = contactNormal;
            Assert.False(kit.HoldAvailable);
            var ends = new List<MotionEnd>();
            var returnedVelocity = Vector3.Zero;
            bool hold = false;
            Assert.True(kit.TryStart(A, (in KitFrame f) => hold ? KitCommand.Hold() : DriveUp(in f),
                end => { ends.Add(end); returnedVelocity = kit.Player.Velocity; }, out var lease));
            kit.Step();
            Assert.True(lease.IsActive);
            Assert.Equal(Vector3.UnitY * 5, kit.Player.Velocity);
            hold = true;
            kit.Step();
            Assert.False(lease.IsActive);
            Assert.Equal(new[] { MotionEnd.Released }, ends);
            Assert.Equal(Vector3.UnitY * 5, returnedVelocity);
            Assert.True(kit.TryStart(A, DriveUp, _ => { }, out var next));
            kit.Step();
            Assert.True(next.IsActive);
            Assert.Equal(Vector3.UnitY * 5, kit.Player.Velocity);
        }

        [Fact]
        public void LandingOnASixtyDegreeFaceConsumesOnlyMomentumIntoTheFace()
        {
            var kit = Airborne();
            var incoming = new Vector3(2, -15.276f, -9.725f);
            var normal = new Vector3(0, .5f, MathF.Sqrt(.75f));
            var alongFace = incoming - Vector3.Dot(incoming, normal) * normal;
            kit.Player.Velocity = incoming;
            Vector3 measured = default;
            kit.TryStart(A, (in KitFrame f) => { measured = f.Velocity; return KitCommand.Hold(); }, _ => { }, out var lease);
            kit.Step();
            kit.ObserveGroundContact(true, kit.Player.Position.Y + 5.835f, normal);
            kit.Step();
            Assert.True(Vector3.Distance(measured, alongFace) < 1e-5f);
            lease.Dispose();
            Assert.True(Vector3.Distance(kit.Player.Velocity, alongFace) < 1e-5f);
            Assert.InRange(Math.Abs(Vector3.Dot(kit.Player.Velocity, normal)), 0f, 1e-5f);
        }

        [Theory]
        [InlineData(false, 6f, -9f)] // No native ground flag, even with a fall peak and a contact normal.
        [InlineData(true, 0f, -9f)] // A resting contact has no fall to consume.
        [InlineData(true, .8f, -9f)] // The native landing test is strictly greater than 0.8 m.
        [InlineData(true, 6f, 0f)]
        public void NativeLandingDecidesTheMomentumAvailableInsideALandingCallback(bool ground, float fall, float expected)
        {
            var kit = Airborne(0);
            kit.World.GroundHeight = null;
            kit.Player.Velocity = new Vector3(2, -9, 1);
            kit.TryStart(A, (in KitFrame f) => KitCommand.Hold(), _ => { }, out var lease);
            kit.Step();
            kit.ObserveGroundContact(ground, fall, Vector3.UnitY);
            lease.Dispose(); // Native landing or damage listeners can release before the next motion step.
            Assert.Equal(new Vector3(2, expected, 1), kit.Player.Velocity);
        }

        [Fact]
        public void CurrentGroundContactEndsOnTheFirstSolveOffALedge()
        {
            var kit = new MotionKit();
            kit.Step();
            Assert.True(kit.TryGroundVelocity(out var fixedGround));
            Assert.Equal(Vector3.Zero, fixedGround);
            kit.World.GroundHeight = null;
            Assert.True(kit.TryStart(A, DriveUp, _ => { }, out var lease));
            kit.Step();
            Assert.True(lease.TryMeasure(out var frame) && frame.OnGround); // native grace
            Assert.False(kit.TryGroundVelocity(out _));
        }

        [Fact]
        public void OwnershipLossDuringAHoldLeavesTheNewOwnersVelocityAlone()
        {
            var kit = Airborne();
            kit.Player.Velocity = Vector3.UnitY * -9;
            Assert.True(kit.TryStart(A, (in KitFrame f) => KitCommand.Hold(), _ => { }, out var lease));
            kit.Step();
            kit.Player.Owned = false;
            kit.Player.Velocity = Vector3.UnitX;
            lease.Dispose();
            Assert.Equal(Vector3.UnitX, kit.Player.Velocity);
        }

        [Fact]
        public void FramesCarryThePreviousCommandAndTheContactsOfTheStepAfterADrive()
        {
            var kit = new MotionKit();
            kit.Player.Position = new Vector3(0f, 0.05f, 0f);
            var frames = new List<KitFrame>();
            kit.TryStart(A, (in KitFrame f) =>
            {
                frames.Add(f);
                return KitCommand.Drive(new Vector3(0f, -10f, 0f), BodyMode.ControllerGravity, 0f, FallMode.TrackControllerImpact, MotionPose.Airborne);
            }, _ => { }, out _);
            kit.Step(2);
            Assert.False(frames[0].HasPreviousCommand);
            Assert.True(frames[1].HasPreviousCommand && frames[1].PreviousCommandFresh);
            Assert.Equal(new Vector3(0f, -10f, 0f), frames[1].PreviousCommand);
            Assert.Equal(1, frames[1].ContactCount);
            Assert.Equal(Vector3.UnitY, frames[1].ContactAt(0).Normal);
            Assert.True(frames[1].ContactAt(0).Ground);
            Assert.Equal(0f, frames[1].Velocity.Y); // the ground stopped it
        }

        [Fact]
        public void FinishEndsTheLeaseReleasedAndTheGameTakesTheBodyBack()
        {
            MotionKit kit = Airborne();
            var ends = new List<MotionEnd>();
            int steps = 0;
            kit.TryStart(A, (in KitFrame f) => ++steps < 3 ? DriveUp(f) : KitCommand.Finish(), ends.Add, out KitLease lease);
            kit.Step(5);
            Assert.Equal(new[] { MotionEnd.Released }, ends);
            Assert.False(kit.Controls);
            Assert.Equal(3, steps);
            Assert.True(kit.Player.UseGravity); // gravity back after a controller-gravity Drive
        }

        [Fact]
        public void AWalkDriftIsAddedToTheGamesWalkingOnce()
        {
            var kit = new MotionKit();
            kit.TryStart(A, (in KitFrame f) => KitCommand.Walk(new Vector3(2f, 0f, 0f)), _ => { }, out _);
            kit.Player.Input = new Vector3(0f, 0f, 1f);
            kit.Step(3);
            Assert.Equal(2f, kit.Player.Velocity.X, 3);
            Assert.Equal(kit.Player.RunSpeed, kit.Player.Velocity.Z, 3);
        }

        [Fact]
        public void AHigherRankedClaimPreemptsAndALowerOneIsRefusedUnpaid()
        {
            MotionKit kit = Airborne();
            var ends = new List<string>();
            kit.TryStart(A, DriveUp, r => ends.Add("a " + r), out _);
            int paid = 0;
            Assert.False(kit.TryStart(new Source("mod.z", "low", -1), DriveUp, _ => { }, out _, () => { paid++; return true; }));
            Assert.True(kit.TryStart(High, DriveUp, r => ends.Add("high " + r), out _, () => { paid++; return true; }));
            Assert.Equal(1, paid);
            Assert.Equal(new[] { "a Preempted" }, ends);
            Assert.Equal(High, kit.Holder);
        }

        [Fact]
        public void APaymentThatFailsOrThrowsChargesNothingAndHoldsNothing()
        {
            MotionKit kit = Airborne();
            Assert.False(kit.TryStart(A, DriveUp, _ => { }, out _, () => false));
            Assert.False(kit.TryStart(A, DriveUp, _ => { }, out _, () => throw new InvalidOperationException("broke")));
            Assert.False(kit.Controls);
            Assert.Contains(kit.Warnings, w => w.Contains("broke"));
        }

        [Fact]
        public void AGateRefusesTheClaimBeforePaymentAndEndsAHolderWhenItTurnsOn()
        {
            MotionKit kit = Airborne();
            bool on = true;
            using IDisposable gate = kit.AddGate(new Source("mod.g", "armour"), p => on ? "wearing armour" : null, A);
            int paid = 0;
            Assert.False(kit.TryStart(A, DriveUp, _ => { }, out _, () => { paid++; return true; }));
            Assert.Equal("wearing armour", kit.LastRefusal);
            Assert.Equal(0, paid);
            on = false;
            Assert.True(kit.TryStart(A, DriveUp, _ => { }, out KitLease lease));
            on = true;
            kit.Step();
            Assert.Equal(MotionEnd.Blocked, lease.EndReason);
            Assert.Equal("wearing armour", lease.EndDetail);
        }

        [Fact]
        public void OwnershipLossDestructionAndBlockedStatesEndTheLeaseAndStopTheSteps()
        {
            foreach (string what in new[] { "ownership", "destroy", "block" })
            {
                MotionKit kit = Airborne();
                int steps = 0;
                var ends = new List<MotionEnd>();
                kit.TryStart(A, (in KitFrame f) => { steps++; return DriveUp(f); }, ends.Add, out _);
                kit.Step();
                if (what == "ownership") kit.LoseOwnership();
                if (what == "destroy") kit.DestroyPlayer();
                if (what == "block") kit.Block("sitting");
                kit.Step(3);
                Assert.Equal(1, steps);
                Assert.Single(ends);
                Assert.Equal(what == "ownership" ? MotionEnd.OwnershipLost : what == "destroy" ? MotionEnd.WorldLeft : MotionEnd.Blocked, ends[0]);
            }
        }

        [Fact]
        public void AStateAboutToBeginRefusesTheClaim()
        {
            MotionKit kit = Airborne();
            kit.Player.BlockingSoon = "entering a cutscene";
            Assert.False(kit.TryStart(A, DriveUp, _ => { }, out _));
            Assert.Equal("entering a cutscene", kit.LastRefusal);
        }

        [Fact]
        public void ShutdownFromInsideAStepEndsTheHolderAndClosesAdmission()
        {
            MotionKit kit = Airborne();
            var ends = new List<MotionEnd>();
            kit.TryStart(A, (in KitFrame f) => { kit.Shutdown(); return DriveUp(f); }, ends.Add, out _);
            Vector3 before = kit.Player.Velocity;
            kit.Step();
            Assert.Equal(new[] { MotionEnd.Faulted }, ends);
            Assert.Equal(before.Y - 20f * 0.02f, kit.Player.Velocity.Y, 3); // nothing written: the Drive was refused
            Assert.False(kit.TryStart(A, DriveUp, _ => { }, out _));
        }

        [Fact]
        public void ACallbackCannotClaimAndTryMeasureEndsALeaseWhosePlayerIsGone()
        {
            MotionKit kit = Airborne();
            bool nested = true;
            kit.TryStart(A, (in KitFrame f) => { nested = kit.TryStart(High, DriveUp, _ => { }, out _); return DriveUp(f); }, _ => { }, out KitLease lease);
            kit.Step();
            Assert.False(nested);
            Assert.True(lease.TryMeasure(out KitFrame frame));
            Assert.Equal(5f, frame.Velocity.Y, 3);
            kit.Player.Destroyed = true;
            Assert.False(lease.TryMeasure(out _));
            Assert.Equal(MotionEnd.WorldLeft, lease.EndReason);
        }

        [Theory]
        [InlineData(true, MotionPose.LowSlide)]
        [InlineData(false, MotionPose.LowSlide)]
        [InlineData(true, MotionPose.SupportedSlide)]
        [InlineData(false, MotionPose.SupportedSlide)]
        public void ALowSlideFeelsEachSourcesCrouchShareFromTheNextStepAsTheGameGivesIt(bool poseService, MotionPose pose)
        {
            MotionKit kit = Airborne();
            kit.PoseServiceUsable = poseService;
            kit.AddWind(new Source("mod.s", "gust"), p => new Vector3(4f, 0f, 0f), new KitWindResponse(0.5f, 1f, 0f, 0.5f));
            kit.AddWind(new Source("mod.g", "gust"), p => new Vector3(2f, 0f, 0f), new KitWindResponse(0.5f, 1f, 0f, 0.25f));
            var seen = new List<Vector3>();
            kit.TryStart(A, (in KitFrame f) =>
            {
                seen.Add(f.Wind);
                return KitCommand.Drive(Vector3.Zero, BodyMode.ControllerGravity, 0f, FallMode.Vanilla, pose);
            }, _ => { }, out KitLease lease);
            kit.Step(3);
            Assert.Equal(6f, seen[0].X, 3); // no low-slide Drive yet: full wind
            float low = poseService ? 4f * 0.5f + 2f * 0.25f : 6f; // without the service the pose is Coasting
            Assert.Equal(low, seen[1].X, 3);
            Assert.Equal(low, seen[2].X, 3);
            lease.Dispose();
        }

        [Fact]
        public void WindReachesTheFrameScaledPerPlayerAndDriftsTheGamesWalking()
        {
            MotionKit kit = Airborne();
            Source gust = new Source("mod.s", "gust");
            kit.AddWind(gust, p => new Vector3(4f, 0f, 0f), new KitWindResponse(0.5f, 1f, 0f, 0.5f));
            var seen = new List<Vector3>();
            kit.TryStart(A, (in KitFrame f) => { seen.Add(f.Wind); return DriveUp(f); }, _ => { }, out KitLease lease);
            kit.Step();
            IDisposable half = kit.ScaleWind(new Source("mod.c", "cloak"), gust, 0.5f);
            kit.Step();
            Assert.Equal(4f, seen[0].X, 3);
            Assert.Equal(2f, seen[1].X, 3);
            lease.Dispose();
            half.Dispose();
            var walker = new MotionKit();
            walker.AddWind(gust, p => new Vector3(4f, 0f, 0f), new KitWindResponse(0.5f, 1f, 0f, 0.5f));
            walker.Step(2);
            Assert.Equal(2f, walker.Player.Velocity.X, 3); // ground drift: push × GroundSeconds, no easing
        }
    }
}

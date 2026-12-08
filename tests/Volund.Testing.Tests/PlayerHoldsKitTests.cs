using Volund.Testing;
using Xunit;

namespace Volund.Testing.Tests
{
    public class PlayerHoldsKitTests
    {
        private static readonly Source A = new Source("test", "a");
        private static readonly Source B = new Source("test", "b", priority: 5);
        private static readonly Source C = new Source("test", "c");

        private static int Presses(KitClaim claim)
        {
            int n = 0;
            while (claim.TryTakePress(out _)) n++;
            return n;
        }

        [Fact]
        public void FactorsMultiplyAndTheProductIsClamped()
        {
            var kit = new PlayerHoldsKit();
            Assert.Equal(1f, kit.Factor);
            using var a = kit.Hold(A, 1.6f);
            using var b = kit.Hold(B, 1.5f);
            Assert.Equal(2.4f, kit.Factor, 4);
            Assert.Equal(9.6f, kit.Speed(4f), 4);
            b.Factor = 10f;
            Assert.Equal(4f, kit.Factor);
            a.Factor = 0f;
            Assert.Equal(0f, kit.Factor);
        }

        [Theory]
        [InlineData(float.MaxValue, float.MaxValue, 0f, 0f)]
        [InlineData(float.MaxValue, float.MaxValue, 1e-38f, 4f)]
        [InlineData(float.MaxValue, 1e-38f, 1f, 3.40282347f)]
        [InlineData(1e-30f, 1e-30f, 1e-30f, 0f)]
        [InlineData(float.Epsilon, float.MaxValue, 1f, 4.7683713e-07f)]
        public void ExtremeFactorsComposeToAFiniteCappedProduct(float x, float y, float z, float expected)
        {
            var kit = new PlayerHoldsKit();
            using var a = kit.Hold(A, x);
            using var b = kit.Hold(B, y);
            using var c = kit.Hold(C, z);
            float f = kit.Factor;
            Assert.True(float.IsFinite(f) && f >= 0f && f <= 4f, $"product {f}");
            Assert.Equal(expected, f, 3);
        }

        [Theory]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        [InlineData(-0.5f)]
        public void AnInvalidFactorIsRefusedAndAnInvalidChangeIgnored(float bad)
        {
            var kit = new PlayerHoldsKit();
            Assert.Null(kit.Hold(A, bad));
            using var h = kit.Hold(A, 1.6f);
            h.Factor = bad;
            Assert.Equal(1.6f, h.Factor);
            Assert.Equal(1.6f, kit.Factor);
        }

        [Fact]
        public void ALeaseSuspendsEveryFactorWithoutEndingIt()
        {
            var kit = new PlayerHoldsKit();
            using var h = kit.Hold(A, 1.6f);
            kit.LeaseHeld = true;
            Assert.Equal(1f, kit.Factor);
            Assert.True(h.IsActive);
            kit.LeaseHeld = false;
            Assert.Equal(1.6f, kit.Factor);
        }

        [Fact]
        public void EveryEndPathRestoresTheNativeSpeed()
        {
            var kit = new PlayerHoldsKit();
            var released = kit.Hold(A, 1.6f);
            released.Dispose();
            released.Dispose();
            Assert.Equal(HoldEnd.Released, released.EndReason);
            Assert.Equal(1f, kit.Factor);
            released.Factor = 3f;
            Assert.Equal(1f, kit.Factor);

            var changed = kit.Hold(A, 1.6f);
            kit.ChangePlayer();
            Assert.Equal(HoldEnd.PlayerChanged, changed.EndReason);
            Assert.Equal(1f, kit.Factor);

            var faulted = kit.Hold(A, 1.6f);
            kit.Fault();
            Assert.Equal(HoldEnd.ServiceFault, faulted.EndReason);
            Assert.Null(kit.Hold(A, 1.6f));
            Assert.Equal(1f, kit.Factor);

            var kit2 = new PlayerHoldsKit();
            var down = kit2.Hold(A, 1.6f);
            kit2.Shutdown();
            Assert.Equal(HoldEnd.Shutdown, down.EndReason);
            Assert.Null(kit2.Hold(A, 1.6f));
            Assert.Null(kit2.ClaimCrouch(A));
            Assert.Null(kit2.SuppressSneak(A));
            Assert.Equal(1f, kit2.Factor);
        }

        [Fact]
        public void AClaimClearsTheLatchAndTakesEachPressWithItsGroundedState()
        {
            var kit = new PlayerHoldsKit { Latched = true };
            using var claim = kit.ClaimCrouch(A);
            Assert.True(claim.WasLatched);
            Assert.False(kit.Latched);
            kit.Grounded = false;
            kit.PressCrouch();
            kit.Grounded = true;
            kit.PressCrouch();
            Assert.False(kit.Latched);
            Assert.True(claim.TryTakePress(out bool first));
            Assert.False(first);
            Assert.True(claim.TryTakePress(out bool second));
            Assert.True(second);
            Assert.False(claim.TryTakePress(out _));
            claim.Dispose();
            kit.PressCrouch();
            Assert.True(kit.Latched);
            Assert.False(claim.TryTakePress(out _));
        }

        [Fact]
        public void AnUndrainedClaimKeepsOnlyTheNewestPresses()
        {
            var kit = new PlayerHoldsKit();
            using var claim = kit.ClaimCrouch(A);
            for (int i = 0; i < 100; i++)
            {
                kit.Grounded = i % 2 == 0;
                kit.PressCrouch();
            }
            int n = 0;
            bool last = false;
            while (claim.TryTakePress(out bool grounded)) { n++; last = grounded; }
            Assert.Equal(8, n);
            Assert.False(last);
        }

        [Fact]
        public void ACancelledClaimGivesTheLatchBack()
        {
            var kit = new PlayerHoldsKit { Latched = true };
            var claim = kit.ClaimCrouch(A);
            Assert.False(kit.Latched);
            claim.Cancel();
            Assert.True(kit.Latched);
            Assert.False(claim.IsActive);
            var plain = new PlayerHoldsKit();
            plain.ClaimCrouch(A).Cancel();
            Assert.False(plain.Latched);
        }

        [Fact]
        public void PressesGoToTheBestRankedClaimOnly()
        {
            var kit = new PlayerHoldsKit();
            using var low = kit.ClaimCrouch(A);
            using var high = kit.ClaimCrouch(B);
            Assert.Null(kit.ClaimCrouch(A));
            kit.PressCrouch();
            Assert.Equal(1, Presses(high));
            Assert.Equal(0, Presses(low));
            high.Dispose();
            kit.PressCrouch();
            Assert.Equal(1, Presses(low));
        }

        [Fact]
        public void SneakAndJumpHoldsLastExactlyAsLongAsTheyAreHeld()
        {
            var kit = new PlayerHoldsKit();
            Assert.True(kit.Sneaking(nativeCrouch: true));
            Assert.Equal("dodge", kit.PressGuardJump());
            using var sneak = kit.SuppressSneak(A);
            var jump = kit.ClaimJump(A);
            Assert.False(kit.Sneaking(nativeCrouch: true));
            Assert.Equal("jump", kit.PressGuardJump());
            jump.Dispose();
            Assert.Equal("dodge", kit.PressGuardJump());
            Assert.False(kit.Sneaking(nativeCrouch: true));
            sneak.Dispose();
            Assert.True(kit.Sneaking(nativeCrouch: true));
        }

        [Fact]
        public void ClaimsEndWithThePlayerAndTheService()
        {
            var kit = new PlayerHoldsKit();
            var claim = kit.ClaimCrouch(A);
            var sneak = kit.SuppressSneak(A);
            kit.ChangePlayer();
            Assert.Equal(HoldEnd.PlayerChanged, claim.EndReason);
            Assert.Equal(HoldEnd.PlayerChanged, sneak.EndReason);
            kit.PressCrouch();
            Assert.True(kit.Latched);
            var again = kit.ClaimCrouch(A);
            var jump = kit.ClaimJump(A);
            kit.Fault();
            Assert.Equal(HoldEnd.ServiceFault, again.EndReason);
            Assert.Equal(HoldEnd.ServiceFault, jump.EndReason);
            Assert.Null(kit.ClaimCrouch(A));
        }

        [Fact]
        public void KnockbackFactorsMultiplyAreClampedAndIgnoreALease()
        {
            var kit = new PlayerHoldsKit();
            Assert.Equal(1f, kit.KnockbackFactor);
            Assert.Equal(30f, kit.Pushback(30f));
            using var a = kit.HoldKnockback(A, 1.6f);
            using var b = kit.HoldKnockback(B, 1.5f);
            Assert.Equal(2.4f, kit.KnockbackFactor, 4);
            Assert.Equal(72f, kit.Pushback(30f), 3);
            kit.LeaseHeld = true;
            Assert.Equal(2.4f, kit.KnockbackFactor, 4);
            Assert.Equal(1f, kit.Factor);
            kit.LeaseHeld = false;
            b.Factor = 10f;
            Assert.Equal(4f, kit.KnockbackFactor);
            a.Factor = 0f;
            Assert.Equal(0f, kit.KnockbackFactor);
            Assert.Equal(0f, kit.Pushback(30f));
            using var speed = kit.Hold(C, 2f);
            Assert.Equal(2f, kit.Factor);
            Assert.Equal(0f, kit.KnockbackFactor);
        }

        [Theory]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        [InlineData(-0.5f)]
        public void AnInvalidKnockbackFactorIsRefusedAndAnInvalidChangeIgnored(float bad)
        {
            var kit = new PlayerHoldsKit();
            Assert.Null(kit.HoldKnockback(A, bad));
            Assert.Null(kit.HoldKnockback(default, 2f));
            using var h = kit.HoldKnockback(A, 2f);
            h.Factor = bad;
            Assert.Equal(2f, h.Factor);
            Assert.Equal(2f, kit.KnockbackFactor);
        }

        [Fact]
        public void EveryEndPathRestoresTheNativePushback()
        {
            var kit = new PlayerHoldsKit();
            var released = kit.HoldKnockback(A, 2f);
            released.Dispose();
            released.Dispose();
            Assert.Equal(HoldEnd.Released, released.EndReason);
            Assert.False(released.IsActive);
            released.Factor = 3f;
            Assert.Equal(1f, kit.KnockbackFactor);

            var changed = kit.HoldKnockback(A, 2f);
            kit.ChangePlayer();
            Assert.Equal(HoldEnd.PlayerChanged, changed.EndReason);
            Assert.Equal(1f, kit.KnockbackFactor);

            var faulted = kit.HoldKnockback(A, 2f);
            kit.Fault();
            Assert.Equal(HoldEnd.ServiceFault, faulted.EndReason);
            Assert.Null(kit.HoldKnockback(A, 2f));
            Assert.Equal(1f, kit.KnockbackFactor);

            var kit2 = new PlayerHoldsKit();
            var down = kit2.HoldKnockback(A, 2f);
            kit2.Shutdown();
            Assert.Equal(HoldEnd.Shutdown, down.EndReason);
            Assert.Null(kit2.HoldKnockback(A, 2f));
            Assert.Equal(1f, kit2.KnockbackFactor);
        }

        [Fact]
        public void ReachFactorsMultiplyPerKindAndApplyOnlyToMeleeSwings()
        {
            var kit = new PlayerHoldsKit();
            object sword = new object(), club = new object();
            Assert.Equal(1f, kit.ReachFactor(sword));
            Assert.Equal(2f, kit.SwingRange(sword, 2f, melee: true));
            using var a = kit.HoldReach(sword, A, 1.6f);
            using var b = kit.HoldReach(sword, B, 1.5f);
            Assert.Equal(2.4f, kit.ReachFactor(sword), 4);
            Assert.Equal(4.8f, kit.SwingRange(sword, 2f, melee: true), 4);
            Assert.Equal(2f, kit.SwingRange(sword, 2f, melee: false));
            Assert.Equal(1f, kit.ReachFactor(club));
            Assert.Equal(1.5f, kit.SwingRange(club, 1.5f, melee: true));
            kit.LeaseHeld = true;
            Assert.Equal(2.4f, kit.ReachFactor(sword), 4);
            kit.LeaseHeld = false;
            b.Factor = 10f;
            Assert.Equal(4f, kit.ReachFactor(sword));
            Assert.Equal(8f, kit.SwingRange(sword, 2f, melee: true));
            a.Factor = 0f;
            Assert.Equal(0f, kit.SwingRange(sword, 2f, melee: true));
            using var c = kit.HoldReach(club, C, 0.5f);
            Assert.Equal(0.75f, kit.SwingRange(club, 1.5f, melee: true), 4);
            Assert.Equal(0f, kit.ReachFactor(sword));
        }

        [Theory]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        [InlineData(-0.5f)]
        public void AnInvalidReachIsRefusedAndAnInvalidChangeIgnored(float bad)
        {
            var kit = new PlayerHoldsKit();
            object sword = new object();
            Assert.Null(kit.HoldReach(sword, A, bad));
            Assert.Null(kit.HoldReach(null, A, 2f));
            Assert.Null(kit.HoldReach(sword, default, 2f));
            using var h = kit.HoldReach(sword, A, 2f);
            h.Factor = bad;
            Assert.Equal(2f, h.Factor);
            Assert.Equal(2f, kit.ReachFactor(sword));
        }

        [Fact]
        public void EveryEndPathRestoresTheNativeReach()
        {
            var kit = new PlayerHoldsKit();
            object sword = new object();
            var released = kit.HoldReach(sword, A, 2f);
            released.Dispose();
            released.Dispose();
            Assert.Equal(HoldEnd.Released, released.EndReason);
            Assert.False(released.IsActive);
            released.Factor = 3f;
            Assert.Equal(2f, kit.SwingRange(sword, 2f, melee: true));

            var changed = kit.HoldReach(sword, A, 2f);
            kit.ChangePlayer();
            Assert.Equal(HoldEnd.PlayerChanged, changed.EndReason);
            Assert.Equal(1f, kit.ReachFactor(sword));

            var faulted = kit.HoldReach(sword, A, 2f);
            kit.Fault();
            Assert.Equal(HoldEnd.ServiceFault, faulted.EndReason);
            Assert.Null(kit.HoldReach(sword, A, 2f));
            Assert.Equal(2f, kit.SwingRange(sword, 2f, melee: true));

            var kit2 = new PlayerHoldsKit();
            var down = kit2.HoldReach(sword, A, 2f);
            kit2.Shutdown();
            Assert.Equal(HoldEnd.Shutdown, down.EndReason);
            Assert.Null(kit2.HoldReach(sword, A, 2f));
            Assert.Equal(1f, kit2.ReachFactor(sword));
        }
    }
}

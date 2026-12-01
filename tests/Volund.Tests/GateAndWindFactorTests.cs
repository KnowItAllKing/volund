using Volund;
using Volund.Control;

namespace Volund.Tests
{
    /// <summary>Third-party claim gates (checked before payment and every tick) and per-player wind factors.</summary>
    public class GateAndWindFactorTests
    {
        private static readonly object Player = new object();
        private static readonly object Other = new object();
        private static Source S(string guid, string name, int priority = 0) => new Source(guid, name, priority);

        private sealed class Rig
        {
            internal readonly List<string> Log = new List<string>();
            internal readonly List<(MotionEnd reason, string detail)> Teardowns = new List<(MotionEnd, string)>();
            internal readonly MotionArbiter Arbiter;

            internal Rig() => Arbiter = new MotionArbiter((l, r, s) => Teardowns.Add((r, l.EndDetail)), w => Log.Add("warn " + w));

            internal (Admission, LeaseCore, int paid) Claim(Source s, object subject = null)
            {
                int paid = 0;
                Admission a = Arbiter.TryStart(subject ?? Player, s, r => Log.Add($"{s.Name} ended {r}"), () => { paid++; return true; }, out LeaseCore lease);
                return (a, lease, paid);
            }
        }

        private static readonly Source Glide = S("mod.a", "glide");
        private static readonly Source Slide = S("mod.b", "slide");
        private static readonly Source Armour = S("mod.c", "armour");

        [Fact]
        public void AGateRefusesBeforePaymentAndNamesItsReason()
        {
            var rig = new Rig();
            rig.Arbiter.Gates.Add(Armour, Player, new[] { Glide }, (p, c) => "wearing armour");
            var (a, lease, paid) = rig.Claim(Glide);
            Assert.Equal(Admission.Vetoed, a);
            Assert.Null(lease);
            Assert.Equal(0, paid);
            Assert.Equal("wearing armour", rig.Arbiter.LastRefusal);
            Assert.Null(rig.Arbiter.Active);
        }

        [Fact]
        public void AGateAppliesOnlyToItsNamedSourcesAndPlayer()
        {
            var rig = new Rig();
            rig.Arbiter.Gates.Add(Armour, Player, new[] { Glide }, (p, c) => "no");
            Assert.Equal(Admission.Admitted, rig.Claim(Slide).Item1);
            var other = new Rig();
            other.Arbiter.Gates.Add(Armour, Other, new[] { Glide }, (p, c) => "no");
            Assert.Equal(Admission.Admitted, other.Claim(Glide).Item1);
        }

        [Fact]
        public void AGateWithNoSourcesAppliesToEveryClaimant()
        {
            var rig = new Rig();
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => "no");
            Assert.Equal(Admission.Vetoed, rig.Claim(Glide).Item1);
            Assert.Equal(Admission.Vetoed, rig.Claim(Slide).Item1);
        }

        [Fact]
        public void AVetoedHigherRankedClaimDoesNotPreemptTheHolder()
        {
            var rig = new Rig();
            var (_, holder, _) = rig.Claim(Slide);
            rig.Arbiter.Gates.Add(Armour, Player, new[] { S("mod.a", "glide", 5) }, (p, c) => "no");
            var (a, _, paid) = rig.Claim(S("mod.a", "glide", 5));
            Assert.Equal(Admission.Vetoed, a);
            Assert.Equal(0, paid);
            Assert.Same(holder, rig.Arbiter.Active);
            Assert.True(holder.IsActive);
            Assert.Empty(rig.Teardowns);
        }

        [Fact]
        public void TheRankCheckComesBeforeTheGate()
        {
            var rig = new Rig();
            rig.Claim(S("mod.z", "holder", 9));
            int asked = 0;
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => { asked++; return null; });
            Assert.Equal(Admission.Outranked, rig.Claim(Glide).Item1);
            Assert.Equal(0, asked);
        }

        [Fact]
        public void AGateThatTurnsOnEndsTheHolderOnceAsBlockedWithItsReason()
        {
            var rig = new Rig();
            bool on = false;
            rig.Arbiter.Gates.Add(Armour, Player, new[] { Glide }, (p, c) => on ? "armour put on" : null);
            var (_, lease, _) = rig.Claim(Glide);
            Assert.True(rig.Arbiter.CheckGates(lease));
            on = true;
            Assert.False(rig.Arbiter.CheckGates(lease));
            Assert.False(rig.Arbiter.CheckGates(lease));
            Assert.Equal(MotionEnd.Blocked, lease.EndReason);
            Assert.Equal("armour put on", lease.EndDetail);
            var t = Assert.Single(rig.Teardowns);
            Assert.Equal((MotionEnd.Blocked, "armour put on"), t);
            Assert.Single(rig.Log, l => l == "glide ended Blocked");
        }

        [Fact]
        public void AGateOnTheHolderDoesNotStopAnUnnamedClaimantFromPreempting()
        {
            var rig = new Rig();
            var (_, lease, _) = rig.Claim(Slide);
            rig.Arbiter.Gates.Add(Armour, Player, new[] { Slide }, (p, c) => null);
            var (a, fresh, paid) = rig.Claim(S("mod.a", "glide", 1));
            Assert.Equal(Admission.Admitted, a);
            Assert.Equal(1, paid);
            Assert.Equal(MotionEnd.Preempted, lease.EndReason);
            Assert.Same(fresh, rig.Arbiter.Active);
        }

        [Fact]
        public void RemovingTheGateLetsClaimsThrough()
        {
            var rig = new Rig();
            ClaimGates.Gate g = rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => "no");
            Assert.Equal(Admission.Vetoed, rig.Claim(Glide).Item1);
            Assert.True(rig.Arbiter.Gates.Remove(g));
            Assert.False(rig.Arbiter.Gates.Remove(g));
            Assert.Equal(Admission.Admitted, rig.Claim(Glide).Item1);
        }

        [Fact]
        public void AThrowingGateRefusesOnceAndIsRemoved()
        {
            var rig = new Rig();
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => throw new InvalidOperationException("boom"));
            var (a, _, paid) = rig.Claim(Glide);
            Assert.Equal(Admission.Vetoed, a);
            Assert.Equal(0, paid);
            Assert.Contains(rig.Log, l => l.StartsWith("warn "));
            Assert.Equal(0, rig.Arbiter.Gates.Count);
            Assert.Equal(Admission.Admitted, rig.Claim(Glide).Item1);
        }

        [Fact]
        public void SeveralRefusingGatesGiveTheBestRankedReasonWhateverTheOrder()
        {
            foreach (bool reversed in new[] { false, true })
            {
                var rig = new Rig();
                var gates = new[] { (S("mod.b", "late"), "b says no"), (S("mod.a", "early"), "a says no") };
                if (reversed) Array.Reverse(gates);
                foreach (var (owner, reason) in gates) rig.Arbiter.Gates.Add(owner, Player, null, (p, c) => reason);
                rig.Claim(Glide);
                Assert.Equal("a says no", rig.Arbiter.LastRefusal);
            }
        }

        // ------------------------------------------------------------------ gates as third-party code

        [Fact]
        public void AGateThatTakesOwnershipAwayOnTheClaimRefusesItWithNothingPaid()
        {
            var rig = new Rig();
            bool owned = true;
            rig.Arbiter.Authority = s => owned ? (MotionEnd?)null : MotionEnd.OwnershipLost;
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => { owned = false; return null; });
            var (a, lease, paid) = rig.Claim(Glide);
            Assert.Equal(Admission.Invalid, a);
            Assert.Null(lease);
            Assert.Equal(0, paid);
            Assert.Null(rig.Arbiter.Active);
        }

        [Fact]
        public void AGateThatTakesOwnershipAwayWhileHeldEndsTheLeaseWithoutAskingGatesAgain()
        {
            var rig = new Rig();
            bool owned = true;
            int asked = 0;
            rig.Arbiter.Authority = s => owned ? (MotionEnd?)null : MotionEnd.OwnershipLost;
            var (_, lease, _) = rig.Claim(Glide);
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => { asked++; owned = false; return null; });
            // The gate allows; the decision right after the callback (without asking the gate again) ends the lease.
            Assert.False(rig.Arbiter.CheckGates(lease));
            Assert.False(rig.Arbiter.Verify(lease));
            Assert.Equal(1, asked);
            Assert.Equal(MotionEnd.OwnershipLost, lease.EndReason);
            Assert.Single(rig.Teardowns);
        }

        [Fact]
        public void AGateThatBlocksThePlayerWhileHeldEndsTheLeaseAsBlocked()
        {
            var rig = new Rig();
            bool flying = false;
            rig.Arbiter.Authority = s => flying ? MotionEnd.Blocked : (MotionEnd?)null;
            var (_, lease, _) = rig.Claim(Glide);
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => { flying = true; return null; });
            Assert.False(rig.Arbiter.CheckGates(lease));
            Assert.False(rig.Arbiter.Verify(lease));
            Assert.Equal(MotionEnd.Blocked, lease.EndReason);
            Assert.Null(lease.EndDetail);
        }

        [Fact]
        public void AGateThatReplacesTheHolderAndAllowsCannotLetTheOldLeaseWrite()
        {
            var rig = new Rig();
            var (_, lease, _) = rig.Claim(Slide);
            Admission nested = Admission.Admitted;
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) =>
            {
                rig.Arbiter.End(lease, MotionEnd.Released);
                nested = rig.Arbiter.TryStart(Player, S("mod.z", "other", 9), _ => { }, null, out _);
                return null;
            });
            rig.Arbiter.CheckGates(lease);
            Assert.Equal(Admission.Busy, nested); // no callback can claim...
            Assert.False(rig.Arbiter.Verify(lease)); // ...and the lease it ended cannot write
        }

        [Fact]
        public void AGateCannotClaimDuringAdmissionAndTheOuterClaimIsJudgedAfterIt()
        {
            var rig = new Rig();
            Admission nested = Admission.Admitted;
            int nestedPaid = 0;
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) =>
            {
                if (c.Name == "glide") nested = rig.Arbiter.TryStart(Player, S("mod.z", "sneak", 9), _ => { }, () => { nestedPaid++; return true; }, out _);
                return null;
            });
            var (a, lease, paid) = rig.Claim(Glide);
            Assert.Equal(Admission.Busy, nested);
            Assert.Equal(0, nestedPaid);
            Assert.Equal(Admission.Admitted, a);
            Assert.Equal(1, paid);
            Assert.Same(lease, rig.Arbiter.Active);
        }

        [Fact]
        public void APaymentThatLosesAuthorityLeavesAPaidButEndedLease()
        {
            var rig = new Rig();
            bool owned = true;
            rig.Arbiter.Authority = s => owned ? (MotionEnd?)null : MotionEnd.OwnershipLost;
            Admission a = rig.Arbiter.TryStart(Player, Glide, r => rig.Log.Add("glide ended " + r), () => { owned = false; return true; }, out LeaseCore lease);
            Assert.Equal(Admission.Admitted, a);
            Assert.False(lease.IsActive);
            Assert.Equal(MotionEnd.OwnershipLost, lease.EndReason);
            Assert.Single(rig.Log, l => l == "glide ended OwnershipLost");
        }

        // ------------------------------------------------------------------ a decision after every callback

        [Fact]
        public void AdmissionDecidesAfterEachGateSoALaterGateIsNotAskedOnceOwnershipIsGone()
        {
            var rig = new Rig();
            bool owned = true;
            int second = 0;
            rig.Arbiter.Authority = s => owned ? (MotionEnd?)null : MotionEnd.OwnershipLost;
            rig.Arbiter.Gates.Add(S("mod.a", "first", 5), Player, null, (p, c) => { owned = false; return null; });
            rig.Arbiter.Gates.Add(S("mod.b", "second", 0), Player, null, (p, c) => { second++; return null; });
            var (a, lease, paid) = rig.Claim(Glide);
            Assert.Equal(Admission.Invalid, a);
            Assert.Null(lease);
            Assert.Equal(0, paid);
            Assert.Equal(0, second);
        }

        [Fact]
        public void AGateThatAsksForShutdownDuringAdmissionStopsItBeforePayment()
        {
            var rig = new Rig();
            bool installed = false, shutDown = false;
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) =>
            {
                rig.Arbiter.Guard.RequestShutdown(() => { shutDown = true; rig.Arbiter.Close(); });
                Assert.True(rig.Arbiter.Guard.ShutdownPending); // visible at once, before the unload itself runs
                Assert.False(shutDown);
                return null;
            });
            int paid = 0;
            Admission a = rig.Arbiter.TryStart(Player, Glide, _ => { }, () => { paid++; return true; }, null, _ => installed = true, out LeaseCore lease);
            Assert.Equal(Admission.Closed, a);
            Assert.True(shutDown);
            Assert.Equal(0, paid);
            Assert.False(installed);
            Assert.Null(lease);
        }

        [Fact]
        public void AnAllowingGateThatRemovesItselfAndTakesOwnershipStillEndsTheHolder()
        {
            // The watchdog's path: the decision follows the last gate too, even when no gate remains afterwards.
            var rig = new Rig();
            bool owned = true;
            rig.Arbiter.Authority = s => owned ? (MotionEnd?)null : MotionEnd.OwnershipLost;
            var (_, lease, _) = rig.Claim(Glide);
            ClaimGates.Gate self = null;
            self = rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) =>
            {
                rig.Arbiter.Guard.Defer(() => rig.Arbiter.Gates.Remove(self));
                owned = false;
                return null;
            });
            Assert.True(rig.Arbiter.Verify(lease));
            Assert.False(rig.Arbiter.CheckGates(lease));
            Assert.Equal(0, rig.Arbiter.Gates.Count);
            Assert.False(lease.IsActive);
            Assert.Equal(MotionEnd.OwnershipLost, lease.EndReason);
        }

        [Fact]
        public void APaymentThatAsksForShutdownLeavesAPaidButEndedLeaseAndNothingInstalled()
        {
            var rig = new Rig();
            bool installed = false;
            Admission a = rig.Arbiter.TryStart(Player, Glide, r => rig.Log.Add("glide ended " + r), () =>
            {
                rig.Arbiter.Guard.RequestShutdown(() => rig.Arbiter.Close());
                return true;
            }, null, _ => installed = true, out LeaseCore lease);
            Assert.Equal(Admission.Admitted, a);
            Assert.False(installed);
            Assert.False(lease.IsActive);
            Assert.Equal(MotionEnd.Faulted, lease.EndReason);
            Assert.Equal("Volund is unloading", lease.EndDetail);
            Assert.Null(rig.Arbiter.Active);
        }

        [Fact]
        public void APreemptedHoldersNotificationThatTakesOwnershipEndsTheSuccessorBeforeTheClaimReturns()
        {
            var rig = new Rig();
            bool owned = true;
            rig.Arbiter.Authority = s => owned ? (MotionEnd?)null : MotionEnd.OwnershipLost;
            rig.Arbiter.TryStart(Player, Slide, r => owned = false, null, out LeaseCore old);
            var (a, successor, paid) = rig.Claim(S("mod.z", "glide", 5));
            Assert.Equal(Admission.Admitted, a);
            Assert.Equal(1, paid);
            Assert.Equal(MotionEnd.Preempted, old.EndReason);
            Assert.False(successor.IsActive);
            Assert.Equal(MotionEnd.OwnershipLost, successor.EndReason);
            Assert.Null(rig.Arbiter.Active);
        }

        [Fact]
        public void AStaleHoldersNotificationIsFollowedByTheDecisionBeforeRankAndGates()
        {
            var rig = new Rig();
            bool blocked = false;
            int gateAsked = 0;
            rig.Arbiter.AdmissionCheck = s => blocked ? "asleep" : null;
            rig.Arbiter.TryStart(Other, Slide, r => blocked = true, null, out LeaseCore stale);
            rig.Arbiter.Gates.Add(Armour, Player, null, (p, c) => { gateAsked++; return null; });
            var (a, lease, paid) = rig.Claim(Glide);
            Assert.Equal(MotionEnd.OwnershipLost, stale.EndReason);
            Assert.Equal(Admission.Blocked, a);
            Assert.Equal("asleep", rig.Arbiter.LastRefusal);
            Assert.Equal(0, gateAsked);
            Assert.Equal(0, paid);
            Assert.Null(lease);
        }

        // ------------------------------------------------------------------ unload

        [Fact]
        public void UnloadWithNoHolderClosesAdmission()
        {
            var rig = new Rig();
            rig.Arbiter.Close();
            int paid = 0;
            Assert.Equal(Admission.Closed, rig.Arbiter.TryStart(Player, Glide, _ => { }, () => { paid++; return true; }, out _));
            Assert.Equal(0, paid);
        }

        [Fact]
        public void AHoldersEndCallbackCannotClaimDuringUnload()
        {
            var rig = new Rig();
            Admission again = Admission.Admitted;
            rig.Arbiter.TryStart(Player, Glide, r => again = rig.Arbiter.TryStart(Player, Slide, _ => { }, null, out _), null, out LeaseCore lease);
            rig.Arbiter.Close();
            rig.Arbiter.End(lease, MotionEnd.Faulted, "unloading");
            Assert.Equal(Admission.Closed, again);
            Assert.Null(rig.Arbiter.Active);
        }

        // ------------------------------------------------------------------ wind factors

        private static readonly Source Gust = S("mod.s", "gust");
        private static readonly Source Breeze = S("mod.s", "breeze");

        [Fact]
        public void WindFactorsDefaultToOneMultiplyAndRestoreOnRemoval()
        {
            var f = new WindFactors();
            Assert.Equal(1f, f.FactorFor(Player, Gust));
            WindFactors.Entry armour = f.Add(Armour, Player, Gust, 0.15f);
            Assert.Equal(0.15f, f.FactorFor(Player, Gust), 5);
            WindFactors.Entry second = f.Add(S("mod.d", "cloak"), Player, Gust, 0.5f);
            Assert.Equal(0.075f, f.FactorFor(Player, Gust), 5);
            Assert.True(f.Remove(armour));
            Assert.False(f.Remove(armour));
            Assert.Equal(0.5f, f.FactorFor(Player, Gust), 5);
            f.Remove(second);
            Assert.Equal(1f, f.FactorFor(Player, Gust));
        }

        [Fact]
        public void RegistrationsOfADepartedPlayerAreDropped()
        {
            var gates = new ClaimGates(null);
            gates.Add(Armour, Player, null, (p, c) => "no");
            gates.Add(Armour, Other, null, (p, c) => "no");
            Assert.Equal(1, gates.RemoveWhere(s => ReferenceEquals(s, Player)));
            Assert.Equal(GateVerdict.Allowed, gates.Veto<object>(Player, Glide, null, null, out _));
            Assert.Equal(GateVerdict.Vetoed, gates.Veto<object>(Other, Glide, null, null, out string reason));
            Assert.Equal("no", reason);
            gates.Clear();
            Assert.Equal(0, gates.Count);

            var f = new WindFactors();
            f.Add(Armour, Player, Gust, 0.15f);
            f.Add(Armour, Other, Gust, 0.5f);
            Assert.Equal(1, f.RemoveWhere(s => ReferenceEquals(s, Player)));
            Assert.Equal(1f, f.FactorFor(Player, Gust));
            Assert.Equal(0.5f, f.FactorFor(Other, Gust), 5);
            f.Clear();
            Assert.Equal(1f, f.FactorFor(Other, Gust));
        }

        [Fact]
        public void AWindFactorTouchesOnlyItsSourceAndPlayer()
        {
            var f = new WindFactors();
            f.Add(Armour, Player, Gust, 0.15f);
            Assert.Equal(1f, f.FactorFor(Player, Breeze));
            Assert.Equal(1f, f.FactorFor(Other, Gust));
            // Matched by GUID and name; the priority on the key is irrelevant.
            Assert.Equal(0.15f, f.FactorFor(Player, S("mod.s", "gust", 3)), 5);
        }
    }
}

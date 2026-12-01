using Volund;
using Volund.Control;

namespace Volund.Tests
{
    /// <summary>
    /// The motion service's game-free core: who holds a player, payment ordering, pre-emption, and teardown. The game
    /// adapter (Game/MotionDriver.cs) runs every consumer step through <see cref="MotionArbiter.Run"/> and every end
    /// through <see cref="MotionArbiter.End"/>, so these rules are the ones the game applies.
    /// </summary>
    public class MotionArbiterTests
    {
        private sealed class Log
        {
            internal readonly List<string> Lines = new List<string>();
            internal readonly List<(LeaseCore lease, MotionEnd reason, LeaseCore successor)> Teardowns = new List<(LeaseCore, MotionEnd, LeaseCore)>();
            internal readonly List<string> Warnings = new List<string>();
        }

        private static (MotionArbiter arbiter, Log log) Make()
        {
            var log = new Log();
            var arbiter = new MotionArbiter((l, r, s) => log.Teardowns.Add((l, r, s)), w => log.Warnings.Add(w));
            return (arbiter, log);
        }

        private static readonly object Player = new object();

        private static Source S(string guid, string name, int priority = 0) => new Source(guid, name, priority);

        private static LeaseCore Start(MotionArbiter a, Source s, Log log, Func<bool> pay = null, object subject = null)
        {
            Admission r = a.TryStart(subject ?? Player, s, reason => log.Lines.Add($"{s.Name} ended {reason}"), pay, out LeaseCore lease);
            log.Lines.Add($"{s.Name} {r}");
            return lease;
        }

        // ------------------------------------------------------------------ ranking

        [Fact]
        public void HigherPriorityWinsWhicheverClaimsFirst()
        {
            Source high = S("mod.z", "high", 5), low = S("mod.a", "low", 0);

            var (a1, log1) = Make();
            Start(a1, low, log1);
            Start(a1, high, log1);
            Assert.Equal(high, a1.Active.Source);
            Assert.Equal(new[] { "low Admitted", "low ended Preempted", "high Admitted" }, log1.Lines);

            var (a2, log2) = Make();
            Start(a2, high, log2);
            Start(a2, low, log2);
            Assert.Equal(high, a2.Active.Source);
            Assert.Equal(new[] { "high Admitted", "low Outranked" }, log2.Lines);
        }

        [Theory]
        [InlineData("a.mod", "x", "b.mod", "x")] // equal priority: ordinal GUID
        [InlineData("same.mod", "alpha", "same.mod", "beta")] // same GUID: ordinal name
        [InlineData("B.mod", "x", "a.mod", "x")] // ordinal, not culture: upper case sorts first
        public void TiesBreakByGuidThenNameRegardlessOfOrder(string winGuid, string winName, string loseGuid, string loseName)
        {
            Source win = S(winGuid, winName), lose = S(loseGuid, loseName);
            Assert.True(Source.CompareRank(win, lose) < 0);
            Assert.True(Source.CompareRank(lose, win) > 0);

            foreach (bool winnerFirst in new[] { true, false })
            {
                var (a, log) = Make();
                if (winnerFirst)
                {
                    Start(a, win, log);
                    Start(a, lose, log);
                }
                else
                {
                    Start(a, lose, log);
                    Start(a, win, log);
                }
                Assert.Equal(win, a.Active.Source);
            }
        }

        [Fact]
        public void SameSourceTwiceIsADuplicateAndChargesNothing()
        {
            var (a, log) = Make();
            LeaseCore first = Start(a, S("m", "x"), log);
            int paid = 0;
            Admission r = a.TryStart(Player, S("m", "x", 99), _ => { }, () => { paid++; return true; }, out LeaseCore second);
            Assert.Equal(Admission.Duplicate, r);
            Assert.Null(second);
            Assert.Equal(0, paid);
            Assert.Same(first, a.Active);
        }

        // ------------------------------------------------------------------ payment

        [Fact]
        public void LowerRankedClaimNeverPays()
        {
            var (a, log) = Make();
            Start(a, S("m", "holder", 1), log);
            int paid = 0;
            Admission r = a.TryStart(Player, S("m", "loser", 0), _ => log.Lines.Add("loser ended"), () => { paid++; return true; }, out LeaseCore lease);
            Assert.Equal(Admission.Outranked, r);
            Assert.Null(lease);
            Assert.Equal(0, paid);
            Assert.DoesNotContain("loser ended", log.Lines);
        }

        [Fact]
        public void RefusedPaymentLeavesThePreviousHolderRunning()
        {
            var (a, log) = Make();
            LeaseCore holder = Start(a, S("m", "holder"), log);
            int paid = 0;
            LeaseCore challenger = Start(a, S("m", "challenger", 3), log, () => { paid++; return false; });
            Assert.Null(challenger);
            Assert.Equal(1, paid);
            Assert.Same(holder, a.Active);
            Assert.True(holder.IsActive);
            Assert.Empty(log.Teardowns);
            Assert.Equal(new[] { "holder Admitted", "challenger PaymentRefused" }, log.Lines);
        }

        [Fact]
        public void ThrowingPaymentCountsAsRefused()
        {
            var (a, log) = Make();
            LeaseCore lease = Start(a, S("m", "x"), log, () => throw new InvalidOperationException("boom"));
            Assert.Null(lease);
            Assert.Null(a.Active);
            Assert.False(a.Admitting);
            Assert.Single(log.Warnings);
        }

        [Fact]
        public void PaymentCannotStartAnotherClaim()
        {
            var (a, log) = Make();
            Admission inner = Admission.Admitted;
            LeaseCore outer = Start(a, S("m", "outer"), log, () =>
            {
                inner = a.TryStart(Player, S("m", "inner", 9), _ => { }, null, out _);
                return true;
            });
            Assert.Equal(Admission.Busy, inner);
            Assert.Same(outer, a.Active);
        }

        // ------------------------------------------------------------------ pre-emption

        [Fact]
        public void PreemptionCommitsTheNewLeaseBeforeNotifyingTheOld()
        {
            var (a, log) = Make();
            LeaseCore seenActive = null;
            a.TryStart(Player, S("m", "old"), _ => seenActive = a.Active, null, out LeaseCore old);
            a.TryStart(Player, S("m", "new", 1), _ => { }, null, out LeaseCore fresh);
            Assert.Same(fresh, seenActive);
            Assert.False(old.IsActive);
            Assert.Equal(MotionEnd.Preempted, old.EndReason);
            var t = Assert.Single(log.Teardowns);
            Assert.Same(old, t.lease);
            Assert.Equal(MotionEnd.Preempted, t.reason);
            Assert.Same(fresh, t.successor);
        }

        [Fact]
        public void AClaimOnADifferentPlayerEndsTheStaleLeaseAsOwnershipLost()
        {
            var (a, log) = Make();
            LeaseCore old = Start(a, S("m", "x", 5), log);
            LeaseCore fresh = Start(a, S("m", "y", 0), log, subject: new object());
            Assert.NotNull(fresh);
            Assert.Equal(MotionEnd.OwnershipLost, old.EndReason);
            Assert.Null(log.Teardowns.Single().successor);
        }

        // ------------------------------------------------------------------ admission order

        [Fact]
        public void APreemptedHoldersEndCallbackCannotClaimAgainAndTheWinnerStaysInstalled()
        {
            var (a, log) = Make();
            Admission inner = Admission.Admitted;
            int innerPaid = 0;
            a.TryStart(Player, S("m", "A"), endedA =>
            {
                inner = a.TryStart(Player, S("m", "C", 9), _ => log.Lines.Add("C ended"), () => { innerPaid++; return true; }, out LeaseCore _);
            }, null, out LeaseCore holderA);
            int paidB = 0;
            var installed = new List<string>();
            Admission rb = a.TryStart(Player, S("m", "B", 5), _ => log.Lines.Add("B ended"), () => { paidB++; return true; },
                l => installed.Add("prepare " + l.IsActive), l => installed.Add("install " + l.IsActive), out LeaseCore b);
            Assert.Equal(Admission.Admitted, rb);
            Assert.Equal(Admission.Busy, inner);
            Assert.Equal(0, innerPaid);
            Assert.Equal(1, paidB);
            Assert.Same(b, a.Active);
            Assert.True(b.IsActive);
            Assert.Equal(new[] { "prepare False", "install True" }, installed);
            Assert.Equal(MotionEnd.Preempted, holderA.EndReason);
            Assert.DoesNotContain("B ended", log.Lines);

            // The successor releases at once: its own teardown, with no successor, hands the body back.
            a.End(b, MotionEnd.Released);
            Assert.Equal((MotionEnd.Released, (LeaseCore)null), (log.Teardowns.Last().reason, log.Teardowns.Last().successor));
            Assert.Null(a.Active);
            Assert.Single(log.Lines, l => l == "B ended");
        }

        [Fact]
        public void AFailingPrepareChargesNothingAndChangesNothing()
        {
            var (a, log) = Make();
            LeaseCore holder = Start(a, S("m", "holder"), log);
            int paid = 0;
            Assert.Throws<InvalidOperationException>(() =>
                a.TryStart(Player, S("m", "x", 3), _ => { }, () => { paid++; return true; }, (Action<LeaseCore>)(_ => throw new InvalidOperationException("binding")), null, out LeaseCore _));
            Assert.Equal(0, paid);
            Assert.Same(holder, a.Active);
            Assert.False(a.Admitting);
            Assert.Empty(log.Teardowns);
        }

        [Fact]
        public void AFailingInstallEndsTheNewLeaseAndHandsTheBodyBack()
        {
            var (a, log) = Make();
            LeaseCore holder = Start(a, S("m", "holder"), log);
            Admission r = a.TryStart(Player, S("m", "x", 3), _ => log.Lines.Add("x ended"), null, null, _ => throw new Exception("install"), out LeaseCore x);
            Assert.Equal(Admission.Admitted, r);
            Assert.False(x.IsActive);
            Assert.Equal(MotionEnd.Faulted, x.EndReason);
            Assert.Equal(MotionEnd.Preempted, holder.EndReason);
            Assert.Null(a.Active);
            // The pre-empted holder is told after the failed successor ended, so the body goes back to the game.
            Assert.Null(log.Teardowns.Single(t => t.lease == holder).successor);
        }

        [Fact]
        public void APreemptedHolderThatEndsTheWinnerInItsCallbackLeavesAPaidButEndedLease()
        {
            var (a, log) = Make();
            a.TryStart(Player, S("m", "A"), _ => a.End(a.Active, MotionEnd.Blocked), null, out _);
            int ends = 0;
            Admission r = a.TryStart(Player, S("m", "B", 1), _ => ends++, () => true, out LeaseCore b);
            Assert.Equal(Admission.Admitted, r);
            Assert.False(b.IsActive);
            Assert.Equal(MotionEnd.Blocked, b.EndReason);
            Assert.Equal(1, ends);
            Assert.Null(a.Active);
        }

        // ------------------------------------------------------------------ ending

        public static IEnumerable<object[]> EndReasons() =>
            Enum.GetValues(typeof(MotionEnd)).Cast<MotionEnd>().Where(r => r != MotionEnd.Preempted).Select(r => new object[] { r });

        [Theory]
        [MemberData(nameof(EndReasons))]
        public void EveryEndReasonTearsDownOnceThenNotifiesOnce(MotionEnd reason)
        {
            var (a, log) = Make();
            var order = new List<string>();
            var arbiter = new MotionArbiter((l, r, s) => order.Add($"teardown {r} {(s == null ? "none" : "successor")}"), null);
            arbiter.TryStart(Player, S("m", "x"), r => order.Add($"ended {r}"), null, out LeaseCore lease);
            Assert.True(arbiter.End(lease, reason));
            Assert.False(arbiter.End(lease, reason));
            Assert.False(arbiter.End(lease, MotionEnd.Faulted));
            Assert.Equal(new[] { $"teardown {reason} none", $"ended {reason}" }, order);
            Assert.Null(arbiter.Active);
            Assert.Equal(reason, lease.EndReason);
        }

        [Fact]
        public void ReleasingFromInsideTheEndNotificationIsHarmless()
        {
            var (a, log) = Make();
            int ends = 0;
            LeaseCore lease = null;
            a.TryStart(Player, S("m", "x"), r =>
            {
                ends++;
                a.End(lease, MotionEnd.Released); // re-entrant release
            }, null, out lease);
            a.End(lease, MotionEnd.Released);
            Assert.Equal(1, ends);
            Assert.Single(log.Teardowns);
        }

        [Fact]
        public void ReleasingFromInsideTeardownIsHarmless()
        {
            int ends = 0;
            MotionArbiter a = null;
            LeaseCore lease = null;
            a = new MotionArbiter((l, r, s) => a.End(l, MotionEnd.Faulted), null);
            a.TryStart(Player, S("m", "x"), _ => ends++, null, out lease);
            a.End(lease, MotionEnd.Blocked);
            Assert.Equal(1, ends);
            Assert.Equal(MotionEnd.Blocked, lease.EndReason);
        }

        [Fact]
        public void NoEndNotificationCanClaimAgain()
        {
            var (a, log) = Make();
            Admission again = Admission.Admitted;
            a.TryStart(Player, S("m", "x"), r0 => again = a.TryStart(Player, S("m", "x"), r1 => { }, null, out LeaseCore _), null, out LeaseCore first);
            a.End(first, MotionEnd.Released);
            Assert.Equal(Admission.Busy, again);
            Assert.Null(a.Active);
            // After the callback has returned, claims work again.
            Assert.Equal(Admission.Admitted, a.TryStart(Player, S("m", "x"), _ => { }, null, out _));
        }

        [Fact]
        public void ThrowingCallbacksAreReportedAndNeverStrandTheLease()
        {
            var warnings = new List<string>();
            var a = new MotionArbiter((l, r, s) => throw new Exception("teardown"), warnings.Add);
            a.TryStart(Player, S("m", "x"), _ => throw new Exception("ended"), null, out LeaseCore lease);
            Assert.True(a.End(lease, MotionEnd.Released));
            Assert.False(lease.IsActive);
            Assert.Null(a.Active);
            Assert.Equal(2, warnings.Count);
        }

        // ------------------------------------------------------------------ ranked registrations

        [Fact]
        public void RankedSetOrdersByRankWhateverTheRegistrationOrder()
        {
            Source[] sources = { S("b", "x", 0), S("a", "y", 0), S("c", "z", 2), S("a", "x", 0) };
            string Order(IEnumerable<Source> add)
            {
                var set = new RankedSet<string>();
                foreach (Source s in add) Assert.True(set.Add(s, s.PluginGuid + "/" + s.Name));
                return string.Join(" ", set.Snapshot.Select(e => e.Value));
            }
            string forward = Order(sources);
            string backward = Order(sources.Reverse());
            Assert.Equal("c/z a/x a/y b/x", forward);
            Assert.Equal(forward, backward);
        }

        [Fact]
        public void RankedSetSnapshotIsStableWhileChanging()
        {
            var set = new RankedSet<string>();
            set.Add(S("a", "1"), "one");
            set.Add(S("a", "2"), "two");
            var snapshot = set.Snapshot;
            set.Remove("one");
            set.Add(S("a", "0"), "zero");
            Assert.Equal(new[] { "one", "two" }, snapshot.Select(e => e.Value));
            Assert.Equal(new[] { "zero", "two" }, set.Snapshot.Select(e => e.Value));
            Assert.False(set.Add(S("a", "2", 7), "again"));
        }
    }
}

using Volund;
using Volund.Control;

namespace Volund.Tests
{
    /// <summary>
    /// The motion driver's prefixes, decided by <see cref="TickFlow"/>, with a fake game side: every consumer callback is
    /// followed by the one check, and a failure writes nothing and refuses the tick (the game's branch is skipped).
    /// </summary>
    public class TickFlowTests
    {
        private sealed class Body
        {
            internal bool Owned = true, Alive = true, Controllable = true;
        }

        /// <summary>
        /// The game side, faked. Wind samples and the step are consumer code: like the real port, it runs each through a
        /// wrapper in the arbiter's guard, followed by the arbiter's decision, and stops sampling at the first failure.
        /// </summary>
        private sealed class FakePort : ITickPort
        {
            internal readonly Body B;
            internal readonly List<string> Writes = new List<string>();
            internal readonly List<Action> Samples = new List<Action>();
            internal bool Refused;
            internal StepKind Next = StepKind.Drive;
            internal Action OnStep;
            internal MotionArbiter Arbiter;
            private StepKind _last;
            private readonly ConsumerAction<int> _sample, _step;

            internal FakePort(Body b)
            {
                B = b;
                _sample = new ConsumerAction<int>(i => Samples[i]());
                _step = new ConsumerAction<int>(_ =>
                {
                    OnStep?.Invoke();
                    _last = Next;
                });
            }

            internal Action OnMeasure
            {
                set => Samples.Add(value);
            }

            public bool Measure(LeaseCore lease)
            {
                for (int i = 0; i < Samples.Count; i++)
                {
                    bool go = _sample.Call(Arbiter.Guard, i, Arbiter.Decision, lease, out string error);
                    if (error != null) throw new InvalidOperationException(error);
                    if (!go) return false;
                }
                return true;
            }

            public bool Step(LeaseCore lease, out string error) => _step.Call(Arbiter.Guard, 0, Arbiter.Decision, lease, out error);

            public StepKind LastStep => _last;
            public void ApplyDrive() => Writes.Add("drive");
            public void ApplyWalk() => Writes.Add("walk");
            public bool GameMayRun() => !Arbiter.Closed && B.Owned && B.Alive && B.Controllable;
            public void Refuse() => Refused = true;
        }

        private static readonly object Player = new object();
        private static Source S(string n, int p = 0) => new Source("mod", n, p);

        private static (MotionArbiter, Body, FakePort, LeaseCore, List<string>) Rig()
        {
            var body = new Body();
            var ends = new List<string>();
            var a = new MotionArbiter((l, r, s) => { }, null)
            {
                Authority = s => !body.Alive ? MotionEnd.WorldLeft : !body.Owned ? MotionEnd.OwnershipLost : !body.Controllable ? MotionEnd.Blocked : (MotionEnd?)null,
            };
            a.TryStart(Player, S("holder"), r => ends.Add(r.ToString()), null, out LeaseCore lease);
            return (a, body, new FakePort(body) { Arbiter = a }, lease, ends);
        }

        [Fact]
        public void AnOrdinaryDriveWritesAndSkipsTheGameBranch()
        {
            var (a, _, port, lease, _) = Rig();
            Assert.True(TickFlow.BeforeMotion(a, lease, port));
            Assert.False(TickFlow.Branch(a, lease, port));
            Assert.Equal(new[] { "drive" }, port.Writes);
            Assert.False(port.Refused);
        }

        [Fact]
        public void AGateThatTransfersOwnershipRefusesTheWholeTickAndNothingIsWritten()
        {
            var (a, body, port, lease, ends) = Rig();
            a.Gates.Add(S("gate"), Player, null, (p, c) => { body.Owned = false; return null; });
            bool prefix = TickFlow.BeforeMotion(a, lease, port);
            Assert.False(prefix); // UpdateMotion is skipped: the game already passed its own owner check
            Assert.True(port.Refused);
            Assert.Empty(port.Writes);
            Assert.Equal(new[] { "OwnershipLost" }, ends);
        }

        [Fact]
        public void AStepThatTransfersOwnershipRefusesTheTickAndNothingIsWritten()
        {
            var (a, body, port, lease, ends) = Rig();
            port.OnStep = () => body.Owned = false;
            Assert.False(TickFlow.Branch(a, lease, port));
            Assert.True(port.Refused);
            Assert.Empty(port.Writes);
            Assert.Equal(new[] { "OwnershipLost" }, ends);
        }

        [Fact]
        public void AWindSampleThatBlocksThePlayerRefusesTheTickBeforeTheStep()
        {
            var (a, body, port, lease, ends) = Rig();
            bool stepped = false;
            port.OnMeasure = () => body.Controllable = false;
            port.OnStep = () => stepped = true;
            Assert.False(TickFlow.Branch(a, lease, port));
            Assert.False(stepped);
            Assert.True(port.Refused);
            Assert.Empty(port.Writes);
            Assert.Equal(new[] { "Blocked" }, ends);
        }

        [Fact]
        public void AnEndCallbackThatDestroysThePlayerOnFinishRefusesTheTick()
        {
            var body = new Body();
            var a = new MotionArbiter((l, r, s) => { }, null) { Authority = s => body.Alive ? (MotionEnd?)null : MotionEnd.WorldLeft };
            a.TryStart(Player, S("holder"), r => body.Alive = false, null, out LeaseCore lease);
            var port = new FakePort(body) { Next = StepKind.Finish, Arbiter = a };
            Assert.False(TickFlow.Branch(a, lease, port)); // the game's branch must not run for a destroyed player
            Assert.True(port.Refused);
            Assert.Empty(port.Writes);
            Assert.False(lease.IsActive);
        }

        [Fact]
        public void AnOrdinaryFinishLetsTheGameRun()
        {
            var (a, _, port, lease, ends) = Rig();
            port.Next = StepKind.Finish;
            Assert.True(TickFlow.Branch(a, lease, port));
            Assert.False(port.Refused);
            Assert.Equal(new[] { "Released" }, ends);
        }

        [Fact]
        public void AStepThatLetsGoIsAppliedWhenItReturnsAndNothingIsWritten()
        {
            var (a, _, port, lease, ends) = Rig();
            port.OnStep = () => a.Guard.Defer(() => a.End(lease, MotionEnd.Released)); // what MotionLease.Dispose does
            Assert.True(TickFlow.Branch(a, lease, port)); // ours, alive, controllable: the game walks
            Assert.Empty(port.Writes);
            Assert.Equal(new[] { "Released" }, ends);
        }

        [Fact]
        public void APaymentThatShutsTheProviderDownLeavesAnEndedLeaseAndNoHolder()
        {
            var a = new MotionArbiter((l, r, s) => { }, null);
            var ends = new List<string>();
            Admission r = a.TryStart(Player, S("x"), e => ends.Add(e.ToString()), () =>
            {
                // What unloading Volund does from inside a callback: deferred until the claim has returned.
                a.Guard.Defer(() =>
                {
                    a.Close();
                    if (a.Active != null) a.End(a.Active, MotionEnd.Faulted, "Volund is unloading");
                });
                return true;
            }, out LeaseCore lease);
            Assert.Equal(Admission.Admitted, r);
            Assert.False(lease.IsActive);
            Assert.Equal(new[] { "Faulted" }, ends);
            Assert.Null(a.Active);
            Assert.Equal(Admission.Closed, a.TryStart(Player, S("y"), _ => { }, null, out _));
        }

        [Fact]
        public void AGateThatShutsTheProviderDownIsAppliedAfterTheGateAndTheTickIsRefused()
        {
            var (a, _, port, lease, ends) = Rig();
            a.Gates.Add(S("gate"), Player, null, (p, c) =>
            {
                a.Guard.Defer(() => a.Close());
                return null;
            });
            Assert.False(TickFlow.BeforeMotion(a, lease, port));
            Assert.True(port.Refused);
            Assert.Equal(new[] { "Faulted" }, ends);
        }

        [Fact]
        public void ACallbackCannotClaimAndItsRegistrationWaitsUntilItReturns()
        {
            var (a, _, port, lease, _) = Rig();
            Admission nested = Admission.Admitted;
            int gatesDuringStep = -1;
            port.OnStep = () =>
            {
                nested = a.TryStart(Player, S("other", 9), _ => { }, null, out _);
                a.Guard.Defer(() => a.Gates.Add(S("late"), Player, null, (p, c) => null));
                gatesDuringStep = a.Gates.Count;
            };
            TickFlow.Branch(a, lease, port);
            Assert.Equal(Admission.Busy, nested);
            Assert.Equal(0, gatesDuringStep);
            Assert.Equal(1, a.Gates.Count);
        }


        [Fact]
        public void AThrowingStepEndsTheLeaseFaultedOnceAndTheGameMayWalk()
        {
            var warnings = new List<string>();
            var body = new Body();
            var ends = new List<string>();
            var a = new MotionArbiter((l, r, s) => { }, warnings.Add);
            a.TryStart(Player, S("holder"), r => ends.Add(r.ToString()), null, out LeaseCore lease);
            var port = new FakePort(body) { Arbiter = a, OnStep = () => throw new NullReferenceException("step") };
            Assert.True(TickFlow.Branch(a, lease, port));
            Assert.Empty(port.Writes);
            Assert.Equal(new[] { "Faulted" }, ends);
            Assert.Single(warnings);
            Assert.False(TickFlow.Branch(a, lease, port)); // ended: refused, never stepped again
            Assert.Single(ends);
        }

        [Fact]
        public void TheFirstSampleThatInvalidatesTheFrameStopsSamplingAndTheStep()
        {
            var (a, body, port, lease, ends) = Rig();
            int second = 0;
            bool stepped = false;
            port.OnMeasure = () => body.Owned = false;
            port.OnMeasure = () => second++;
            port.OnStep = () => stepped = true;
            Assert.False(TickFlow.Branch(a, lease, port));
            Assert.Equal(0, second);
            Assert.False(stepped);
            Assert.True(port.Refused);
            Assert.Equal(new[] { "OwnershipLost" }, ends);
        }

        [Fact]
        public void AShutdownRequestedByTheStepRefusesTheTickEvenForAPlayerStillOurs()
        {
            var (a, _, port, lease, ends) = Rig();
            port.OnStep = () => a.Guard.RequestShutdown(() =>
            {
                a.Close();
                if (a.Active != null) a.End(a.Active, MotionEnd.Faulted, "Volund is unloading");
            });
            Assert.False(TickFlow.Branch(a, lease, port)); // not handed to the game's walking while unloading
            Assert.True(port.Refused);
            Assert.Empty(port.Writes);
            Assert.Equal(new[] { "Faulted" }, ends);
        }

        [Fact]
        public void AShutdownRequestedInsideANestedCallbackIsVisibleToTheInnerDecisionAtOnce()
        {
            var guard = new CallbackGuard(null);
            var inner = new ConsumerAction<int>(_ => guard.RequestShutdown(() => { }));
            bool ran = false;
            var outer = new ConsumerAction<int>(n =>
            {
                bool go = inner.Call<object>(guard, n, null, null, out _);
                Assert.False(go); // the shutdown is still deferred (the outer callback runs), but the decision sees it
                Assert.True(guard.InCallback);
            });
            guard.RequestShutdown(() => ran = true);
            Assert.True(ran); // outside any callback it applies at once
            guard.Reopen();
            Assert.False(outer.Call<object>(guard, 0, null, null, out string error));
            Assert.Null(error);
        }
    }
}

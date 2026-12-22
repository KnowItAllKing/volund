using System;
using System.Numerics;
using Volund.Control;

namespace Volund.Bodies
{
    /// <summary>Experimental. One loaded incarnation of a non-player dynamic body, the same handle for each lease on it. A
    /// replacement view gets a different handle, including when it has the same network identity.</summary>
    public sealed class BodySubject
    {
        private readonly MotionArbiter _claims;
        private bool _claiming;

        internal IBodyAdapter Adapter { get; private set; }

        internal bool Closed => _claims.Closed;

        internal BodySubject(CallbackGuard guard, Action<string> warn)
        {
            _claims = new MotionArbiter((lease, reason, successor) => EndAdapter(successor != null), warn, guard)
            {
                Authority = subject => Adapter.Authority,
            };
        }

        private void EndAdapter(bool successor)
        {
            var adapter = Adapter;
            if (!successor && !_claiming) Adapter = null;
            adapter.End(successor);
        }

        internal BodyLease Claim(IBodyAdapter adapter, Source source, Func<BodyFrame, float, Vector3> step, Action<MotionEnd> ended)
        {
            if (step == null) throw new ArgumentNullException(nameof(step));
            if (_claims.Admitting) return null;
            var wrapped = new ConsumerFunc<BodyFrame, float, Vector3>(step);
            if (_claims.Active == null) Adapter = adapter;
            _claiming = true;
            try
            {
                Admission result = _claims.TryStart(this, source, ended, null, null,
                    core => core.Payload = new BodyLease(_claims, core, wrapped), out var lease);
                return result == Admission.Admitted && _claims.Verify(lease) ? (BodyLease)lease.Payload : null;
            }
            finally
            {
                _claiming = false;
                if (_claims.Active == null) Adapter = null;
            }
        }

        /// <summary>Registers a refusal for the named claimant sources; null or an empty array applies it to every source.
        /// Return null to allow the claim. The gate is checked at admission, before each driven command and when a lease
        /// pauses locomotion; refusing a held lease ends it with MotionEnd.Blocked. After the callback Volund rechecks
        /// the claim: a transfer or shutdown during the callback, or the release of the lease being checked, cancels the
        /// decision. Releasing the current holder while a new claim is checked does not.
        /// <para>The gate stays until you dispose it, also when no lease is left, so dispose it once it should no longer
        /// refuse. It ends with the loaded body: when the body is unloaded, its view or network record is replaced, Volund
        /// faults while moving it, or the service stops. A body that is loaded again has no gate.</para></summary>
        public IDisposable Gate(Source owner, Source[] claimants, Func<BodySubject, string> refusal)
        {
            var gate = ClaimGates.Create(owner, this, claimants == null ? null : (Source[])claimants.Clone(),
                ConsumerFunc<object, Source, string>.Narrowed<BodySubject>(refusal));
            _claims.Guard.DeferRegistration(() => _claims.Gates.Insert(gate));
            return new GateRegistration(_claims, gate);
        }

        private sealed class GateRegistration : IDisposable
        {
            private readonly MotionArbiter _claims;
            private readonly ClaimGates.Gate _gate;
            internal GateRegistration(MotionArbiter claims, ClaimGates.Gate gate) { _claims = claims; _gate = gate; }
            public void Dispose() => _claims.Guard.Defer(() => _claims.Gates.Remove(_gate));
        }

        /// <summary>Whether the named source holds the active body lease.</summary>
        public bool IsClaimedBy(Source source) => _claims.Active is LeaseCore core &&
            core.IsActive && core.Source.SameKey(source) && Adapter.Authority == null;

        internal bool CanClaim(Source source) => !_claims.Closed && !_claims.Admitting &&
            (_claims.Active == null || Source.CompareRank(source, _claims.Active.Source) <= 0);

        internal bool SuppressDecision()
        {
            var core = _claims.Active;
            if (core == null) return false;
            if (!_claims.Verify(core)) return true;
            var lease = (BodyLease)core.Payload;
            return lease.Enabled || !lease.PassiveReservation;
        }

        internal bool FixedStep(float dt)
        {
            var core = _claims.Active;
            if (core == null) return false;
            if (!_claims.Verify(core)) return true;
            var lease = (BodyLease)core.Payload;
            if (!lease.Enabled) return false;
            if (!_claims.CheckGates(core)) return true;
            BodyFrame frame = Adapter.Measure();
            if (!lease.Step.Call(_claims.Guard, frame, dt, _claims.Decision, core, out var velocity, out var error))
                return true;
            if (error != null || !float.IsFinite(velocity.LengthSquared()))
            {
                _claims.StepFaulted(core, error ?? "invalid velocity");
                return true;
            }
            if (lease.StopSpin && Adapter is IBodySpin spin) spin.StopSpin();
            Adapter.Write(velocity);
            ++lease.CommandsApplied;
            return true;
        }

        internal void Check()
        {
            if (_claims.Active != null) _claims.Verify(_claims.Active);
        }

        internal void Close(MotionEnd reason = MotionEnd.WorldLeft)
        {
            _claims.Close();
            _claims.Guard.Defer(() => _claims.End(_claims.Active, reason));
        }
    }

    /// <summary>Experimental. Measurements from the current owned fixed step, in world space.</summary>
    public readonly struct BodyFrame
    {
        /// <summary>World-space location of the creature centre in metres.</summary>
        public readonly Vector3 Center;
        /// <summary>Body velocity after the last physics solve, in metres per second.</summary>
        public readonly Vector3 SolvedVelocity;
        /// <summary>World gravity in metres per second squared.</summary>
        public readonly Vector3 Gravity;
        /// <summary>For a creature, the game's last ground normal. For a loose drop, always world up.</summary>
        public readonly Vector3 ContactNormal;
        /// <summary>World velocity of the supporting body at the creature centre.</summary>
        public readonly Vector3 SupportVelocity;
        /// <summary>Observed contact count since the previous fixed-step command.</summary>
        public readonly int ContactCount;
        /// <summary>Point and normal of the steepest observed contact, if ContactCount is positive.</summary>
        public readonly Vector3 ContactPoint, SteepestNormal;
        /// <summary>Dynamic mass in kilograms.</summary>
        public readonly float Mass;
        /// <summary>Whether this frame found ground support. A creature uses the game's grounded state. A loose drop casts
        /// a short ray down for fixed ground, and on its first measurement also sweeps its body a short way down.</summary>
        public readonly bool Supported;

        /// <summary>Scene queries for this body, when the adapter supplies them. Use it during the step that supplied the
        /// frame: the object is shared, and the next measurement replaces its body bounds and prepared corridor.</summary>
        public readonly IBodyPath Path;
        /// <summary>Bounding radius of the measured body in metres.</summary>
        public readonly float Radius;
        /// <summary>Vertical distance from the body centre to the bottom of its bounds, in metres.</summary>
        public readonly float Bottom;

        internal BodyFrame(Vector3 center, Vector3 velocity, Vector3 gravity, Vector3 normal, float mass, bool supported,
            int contacts = 0, Vector3 point = default, Vector3 steepest = default, Vector3 supportVelocity = default,
            IBodyPath path = null, float radius = 0, float bottom = 0)
        {
            Path = path;
            Radius = radius;
            Bottom = bottom;
            Center = center;
            SolvedVelocity = velocity;
            Gravity = gravity;
            ContactNormal = normal;
            Mass = mass;
            Supported = supported;
            ContactCount = contacts;
            ContactPoint = point;
            SteepestNormal = steepest;
            SupportVelocity = supportVelocity;
        }
    }

    /// <summary>Experimental. A single ranked writer. Disposal and activation are idempotent.</summary>
    public sealed class BodyLease : IDisposable
    {
        private readonly MotionArbiter _claims;
        private readonly LeaseCore _core;
        internal readonly ConsumerFunc<BodyFrame, float, Vector3> Step;
        internal bool Enabled;
        internal bool PassiveReservation, StopSpin;
        private bool _locomotionPaused;
        /// <summary>Zero angular velocity on successful commands to a loose body. Collisions still resolve normally.</summary>
        public void SuppressSpinWhileDriven() => StopSpin = true;

        /// <summary>Allow normal AI while a dormant reservation awaits its commit.</summary>
        public void DeferControlUntilActivation() => PassiveReservation = true;

        /// <summary>Stop an owned creature's locomotion and suppress new AI decisions during a reservation. The first
        /// successful call sets the rigidbody's whole velocity, vertical included, to zero. Physics and collisions continue.
        /// Spring or velocity commands still require activation. Returns false inside a Volund callback.</summary>
        public bool PauseLocomotion()
        {
            if (_claims.Guard.InCallback || Enabled || !(Subject.Adapter is IBodyLocomotion movement) ||
                !_claims.Verify(_core) || !_claims.CheckGates(_core) || !_claims.Verify(_core)) return false;
            if (!_locomotionPaused) movement.StopLocomotion();
            _locomotionPaused = true;
            PassiveReservation = false;
            return true;
        }

        internal BodyLease(MotionArbiter claims, LeaseCore core, ConsumerFunc<BodyFrame, float, Vector3> step)
        {
            _claims = claims;
            _core = core;
            Step = step;
        }

        /// <summary>Enables fixed-step commands if this is still the current owned lease. Returns false inside a Volund
        /// callback.</summary>
        public bool Activate()
        {
            if (_claims.Guard.InCallback || !_claims.Verify(_core)) return false;
            Enabled = true;
            return true;
        }

        /// <summary>Identifies the loaded body held by this lease.</summary>
        public BodySubject Subject => (BodySubject)_core.Subject;
        /// <summary>True until this lease ends.</summary>
        public bool IsActive => _core.IsActive;
        /// <summary>Successful fixed-step velocity writes on this lease.</summary>
        public long CommandsApplied { get; internal set; }

        /// <summary>Ends this lease once, deferred when called inside a callback. An end with no successor lease does not
        /// write the body's rigidbody velocity. While the body adapter is still usable, on a living creature this machine owns
        /// and the lease drove or paused, the walking velocity and move direction are set to zero and the AI path is cleared, so
        /// its own movement starts again from rest.</summary>
        public void Dispose() => _claims.Guard.Defer(() => _claims.End(_core, MotionEnd.Released));
    }

    internal interface IBodyLocomotion
    {
        void StopLocomotion();
    }

    internal interface IBodySpin
    {
        void StopSpin();
    }

    internal interface IBodyAdapter
    {
        MotionEnd? Authority { get; }
        BodyFrame Measure();
        void Write(Vector3 velocity);
        void End(bool successor);
    }
}

using System.Numerics;
using Volund.Bodies;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>Scripted body with the provider's claim and fixed-step rules.</summary>
    public sealed class BodyKit
    {
        internal enum Kind { Both, Creature, Loose }

        private abstract class Adapter : IBodyAdapter
        {
            internal bool Owned = true, Present = true;
            internal BodyPathKit Path;
            internal int Stack = 1, ClaimedStack = 1;
            internal bool Held;
            internal int Writes;
            internal Vector3 Velocity, Center;
            internal bool Integrate;
            internal int Contacts;
            internal Vector3 ContactPoint, Steepest;
            internal virtual bool ReportsContacts => true;
            internal virtual bool TracksStack => false;
            public MotionEnd? Authority => !Owned || !Present ? MotionEnd.OwnershipLost :
                TracksStack && Stack != ClaimedStack ? MotionEnd.Blocked : null;
            public BodyFrame Measure() => ReportsContacts && Contacts > 0
                ? new BodyFrame(Center, Velocity, -Vector3.UnitY * 10, Vector3.UnitY, 40, true, Contacts, ContactPoint, Steepest, path: Path, radius: .2f, bottom: .1f)
                : new BodyFrame(Center, Velocity, -Vector3.UnitY * 10, Vector3.UnitY, 40, true, path: Path, radius: .2f, bottom: .1f);
            internal int SpinStops;
            internal int LocomotionStops;
            public void StopLocomotion() { Velocity = Vector3.Zero; ++LocomotionStops; }
            public void StopSpin() => ++SpinStops;
            public void Write(Vector3 velocity) { Velocity = velocity; ++Writes; }
            public void End(bool successor) { if (!successor) Held = false; }
        }

        private sealed class MixedAdapter : Adapter, IBodySpin, IBodyLocomotion { }
        private sealed class CreatureAdapter : Adapter, IBodyLocomotion { }
        private sealed class LooseAdapter : Adapter, IBodySpin
        {
            internal override bool ReportsContacts => false;
            internal override bool TracksStack => true;
        }

        private readonly Adapter _adapter;
        private readonly CallbackGuard _guard;
        private readonly System.Collections.Generic.List<BodySubject> _subjects;
        /// <summary>Create an owned, present body with no active lease.</summary>
        public BodyKit() : this(new CallbackGuard(null), new System.Collections.Generic.List<BodySubject>()) { }
        private BodyKit(CallbackGuard guard, System.Collections.Generic.List<BodySubject> subjects, Kind kind = Kind.Both)
        {
            _adapter = kind switch
            {
                Kind.Creature => new CreatureAdapter(),
                Kind.Loose => new LooseAdapter(),
                _ => new MixedAdapter()
            };
            _guard = guard;
            _subjects = subjects;
            Subject = new BodySubject(_adapter, guard, null);
            subjects.Add(Subject);
        }

        internal BodyKit(CallbackGuard guard, Kind kind = Kind.Both)
            : this(guard, new System.Collections.Generic.List<BodySubject>(), kind) { }
        /// <summary>Create another body sharing the same callback guard and shutdown.</summary>
        public BodyKit AnotherBody() => new BodyKit(_guard, _subjects);
        /// <summary>Create a loose body (an item: spin, no locomotion, no contacts in its frames) with the supplied scene
        /// queries, which may be null.</summary>
        public static BodyKit Loose(BodyPathKit path)
        {
            var kit = new BodyKit(new CallbackGuard(null), Kind.Loose);
            kit._adapter.Path = path;
            return kit;
        }
        /// <summary>Whether the object still exists in the simulated scene.</summary>
        public bool Present { get => _adapter.Present; set => _adapter.Present = value; }
        /// <summary>Simulated stack count. Changing a controlled loose drop's stack can invalidate the lease.</summary>
        public int Stack { get => _adapter.Stack; set => _adapter.Stack = value; }
        /// <summary>Body whose leases and callbacks this kit drives.</summary>
        public BodySubject Subject { get; }
        /// <summary>Request a lease on the scripted body using the supplied step and end callbacks. The lease starts
        /// dormant: activate it before ticking.</summary>
        public BodyLease Claim(Source source, System.Func<BodyFrame, float, Vector3> step, System.Action<MotionEnd> ended)
        {
            if (!_adapter.Held) _adapter.ClaimedStack = _adapter.Stack;
            var lease = Subject.Claim(source, step, ended);
            if (lease != null) _adapter.Held = true;
            return lease;
        }
        /// <summary>Whether the simulated local peer owns this object.</summary>
        public bool Owned { get => _adapter.Owned; set => _adapter.Owned = value; }
        /// <summary>Whether native AI decisions would be suppressed this step.</summary>
        public bool SuppressesAi => Subject.SuppressDecision();
        /// <summary>Number of times the controller stopped rotation.</summary>
        public int SpinStops => _adapter.SpinStops;
        /// <summary>Number of times control stopped native locomotion.</summary>
        public int LocomotionStops => _adapter.LocomotionStops;
        /// <summary>Number of velocity writes by the controller.</summary>
        public int Writes => _adapter.Writes;
        /// <summary>Simulated velocity in world metres per second.</summary>
        public Vector3 Velocity => _adapter.Velocity;
        /// <summary>Run one fixed step of the specified duration in seconds. True means the step handled an active lease,
        /// not that a velocity was written: check Writes or CommandsApplied.</summary>
        public bool Tick(float dt)
        {
            try { return Subject.FixedStep(dt); }
            finally
            {
                if (_adapter.Integrate) _adapter.Center += _adapter.Velocity * dt;
                _adapter.Contacts = 0;
            }
        }
        /// <summary>The body's centre as its frames report it (<see cref="BodyFrame.Center"/>). In a <c>NetKit</c> it is the
        /// object's position as the owning machine sees it, which the kit moves by the written velocity each step. A body
        /// made on its own starts at the origin and stays there unless set, or unless <see cref="Integrate"/> moves it.</summary>
        public Vector3 Center { get => _adapter.Center; set => _adapter.Center = value; }
        /// <summary>For a body made on its own: when true, each fixed step moves <see cref="Center"/> by the velocity last
        /// written times the step, as a game moves a driven body. No gravity is added: while a lease drives a body, a game
        /// cancels the engine's gravity for that step. Off by default. A <c>NetKit</c> body needs no integrator: its
        /// <see cref="Center"/> follows the object's position.</summary>
        public bool Integrate { get => _adapter.Integrate; set => _adapter.Integrate = value; }
        /// <summary>Report a contact in the next frame (<see cref="BodyFrame.ContactCount"/>, <see cref="BodyFrame.ContactPoint"/>,
        /// <see cref="BodyFrame.SteepestNormal"/>), as a creature's collision does in a game. Contacts add up until the next
        /// fixed step ends, and the steepest is the one with the lowest normal Y. An item's frame never reports contacts, in a
        /// game or here, so this has no effect on a loose body. A contact while the body is not owned or not present is not
        /// counted.</summary>
        public void AddContact(Vector3 point, Vector3 normal)
        {
            if (!_adapter.Owned || !_adapter.Present) return;
            if (_adapter.Contacts++ > 0 && normal.Y >= _adapter.Steepest.Y) return;
            _adapter.ContactPoint = point;
            _adapter.Steepest = normal;
        }
        /// <summary>Request shutdown through the shared callback guard.</summary>
        public void Shutdown() => _guard.RequestShutdown(() => { foreach (var subject in _subjects) subject.Close(); });
    }
}

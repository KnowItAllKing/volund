using System.Numerics;
using Volund.Bodies;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>Scripted body with the provider's claim and fixed-step rules.</summary>
    public sealed class BodyKit
    {
        internal enum Kind { Both, Creature, Loose }

        private sealed class Scene
        {
            internal bool Owned = true, Present = true, Integrate;
            internal object Incarnation = new object();
            internal Adapter Held;
            internal BodyPathKit Path;
            internal int Stack = 1, Writes, SpinStops, LocomotionStops, Contacts;
            internal Vector3 Velocity, Center, ContactPoint, Steepest;
        }

        private abstract class Adapter : IBodyAdapter
        {
            private readonly Scene _scene;
            private readonly object _incarnation;
            private readonly int _stack;
            protected Adapter(Scene scene)
            {
                _scene = scene;
                _incarnation = scene.Incarnation;
                _stack = scene.Stack;
            }
            protected virtual bool ReportsContacts => true;
            protected virtual bool TracksStack => false;
            public MotionEnd? Authority => !_scene.Owned || !_scene.Present || _scene.Incarnation != _incarnation ? MotionEnd.OwnershipLost :
                TracksStack && _scene.Stack != _stack ? MotionEnd.Blocked : null;
            public BodyFrame Measure() => ReportsContacts && _scene.Contacts > 0
                ? new BodyFrame(_scene.Center, _scene.Velocity, -Vector3.UnitY * 10, Vector3.UnitY, 40, true, _scene.Contacts, _scene.ContactPoint,
                    _scene.Steepest, path: _scene.Path, radius: .2f, bottom: .1f)
                : new BodyFrame(_scene.Center, _scene.Velocity, -Vector3.UnitY * 10, Vector3.UnitY, 40, true, path: _scene.Path, radius: .2f,
                    bottom: .1f);
            public void StopLocomotion() { _scene.Velocity = Vector3.Zero; ++_scene.LocomotionStops; }
            public void StopSpin() => ++_scene.SpinStops;
            public void Write(Vector3 velocity) { _scene.Velocity = velocity; ++_scene.Writes; }
            public void End(bool successor) { if (!successor && _scene.Held == this) _scene.Held = null; }
        }

        private sealed class MixedAdapter : Adapter, IBodySpin, IBodyLocomotion { internal MixedAdapter(Scene scene) : base(scene) { } }
        private sealed class CreatureAdapter : Adapter, IBodyLocomotion { internal CreatureAdapter(Scene scene) : base(scene) { } }
        private sealed class LooseAdapter : Adapter, IBodySpin
        {
            internal LooseAdapter(Scene scene) : base(scene) { }
            protected override bool ReportsContacts => false;
            protected override bool TracksStack => true;
        }

        private readonly Scene _body = new Scene();
        private readonly Kind _kind;
        private readonly CallbackGuard _guard;
        private readonly BodySubjects _known;
        private readonly System.Collections.Generic.List<BodyKit> _bodies;
        /// <summary>Create an owned, present body with no active lease.</summary>
        public BodyKit() : this(new CallbackGuard(null), new System.Collections.Generic.List<BodyKit>()) { }
        private BodyKit(CallbackGuard guard, System.Collections.Generic.List<BodyKit> bodies, Kind kind = Kind.Both)
        {
            _kind = kind;
            _guard = guard;
            _known = new BodySubjects(guard, null);
            _bodies = bodies;
            Subject = LoadedSubject;
            bodies.Add(this);
        }

        internal BodyKit(CallbackGuard guard, Kind kind = Kind.Both)
            : this(guard, new System.Collections.Generic.List<BodyKit>(), kind) { }

        private BodySubject LoadedSubject => _known.For(_body.Incarnation, _body.Incarnation, _body.Incarnation);
        private Adapter NewAdapter() => _kind switch
        {
            Kind.Creature => new CreatureAdapter(_body),
            Kind.Loose => new LooseAdapter(_body),
            _ => new MixedAdapter(_body)
        };
        /// <summary>Create another body sharing the same callback guard and shutdown.</summary>
        public BodyKit AnotherBody() => new BodyKit(_guard, _bodies);
        /// <summary>Create a loose body (an item: spin, no locomotion, no contacts in its frames) with the supplied scene
        /// queries, which may be null.</summary>
        public static BodyKit Loose(BodyPathKit path)
        {
            var kit = new BodyKit(new CallbackGuard(null), Kind.Loose);
            kit._body.Path = path;
            return kit;
        }
        /// <summary>Whether the object still exists in the simulated scene. False unloads the body. True after false loads it
        /// again, as another incarnation: a lease from before ends with <see cref="MotionEnd.OwnershipLost"/>, and
        /// <see cref="Subject"/> is a new one without the gates of the old one.</summary>
        public bool Present
        {
            get => _body.Present;
            set
            {
                bool loadsAgain = value && !_body.Present;
                _body.Present = value;
                if (!loadsAgain) return;
                var unloaded = Subject;
                _body.Incarnation = new object();
                Subject = LoadedSubject;
                _guard.Defer(unloaded.Check);
            }
        }
        /// <summary>Simulated stack count. Changing a controlled loose drop's stack can invalidate the lease.</summary>
        public int Stack { get => _body.Stack; set => _body.Stack = value; }
        /// <summary>Body whose leases and callbacks this kit drives: the same one for each lease, with its gates, until the
        /// body is unloaded and loaded again (<see cref="Present"/>).</summary>
        public BodySubject Subject { get; private set; }
        /// <summary>Request a lease on the scripted body using the supplied step and end callbacks. The lease starts
        /// dormant: activate it before ticking.</summary>
        public BodyLease Claim(Source source, System.Func<BodyFrame, float, Vector3> step, System.Action<MotionEnd> ended)
        {
            var adapter = _body.Held;
            if (adapter == null)
            {
                adapter = NewAdapter();
                Subject = LoadedSubject;
            }
            var lease = Subject.Claim(adapter, source, step, ended);
            if (lease != null) _body.Held = adapter;
            return lease;
        }
        /// <summary>Whether the simulated local peer owns this object.</summary>
        public bool Owned { get => _body.Owned; set => _body.Owned = value; }
        /// <summary>Whether native AI decisions would be suppressed this step.</summary>
        public bool SuppressesAi => Subject.SuppressDecision();
        /// <summary>Number of times the controller stopped rotation.</summary>
        public int SpinStops => _body.SpinStops;
        /// <summary>Number of times control stopped native locomotion.</summary>
        public int LocomotionStops => _body.LocomotionStops;
        /// <summary>Number of velocity writes by the controller.</summary>
        public int Writes => _body.Writes;
        /// <summary>Simulated velocity in world metres per second.</summary>
        public Vector3 Velocity => _body.Velocity;
        /// <summary>Run one fixed step of the specified duration in seconds. True means the step handled an active lease,
        /// not that a velocity was written: check Writes or CommandsApplied.</summary>
        public bool Tick(float dt)
        {
            try { return Subject.FixedStep(dt); }
            finally
            {
                if (_body.Integrate) _body.Center += _body.Velocity * dt;
                _body.Contacts = 0;
            }
        }
        /// <summary>The body's centre as its frames report it (<see cref="BodyFrame.Center"/>). In a <c>NetKit</c> it is the
        /// object's position as the owning machine sees it, which the kit moves by the written velocity each step. A body
        /// made on its own starts at the origin and stays there unless set, or unless <see cref="Integrate"/> moves it.</summary>
        public Vector3 Center { get => _body.Center; set => _body.Center = value; }
        /// <summary>For a body made on its own: when true, each fixed step moves <see cref="Center"/> by the velocity last
        /// written times the step, as a game moves a driven body. No gravity is added: while a lease drives a body, a game
        /// cancels the engine's gravity for that step. Off by default. A <c>NetKit</c> body needs no integrator: its
        /// <see cref="Center"/> follows the object's position.</summary>
        public bool Integrate { get => _body.Integrate; set => _body.Integrate = value; }
        /// <summary>Report a contact in the next frame (<see cref="BodyFrame.ContactCount"/>, <see cref="BodyFrame.ContactPoint"/>,
        /// <see cref="BodyFrame.SteepestNormal"/>), as a creature's collision does in a game. Contacts add up until the next
        /// fixed step ends, and the steepest is the one with the lowest normal Y. An item's frame never reports contacts, in a
        /// game or here, so this has no effect on a loose body. A contact while the body is not owned or not present is not
        /// counted.</summary>
        public void AddContact(Vector3 point, Vector3 normal)
        {
            if (!_body.Owned || !_body.Present) return;
            if (_body.Contacts++ > 0 && normal.Y >= _body.Steepest.Y) return;
            _body.ContactPoint = point;
            _body.Steepest = normal;
        }
        /// <summary>Request shutdown through the shared callback guard.</summary>
        public void Shutdown() => _guard.RequestShutdown(() => { foreach (var body in _bodies) body.Subject.Close(); });
    }
}

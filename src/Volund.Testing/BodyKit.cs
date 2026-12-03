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
            internal int Stack = 1;
            internal int Writes;
            internal Vector3 Velocity;
            public MotionEnd? Authority => !Owned || !Present ? MotionEnd.OwnershipLost :
                Path != null && Stack != 1 ? MotionEnd.Blocked : null;
            public BodyFrame Measure() => new BodyFrame(Vector3.Zero, Velocity, -Vector3.UnitY * 10, Vector3.UnitY, 40, true, path: Path, radius: .2f, bottom: .1f);
            internal int SpinStops;
            internal int LocomotionStops;
            public void StopLocomotion() { Velocity = Vector3.Zero; ++LocomotionStops; }
            public void StopSpin() => ++SpinStops;
            public void Write(Vector3 velocity) { Velocity = velocity; ++Writes; }
            public void End(bool successor) { }
        }

        private sealed class MixedAdapter : Adapter, IBodySpin, IBodyLocomotion { }
        private sealed class CreatureAdapter : Adapter, IBodyLocomotion { }
        private sealed class LooseAdapter : Adapter, IBodySpin { }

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
        /// <summary>Create a loose body with the supplied scene queries.</summary>
        public static BodyKit Loose(BodyPathKit path)
        {
            var kit = new BodyKit();
            kit._adapter.Path = path;
            return kit;
        }
        /// <summary>Whether the object still exists in the simulated scene.</summary>
        public bool Present { get => _adapter.Present; set => _adapter.Present = value; }
        /// <summary>Simulated stack count. Changing a controlled loose drop's stack can invalidate the lease.</summary>
        public int Stack { get => _adapter.Stack; set => _adapter.Stack = value; }
        /// <summary>Body whose leases and callbacks this kit drives.</summary>
        public BodySubject Subject { get; }
        /// <summary>Request a lease on the scripted body using the supplied step and end callbacks.</summary>
        public BodyLease Claim(Source source, System.Func<BodyFrame, float, Vector3> step, System.Action<MotionEnd> ended) =>
            Subject.Claim(source, step, ended);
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
        /// <summary>Run one fixed step of the specified duration in seconds.</summary>
        public bool Tick(float dt) => Subject.FixedStep(dt);
        /// <summary>Request shutdown through the shared callback guard.</summary>
        public void Shutdown() => _guard.RequestShutdown(() => { foreach (var subject in _subjects) subject.Close(); });
    }
}

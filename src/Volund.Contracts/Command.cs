using System.Numerics;

namespace Volund.Contracts
{
    /// <summary>Movement requested for one physics tick.</summary>
    public readonly struct Command
    {
        /// <summary>The movement branch requested by the controller.</summary>
        public enum Kinds
        {
            /// <summary>Default command. Returned from a step, it ends the lease like Finish.</summary>
            None = 0,
            /// <summary>Let the native branch run.</summary>
            Walk,
            /// <summary>Supply an absolute velocity.</summary>
            Drive,
            /// <summary>Release the lease.</summary>
            Finish,
        }

        /// <summary>Leave the game's own friction unchanged.</summary>
        public const float GameFriction = -1f;

        private Command(Kinds kind, Vector3 velocity, BodyMode body, float friction, FallMode fall, MotionPose pose)
        {
            Kind = kind;
            Velocity = velocity;
            Body = body;
            Friction = friction;
            Fall = fall;
            Pose = pose;
        }

        /// <summary>The requested movement branch.</summary>
        public Kinds Kind { get; }
        /// <summary>World-space velocity or walking drift in m/s.</summary>
        public Vector3 Velocity { get; }
        /// <summary>Who applies gravity during Drive.</summary>
        public BodyMode Body { get; }
        /// <summary>Driven friction or GameFriction.</summary>
        public float Friction { get; }
        /// <summary>Landing damage policy during Drive.</summary>
        public FallMode Fall { get; }
        /// <summary>Animator pose during Drive.</summary>
        public MotionPose Pose { get; }

        /// <summary>Add world-space drift to walking for one tick.</summary>
        public static Command Walk(Vector3 drift) =>
            new Command(Kinds.Walk, drift, BodyMode.EngineGravity, GameFriction, FallMode.Vanilla, MotionPose.Airborne);

        /// <summary>Replace the native movement branch with this world-space velocity for one tick. The movement of an attack,
        /// dodge or emote animation during a drive is thrown away, not applied at release.</summary>
        public static Command Drive(Vector3 velocity, BodyMode body, float friction, FallMode fall, MotionPose pose) =>
            new Command(Kinds.Drive, velocity, body, friction, fall, pose);

        /// <summary>End the lease. The native branch runs this tick if the player can still be moved.</summary>
        public static Command Finish() =>
            new Command(Kinds.Finish, Vector3.Zero, BodyMode.EngineGravity, GameFriction, FallMode.Vanilla, MotionPose.Airborne);
    }

}

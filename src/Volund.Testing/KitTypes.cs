using System;
using System.Numerics;

namespace Volund.Testing
{
    /// <summary>A consumer's step against the kit (mirror of <c>Volund.MotionStep</c>).</summary>
    public delegate KitCommand KitStep(in KitFrame frame);

    /// <summary>What a step asks for this tick (mirror of <c>Volund.MotionCommand</c>).</summary>
    public readonly struct KitCommand
    {
        /// <summary>Operations recognized by the simulated motion driver.</summary>
        public enum Kinds
        {
            /// <summary>Value of a default <see cref="KitCommand"/>. Returned from a step, it acts as
            /// <see cref="KitCommand.Finish()"/>: the lease ends (Released) and simulated native movement runs this tick if the
            /// player can still move.</summary>
            None = 0,
            /// <summary>Run native movement with the supplied drift.</summary>
            Walk,
            /// <summary>Apply a controller velocity.</summary>
            Drive,
            /// <summary>End the current lease.</summary>
            Finish,
        }

        /// <summary>Leave the game's own friction (mirror of <c>MotionCommand.GameFriction</c>).</summary>
        public const float GameFriction = -1f;

        /// <summary>Hold still for this solve. Incoming momentum returns on the next step or owned handback.
        /// A landing after a drop of more than 0.8 m, reported through <see cref="MotionKit.ObserveGroundContact"/>, consumes
        /// the component into the ground; the kit's own collisions do not. A displaced hold adds the last solve's push once.
        /// When <see cref="MotionKit.HoldAvailable"/> is false, or the frame reports HoldDisplaced, Hold acts as Finish.</summary>
        public static KitCommand Hold() => new KitCommand(Kinds.Drive, Vector3.Zero, BodyMode.ControllerGravity,
            0, FallMode.Vanilla, MotionPose.Coasting, hold: true);

        /// <summary>Whether this command requests a hold with momentum preserved.</summary>
        public bool HoldsMomentum { get; }

        private KitCommand(Kinds kind, Vector3 velocity, BodyMode body, float friction, FallMode fall, MotionPose pose, bool hold = false)
        {
            HoldsMomentum = hold;
            Kind = kind;
            Velocity = velocity;
            Body = body;
            Friction = friction;
            Fall = fall;
            Pose = pose;
        }

        /// <summary>Operation to apply on the current step.</summary>
        public Kinds Kind { get; }
        /// <summary>The drift (Walk) or the velocity to drive (Drive), m/s.</summary>
        public Vector3 Velocity { get; }
        /// <summary>Drive only.</summary>
        public BodyMode Body { get; }
        /// <summary>Drive only: the player's own static and dynamic friction (combined by minimum), or
        /// GameFriction. Carried, not simulated by the kit.</summary>
        public float Friction { get; }
        /// <summary>Drive only. Carried, not simulated by the kit.</summary>
        public FallMode Fall { get; }
        /// <summary>Drive only.</summary>
        public MotionPose Pose { get; }

        /// <summary>Run simulated walking or swimming and add the horizontal part of the supplied drift in the walking
        /// branch. In the game, Volund adds the whole vector to the walking velocity.</summary>
        public static KitCommand Walk(Vector3 drift) =>
            new KitCommand(Kinds.Walk, drift, BodyMode.EngineGravity, GameFriction, FallMode.Vanilla, MotionPose.Airborne);

        /// <summary>Apply the requested velocity to the scripted body and select gravity, fall policy and pose. The kit
        /// records friction and the fall policy but simulates neither; the pose only selects the wind crouch factor.</summary>
        public static KitCommand Drive(Vector3 velocity, BodyMode body, float friction, FallMode fall, MotionPose pose) =>
            new KitCommand(Kinds.Drive, velocity, body, friction, fall, pose);

        /// <summary>Release the lease and resume simulated native movement.</summary>
        public static KitCommand Finish() =>
            new KitCommand(Kinds.Finish, Vector3.Zero, BodyMode.EngineGravity, GameFriction, FallMode.Vanilla, MotionPose.Airborne);
    }

    /// <summary>A contact from the physics step after the previous Drive (mirror of <c>Volund.MotionContact</c>).</summary>
    public readonly struct KitContact
    {
        /// <summary>Record the simulated contact normal and whether it supports the player. The normal is stored as given:
        /// pass a unit vector pointing out of the surface.</summary>
        public KitContact(Vector3 normal, bool ground)
        {
            Normal = normal;
            SurfaceVelocity = Vector3.Zero;
            MassRatio = 0f;
            Ground = ground;
        }

        /// <summary>Unit normal pointing out of the surface toward the player.</summary>
        public Vector3 Normal { get; }
        /// <summary>Always zero: the kit's surfaces are static.</summary>
        public Vector3 SurfaceVelocity { get; }
        /// <summary>Always zero: the kit's surfaces are static.</summary>
        public float MassRatio { get; }
        /// <summary>A contact the game counts as ground (near the feet), the kind its own landing damage
        /// covers.</summary>
        public bool Ground { get; }
    }

    /// <summary>One wind source's acceleration this tick (mirror of <c>Volund.WindContribution</c>).</summary>
    public readonly struct KitWindContribution
    {
        /// <summary>Record one source's acceleration in world metres per second squared.</summary>
        public KitWindContribution(Source source, Vector3 acceleration)
        {
            Source = source;
            Acceleration = acceleration;
        }

        /// <summary>The registering wind source.</summary>
        public Source Source { get; }
        /// <summary>m/s², world space.</summary>
        public Vector3 Acceleration { get; }
    }

    /// <summary>Measurements for one step (mirror of <c>Volund.MotionFrame</c>, field for field).</summary>
    public struct KitFrame
    {
        /// <summary>The controlled player (identity only).</summary>
        public KitBody Player;
        /// <summary>Fixed step, seconds.</summary>
        public float Dt;
        /// <summary>Monotonic simulation time, seconds.</summary>
        public double Time;
        /// <summary>The player's position (feet).</summary>
        public Vector3 Position;
        /// <summary>The body's centre.</summary>
        public Vector3 Center;
        /// <summary>The body's velocity when measured. In a step during a Hold, the velocity the player will resume with.</summary>
        public Vector3 Velocity;
        /// <summary>True when this lease's previous step returned Drive (PreviousCommand is then valid).</summary>
        public bool HasPreviousCommand;
        /// <summary>The velocity this lease drove on its previous step (before engine gravity, if PreviousBody was
        /// EngineGravity).</summary>
        public Vector3 PreviousCommand;
        /// <summary>The body mode of the previous Drive.</summary>
        public BodyMode PreviousBody;
        /// <summary>True when the previous Drive was on the immediately preceding tick, so the contacts are that tick's
        /// solve (at most 32). During a Hold, Velocity is the held momentum, not the solved velocity.</summary>
        public bool PreviousCommandFresh;
        /// <summary>True when the previous Drive's physics step has not run yet (a measurement taken inside the physics
        /// tick that wrote it, before the solve). Its result arrives in the next step's frame; a holder must not treat
        /// the missing contacts as "no collision".</summary>
        public bool PreviousStepPending;
        /// <summary>This hold exceeded 0.10 m/s post-solve or moved over 1 cm from its first tick. Choose the next
        /// motion this step. Repeating Hold here releases the lease.</summary>
        public bool HoldDisplaced;
        /// <summary>World gravity, m/s².</summary>
        public Vector3 Gravity;
        /// <summary>The game's ground test (recent ground contact).</summary>
        public bool OnGround;
        /// <summary>Seconds since the body last touched the ground, as of the end of the previous tick (0 while in
        /// contact). Unlike OnGround, which stays true for <see cref="KitWorld.OnGroundSeconds"/> (0.2 s by default) after
        /// the last contact, this tells a controller at once that the body has left a ledge or crest. Before the first tick
        /// it is 0 if the body stood on the ground plane when the kit was created, and 1 otherwise.</summary>
        public float GroundContactAge;
        /// <summary>Always <see cref="Vector3.UnitY"/> in the kit, including on a sloped plane that counts as ground. After a
        /// fresh Drive, the contacts carry the solved normals.</summary>
        public Vector3 GroundNormal;
        /// <summary>Velocity of the moving body the player stands on at their feet (zero on static ground or in the
        /// air).</summary>
        public Vector3 SupportVelocity;
        /// <summary>Movement input, world space (the game's move direction, length 0..1).</summary>
        public Vector3 Input;
        /// <summary>The player's facing (forward vector).</summary>
        public Vector3 Facing;
        /// <summary>Crouching.</summary>
        public bool Crouching;
        /// <summary>The player's own run speed, m/s.</summary>
        public float RunSpeed;
        /// <summary>Which game branch this step replaces or precedes.</summary>
        public MotionBranch Branch;
        /// <summary>The body is in swim depth.</summary>
        public bool InSwimDepth;
        /// <summary>Touching water at any positive depth, including wading. Measured only for a portable step while
        /// <see cref="KitWorld.WaterContactAvailable"/> is true (see <see cref="WaterContactKnown"/>); false otherwise.</summary>
        public bool InWater;
        /// <summary>True when the portable lease sampled the optional water-contact query.</summary>
        public bool WaterContactKnown;
        /// <summary>The game counts the player as swimming (in swim depth, or within its grace period after leaving
        /// it).</summary>
        public bool Swimming;
        /// <summary>Sum of the active wind sources' accelerations at Center, m/s², after per-player scaling. While the
        /// previous Drive used LowSlide or SupportedSlide and <see cref="MotionKit.PoseServiceUsable"/> is true, each source
        /// is multiplied by its crouch factor. No other stance factor applies.</summary>
        public Vector3 Wind;
        /// <summary>Number of wind sources contributing to Wind.</summary>
        public int WindCount;
        /// <summary>Reused storage: read the first <see cref="WindCount"/>.</summary>
        public KitWindContribution[] WindSources;
        /// <summary>Contacts from the step after the previous Drive (zero unless PreviousCommandFresh).</summary>
        public int ContactCount;
        /// <summary>Reused storage: read the first <see cref="ContactCount"/>.</summary>
        public KitContact[] Contacts;

        /// <summary>One wind source's contribution, best-ranked first; index below WindCount.</summary>
        public KitWindContribution WindAt(int index) =>
            (uint)index < (uint)WindCount ? WindSources[index] : throw new ArgumentOutOfRangeException(nameof(index));

        /// <summary>One contact; index below ContactCount.</summary>
        public KitContact ContactAt(int index) =>
            (uint)index < (uint)ContactCount ? Contacts[index] : throw new ArgumentOutOfRangeException(nameof(index));
    }

    /// <summary>How the game's walking responds to a wind source (mirror of <c>Volund.WindResponse</c>).</summary>
    public readonly struct KitWindResponse
    {
        /// <summary>Set the ground, air and easing intervals in seconds and the crouch multiplier.</summary>
        public KitWindResponse(float groundSeconds, float airSeconds, float easeSeconds, float crouchFactor)
        {
            GroundSeconds = groundSeconds;
            AirSeconds = airSeconds;
            EaseSeconds = easeSeconds;
            CrouchFactor = crouchFactor;
        }

        /// <summary>Ground drift (m/s) per unit of push (m/s²).</summary>
        public float GroundSeconds { get; }
        /// <summary>Airborne speed along the push it accelerates a body up to, per unit of push.</summary>
        public float AirSeconds { get; }
        /// <summary>Time constant of the ground drift following changes in the push.</summary>
        public float EaseSeconds { get; }
        /// <summary>Share of the push a crouching player feels.</summary>
        public float CrouchFactor { get; }
    }

    /// <summary>A flat plane the body cannot pass (a wall, a ceiling): a point on it and its outward normal.</summary>
    public readonly struct KitPlane
    {
        /// <summary>Define an infinite collision plane from a point and outward normal. The normal is normalized and must
        /// be finite and nonzero, or the body's position becomes NaN; it points to the side the body stays on.</summary>
        public KitPlane(Vector3 point, Vector3 normal)
        {
            Point = point;
            Normal = Vector3.Normalize(normal);
        }

        /// <summary>Contact position in world metres.</summary>
        public Vector3 Point { get; }
        /// <summary>Outward contact normal in world space.</summary>
        public Vector3 Normal { get; }
    }

    /// <summary>The scripted player body. Tests set its state directly; the kit moves it.</summary>
    public sealed class KitBody
    {
        /// <summary>Feet.</summary>
        public Vector3 Position;
        /// <summary>The body's actual velocity after the preceding physics step.</summary>
        public Vector3 Velocity;
        /// <summary>The player's facing (forward vector).</summary>
        public Vector3 Facing = Vector3.UnitZ;
        /// <summary>Movement input, world space, length 0..1.</summary>
        public Vector3 Input;
        /// <summary>Crouching.</summary>
        public bool Crouching;
        /// <summary>The player's own run speed, m/s.</summary>
        public float RunSpeed = 7f;
        /// <summary>Height of the body's centre above the feet.</summary>
        public float CenterHeight = 0.9f;
        /// <summary>Radius against walls.</summary>
        public float Radius = 0.4f;
        /// <summary>This machine owns the player (otherwise the game does not run its movement here).</summary>
        public bool Owned = true;
        /// <summary>The player object is gone.</summary>
        public bool Destroyed;
        /// <summary>A state no controller may move the player in (dead, attached, asleep...), or null.</summary>
        public string BlockedReason;
        /// <summary>A blocking state about to begin (admission refuses it; a held lease is unaffected), or null.</summary>
        public string BlockingSoon;
        /// <summary>The physics engine applies gravity to the body (the game's branches and Drive set it).</summary>
        public bool UseGravity = true;

        /// <summary>The body's centre.</summary>
        public Vector3 Center => Position + new Vector3(0f, CenterHeight, 0f);
    }

    /// <summary>The kit's world: gravity, a ground plane, walls, water, and the stand-ins for the game's own movement.</summary>
    public sealed class KitWorld
    {
        /// <summary>World gravity (Valheim's is 20 m/s²).</summary>
        public Vector3 Gravity = new Vector3(0f, -20f, 0f);
        /// <summary>Height of a flat ground plane, or null for none.</summary>
        public float? GroundHeight = 0f;
        /// <summary>Collision planes used by the point-body simulation. Each keeps the body's centre at least
        /// <see cref="KitBody.Radius"/> on the side its normal points to, and pushes a body found behind it out to that
        /// side. A plane whose normal has Y above 0.7 counts as ground.</summary>
        public System.Collections.Generic.List<KitPlane> Walls = new System.Collections.Generic.List<KitPlane>();
        /// <summary>Height of the water surface, or null for none.</summary>
        public float? WaterLevel;
        /// <summary>Whether the optional water measurement is available to portable steps.</summary>
        public bool WaterContactAvailable = true;
        /// <summary>Whether the optional native landing hook for Hold was installed.</summary>
        public bool HoldAvailable = true;
        /// <summary>Whether Hold can read the native contact flag and normal respectively.</summary>
        public bool GroundContactFlagAvailable = true, GroundContactNormalAvailable = true;
        /// <summary>Simulate a missing required binding during pre-payment lease preparation.</summary>
        public bool FailMotionPreparation;
        /// <summary>Feet this far below the surface are in swim depth.</summary>
        public float SwimDepth = 1.2f;
        /// <summary>The game counts the player as swimming this long after leaving swim depth.</summary>
        public float SwimExitSeconds = 0.5f;
        /// <summary>The game's ground test: on ground for this long after the last contact.</summary>
        public float OnGroundSeconds = 0.2f;
        /// <summary>Stand-in for the game's air steering while walking airborne, m/s².</summary>
        public float AirAcceleration = 3f;
        /// <summary>Stand-in for the game's swim speed, m/s.</summary>
        public float SwimSpeed = 2f;
    }
}

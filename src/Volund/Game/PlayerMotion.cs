using System;
using UnityEngine;
using Volund.Control;
using Volund.Game;

namespace Volund
{
    /// <summary>
    /// A controller's step: called at most once per physics tick, when the game runs its walking or swimming branch for
    /// the player its lease holds and the lease still passes its checks. Receives measurements; returns what to do this
    /// tick. Must not touch the player's body, velocity or movement fields itself. Runs on the game thread. If it throws
    /// while its lease is still active, the lease ends (<see cref="MotionEnd.Faulted"/>).
    /// </summary>
    public delegate MotionCommand MotionStep(in MotionFrame frame);

    /// <summary>
    /// Owned-player motion. A controller (an ability, a rope, a slide) claims the local player with
    /// <see cref="TryStart"/>, gets at most one <see cref="MotionStep"/> call per physics tick while its lease lasts, and
    /// answers with <see cref="MotionCommand.Walk"/> (the game walks, plus a drift), <see cref="MotionCommand.Drive"/>
    /// (Volund writes the velocity the controller computed) or <see cref="MotionCommand.Finish"/>. Only Volund writes the
    /// body. Competing claims are settled by <see cref="Source"/> rank before anything is paid; the loser is told once
    /// why it ended. Units: metres, seconds, m/s, m/s². World space throughout.
    ///
    /// Authority: only the local player, only on the machine that owns it, never on a dedicated server (there is no
    /// local player there, and the hooks are not installed). Every write re-checks ownership.
    /// </summary>
    public static class PlayerMotion
    {
        /// <summary>True when a Hold can observe native landings. When false, a Hold command finishes the lease.</summary>
        public static bool HoldAvailable => MotionDriver.HoldAvailable;

        /// <summary>
        /// Claims <paramref name="player"/> for <paramref name="source"/>. Returns false, charges nothing and sends no end
        /// notification when the claim is refused: the service is unusable, the step or source is invalid, the call comes
        /// from inside a Volund callback, the player is not this machine's own local player or is in a state no controller
        /// may move (dead, teleporting, attached, asleep, in a cutscene or the intro, debug flying, riding, sitting,
        /// steering, encumbered), a holder of equal or higher rank holds it, a gate refuses it, or the lease cannot be set up.
        /// <paramref name="tryPay"/> (if given) is called last, once, after every other check has passed; false keeps the
        /// previous holder running and returns false.
        /// On success the new lease holds the player before the pre-empted holder, if any, is told
        /// (<see cref="MotionEnd.Preempted"/>). The new lease may already have ended by then: true includes a paid lease that
        /// ended during admission. Check IsActive before storing it, or use Start for an explicit outcome. Its first frame
        /// starts from the body's actual velocity.
        /// <paramref name="tryPay"/> must be synchronous and must not change the game; it cannot start another claim.
        /// <paramref name="ended"/>, if given, is called once when the lease ends, after the player is handed back.
        /// </summary>
        public static bool TryStart(Player player, Source source, MotionStep step, Action<MotionEnd> ended,
            out MotionLease lease, Func<bool> tryPay = null) =>
            MotionDriver.TryStart(player, source, step, ended, out lease, tryPay);

        /// <summary>Start a portable controller. Started carries a live lease. EndedImmediately was admitted and has already
        /// ended; its end callback, if given, has run. Refused carries the admission reason.</summary>
        public static Contracts.StartResult<MotionLease> Start(Player player, Source source, Contracts.Step step,
            Action<MotionEnd> ended, Func<bool> tryPay = null) =>
            MotionDriver.Start(player, source, step, ended, tryPay);

        /// <summary>Before the local player's next physics tick, reads the latest solve's ground contact.
        /// Returns its world velocity at the player's feet in m/s. False without a current contact or an available reading.</summary>
        public static bool TryGroundVelocity(Player player, out Vector3 velocity) => MotionDriver.TryGroundVelocity(player, out velocity);

        /// <summary>True while some lease holds <paramref name="player"/>.</summary>
        public static bool Controls(Player player) => MotionDriver.Controls(player);

        /// <summary>The source holding <paramref name="player"/>, or <c>default</c> when none.</summary>
        public static Source Holder(Player player) => MotionDriver.Holder(player);

        /// <summary>
        /// Registers a gate on <paramref name="player"/>: while <paramref name="gate"/> returns a reason (non-null),
        /// claims from <paramref name="appliesTo"/> fail at admission, before their payment is asked for, and a holder among
        /// them ends once with <see cref="MotionEnd.Blocked"/>, the reason in <see cref="MotionLease.EndDetail"/>. A null or
        /// empty <paramref name="appliesTo"/> covers every claimant; entries match by GUID and name. Volund keeps the array,
        /// so do not change it afterwards. Checked for a claim that passed the other admission checks, and for the holder
        /// before each physics tick and once per frame. Gates combine by logical OR; the best-ranked refusing gate gives the
        /// reason. A gate that throws refuses once and is removed. Keep it cheap and free of game changes. Throws for an
        /// invalid owner, a null or destroyed player, or a null gate. Registered from inside a Volund callback, the gate
        /// takes effect when that callback returns. Dispose the handle to remove the gate.
        /// </summary>
        public static MotionGate AddGate(Source owner, Player player, Func<Player, string> gate, params Source[] appliesTo) =>
            MotionDriver.AddGate(owner, player, gate, appliesTo);

        /// <summary>Why the latest Start or TryStart was refused, when a gate, a blocked player state or a call from inside a
        /// Volund callback refused it; otherwise null.</summary>
        public static string LastRefusal => MotionDriver.LastRefusal;
    }

    /// <summary>A registered gate (see <see cref="PlayerMotion.AddGate"/>). Dispose to remove it.</summary>
    public sealed class MotionGate : IDisposable
    {
        internal MotionGate(ClaimGates.Gate gate) => Gate = gate;

        internal ClaimGates.Gate Gate { get; }

        /// <summary>The registering source.</summary>
        public Source Owner => Gate.Owner;

        /// <summary>Removes the gate.</summary>
        public void Dispose() => MotionDriver.RemoveGate(this);
    }

    /// <summary>
    /// A claim on the local player's movement, from <see cref="PlayerMotion.TryStart"/>. Dispose to release it. Inside a
    /// Volund callback, the release happens when that callback returns. If this machine still owns the player, the game
    /// takes it back keeping its momentum: the game's walking velocity is set from the body's, and a fall the controller
    /// was judging is credited as height. Gravity and collision mode are restored unless something else changed them
    /// during the lease. Idempotent. Game thread only.
    /// </summary>
    public sealed class MotionLease : IDisposable
    {
        internal MotionLease(LeaseCore core, StepCallback step)
        {
            Core = core;
            Step = step;
        }

        internal LeaseCore Core { get; }
        internal StepCallback Step { get; }

        /// <summary>Who holds this lease.</summary>
        public Source Source => Core.Source;

        /// <summary>True until the lease ends.</summary>
        public bool IsActive => Core.IsActive;

        /// <summary>Why it ended; null while active.</summary>
        public MotionEnd? EndReason => Core.EndReason;

        /// <summary>Optional text on why the lease ended, such as a gate's reason or "Volund is unloading". Often null.</summary>
        public string EndDetail => Core.EndDetail;

        /// <summary>
        /// Measurements as of now, outside the physics tick (for a holder deciding something between ticks, such as a
        /// release key, that needs the result of the last physics step: its contacts and the body's velocity after it).
        /// False when the lease is not active, when called from inside a Volund callback (a step, a wind sample), or when
        /// the player cannot be read; a lease that may no longer hold the player is ended then (its end callback runs).
        /// <see cref="MotionFrame.Dt"/> is the fixed step.
        /// The frame's contacts and wind stay valid only until the next measurement or physics step; copy what you keep.
        /// </summary>
        public bool TryMeasure(out MotionFrame frame) => MotionDriver.TryMeasure(this, out frame);

        /// <summary>Releases the player (<see cref="MotionEnd.Released"/>). Inside a Volund callback, the release happens when
        /// that callback returns. No effect once ended.</summary>
        public void Dispose() => MotionDriver.Release(this);
    }

    /// <summary>What a step asks for this tick. Create with <see cref="Walk"/>, <see cref="Drive"/> or
    /// <see cref="Finish"/>; a default value acts as Finish.</summary>
    public readonly struct MotionCommand
    {
        /// <summary>Pass as <c>friction</c> to <see cref="Drive"/> to leave the game's own body friction for this tick.</summary>
        public const float GameFriction = -1f;

        internal enum Kinds { None = 0, Walk, Drive, Finish }

        /// <summary>Hold still for this solve. Incoming momentum returns on the next step or owned handback. If the game
        /// reports a landing after a fall of more than 0.8 m, the part of that momentum going into the ground is removed; if
        /// the landing normal is unusable, the momentum is dropped. A displaced hold adds the last solve's push once. Uses
        /// Vanilla fall accounting, so in the swimming branch the fall peak is reset.</summary>
        public static MotionCommand Hold() => new MotionCommand(Kinds.Drive, Vector3.zero, BodyMode.ControllerGravity,
            0, FallMode.Vanilla, MotionPose.Coasting, hold: true);

        /// <summary>Whether this command requests a hold with momentum preserved.</summary>
        public bool HoldsMomentum { get; }

        private MotionCommand(Kinds kind, Vector3 velocity, BodyMode body, float friction, FallMode fall, MotionPose pose, bool hold = false)
        {
            HoldsMomentum = hold;
            Kind = kind;
            Velocity = velocity;
            Body = body;
            Friction = friction;
            Fall = fall;
            Pose = pose;
        }

        internal Kinds Kind { get; }

        /// <summary>The drift (Walk) or the velocity to drive (Drive), m/s.</summary>
        public Vector3 Velocity { get; }

        /// <summary>Drive only.</summary>
        public BodyMode Body { get; }

        /// <summary>Drive only: the player's own static and dynamic friction (combined by minimum), or <see cref="GameFriction"/>.</summary>
        public float Friction { get; }

        /// <summary>Drive only.</summary>
        public FallMode Fall { get; }

        /// <summary>Drive only.</summary>
        public MotionPose Pose { get; }

        /// <summary>True for Walk.</summary>
        public bool IsWalk => Kind == Kinds.Walk;

        /// <summary>True for Drive.</summary>
        public bool IsDrive => Kind == Kinds.Drive;

        /// <summary>True for Finish.</summary>
        public bool IsFinish => Kind == Kinds.Finish;

        /// <summary>
        /// The game's own walking (or swimming) runs this tick: running, jumping, dodging, attacking all work. In the
        /// walking branch <paramref name="driftMetresPerSecond"/> is added once to the velocity the game wants, where
        /// moving ground and knockback are added. In the swimming branch it adds no drift and Volund applies no wind.
        /// Coming from Drive, the game's walking velocity starts from the actual one.
        /// </summary>
        public static MotionCommand Walk(Vector3 driftMetresPerSecond) =>
            new MotionCommand(Kinds.Walk, driftMetresPerSecond, BodyMode.EngineGravity, GameFriction, FallMode.Vanilla, MotionPose.Airborne);

        /// <summary>
        /// The game's walking or swimming branch is skipped this tick and the body gets <paramref name="velocity"/>.
        /// Collisions are still resolved by the physics engine. Volund turns the player as the skipped branch would, updates
        /// look direction and last position, and writes <paramref name="pose"/> to the synchronised animator when the player
        /// has one. The movement of an attack, dodge or emote animation during a drive is thrown away, not applied at release.
        /// Out of swim depth, a Drive ends the game's swimming state at once, without the usual grace period. See
        /// <see cref="BodyMode"/> and <see cref="FallMode"/>; <paramref name="friction"/> is 0..1 or <see cref="GameFriction"/>.
        /// </summary>
        public static MotionCommand Drive(Vector3 velocity, BodyMode body, float friction, FallMode fall, MotionPose pose) =>
            new MotionCommand(Kinds.Drive, velocity, body, friction, fall, pose);

        /// <summary>Ends the lease (<see cref="MotionEnd.Released"/>). The game's own branch runs this tick if the player can
        /// still be moved.</summary>
        public static MotionCommand Finish() =>
            new MotionCommand(Kinds.Finish, Vector3.zero, BodyMode.EngineGravity, GameFriction, FallMode.Vanilla, MotionPose.Airborne);
    }

    /// <summary>A contact the physics engine reported for the player during the step after the previous Drive.</summary>
    public readonly struct MotionContact
    {
        internal MotionContact(Vector3 normal, Vector3 surfaceVelocity, float massRatio, bool ground)
        {
            Normal = normal;
            SurfaceVelocity = surfaceVelocity;
            MassRatio = massRatio;
            Ground = ground;
        }

        /// <summary>Unit normal pointing out of the surface toward the player.</summary>
        public Vector3 Normal { get; }

        /// <summary>Velocity at the contact of the rigidbody the surface belongs to, after the step. Zero when the surface has
        /// no rigidbody, as for terrain and most building pieces; pieces built on a ship move with it.</summary>
        public Vector3 SurfaceVelocity { get; }

        /// <summary>Player mass / surface mass for a dynamic surface that recoils; 0 for static or kinematic ones.</summary>
        public float MassRatio { get; }

        /// <summary>A contact the game counts as ground (near the feet), the kind its own landing damage covers.</summary>
        public bool Ground { get; }
    }

    /// <summary>One wind source's acceleration on the player this tick, scaled as in <see cref="MotionFrame.Wind"/>.</summary>
    public readonly struct WindContribution
    {
        internal WindContribution(Source source, Vector3 acceleration)
        {
            Source = source;
            Acceleration = acceleration;
        }

        /// <summary>The registering wind source.</summary>
        public Source Source { get; }

        /// <summary>m/s², world space.</summary>
        public Vector3 Acceleration { get; }
    }

    /// <summary>
    /// Measurements for one step or one <see cref="MotionLease.TryMeasure"/>, taken after the preceding physics step
    /// (contacts and velocity are that step's result). Read-only. Contacts and wind share Volund's storage: in a step,
    /// read them during the call; from TryMeasure, before the next measurement or physics step.
    /// </summary>
    public readonly struct MotionFrame
    {
        private readonly FrameData _d;

        internal MotionFrame(in FrameData d) => _d = d;

        /// <summary>The controlled player (identity only; never write to it).</summary>
        public Player Player => _d.Player;

        /// <summary>Fixed step, seconds.</summary>
        public float Dt => _d.Dt;

        /// <summary>Monotonic simulation time, seconds.</summary>
        public double Time => _d.Time;

        /// <summary>The player's position (feet).</summary>
        public Vector3 Position => _d.Position;

        /// <summary>The body's centre.</summary>
        public Vector3 Center => _d.Center;

        /// <summary>The body's velocity when measured. In a step during a Hold, the velocity the player will resume with.</summary>
        public Vector3 Velocity => _d.Velocity;

        /// <summary>True when this lease's previous step returned Drive (<see cref="PreviousCommand"/> is then valid).</summary>
        public bool HasPreviousCommand => _d.HasPreviousCommand;

        /// <summary>The velocity this lease drove on its previous step (before engine gravity, if <see cref="PreviousBody"/> was EngineGravity).</summary>
        public Vector3 PreviousCommand => _d.PreviousCommand;

        /// <summary>The body mode of the previous Drive.</summary>
        public BodyMode PreviousBody => _d.PreviousBody;

        /// <summary>
        /// True when the previous Drive was on the immediately preceding physics tick and its physics step has run, so
        /// <see cref="Velocity"/> and the contacts are that step's result. Volund keeps at most 32 contacts.
        /// </summary>
        public bool PreviousCommandFresh => _d.PreviousFresh;

        /// <summary>
        /// True when the previous Drive's physics step has not run yet (a measurement taken inside the physics tick that
        /// wrote it, before the solve). Its result arrives in the next step's frame; a holder must not treat the missing
        /// contacts as "no collision".
        /// </summary>
        public bool PreviousStepPending => _d.PreviousStepPending;

        /// <summary>This hold exceeded 0.10 m/s post-solve or moved over 1 cm from its first tick.
        /// Choose the next motion this step. Repeating Hold here releases the lease.</summary>
        public bool HoldDisplaced => _d.HoldDisplaced;

        /// <summary>World gravity, m/s².</summary>
        public Vector3 Gravity => _d.Gravity;

        /// <summary>The game's ground test (recent ground contact).</summary>
        public bool OnGround => _d.OnGround;

        /// <summary>
        /// Seconds since the body last touched the ground, as of the end of the previous tick (0 while in contact). Unlike
        /// <see cref="OnGround"/>, which stays true for 0.2 s after the last contact, this tells a controller at once
        /// that the body has left a ledge or crest.
        /// </summary>
        public float GroundContactAge => _d.GroundContactAge;

        /// <summary>The last ground contact normal the game recorded.</summary>
        public Vector3 GroundNormal => _d.GroundNormal;

        /// <summary>Velocity at the player's feet of the moving body the player last stood on, while <see cref="OnGround"/>
        /// is true (this includes its 0.2 s grace after leaving the ground). Zero on static ground, while OnGround is false,
        /// or when the game does not expose that body.</summary>
        public Vector3 SupportVelocity => _d.SupportVelocity;

        /// <summary>Movement input, world space (the game's move direction, length 0..1).</summary>
        public Vector3 Input => _d.Input;

        /// <summary>The player's facing (forward vector).</summary>
        public Vector3 Facing => _d.Facing;

        /// <summary>Crouching.</summary>
        public bool Crouching => _d.Crouching;

        /// <summary>The player's own run speed, m/s.</summary>
        public float RunSpeed => _d.RunSpeed;

        /// <summary>Which game branch this step replaces or precedes.</summary>
        public MotionBranch Branch => _d.Branch;

        /// <summary>The body is in swim depth.</summary>
        public bool InSwimDepth => _d.InSwimDepth;

        /// <summary>Touching water at any positive depth, including wading. Measured only for a portable lease (see
        /// <see cref="WaterContactKnown"/>); false otherwise.</summary>
        public bool InWater => _d.InWater;

        /// <summary>True when the portable lease sampled the optional water-contact query.</summary>
        public bool WaterContactKnown => _d.WaterContactKnown;

        /// <summary>The game counts the player as swimming (in swim depth, or within its grace period after leaving it).</summary>
        public bool Swimming => _d.Swimming;

        /// <summary>Sum of the wind sources' accelerations at <see cref="Center"/>, m/s², after per-player scaling. While the
        /// previous Drive used LowSlide or SupportedSlide and the player-pose service is usable, each source is multiplied by
        /// its crouch factor. No other stance factor applies.</summary>
        public Vector3 Wind => _d.Wind;

        /// <summary>Number of wind sources contributing to <see cref="Wind"/>.</summary>
        public int WindCount => _d.WindCount;

        /// <summary>One wind source's contribution, best-ranked first; <paramref name="index"/> below <see cref="WindCount"/>.</summary>
        public WindContribution WindAt(int index) =>
            (uint)index < (uint)_d.WindCount ? _d.WindSources[index] : throw new ArgumentOutOfRangeException(nameof(index));

        /// <summary>Contacts from the step after the previous Drive (zero unless <see cref="PreviousCommandFresh"/>).</summary>
        public int ContactCount => _d.ContactCount;

        /// <summary>One contact; <paramref name="index"/> below <see cref="ContactCount"/>.</summary>
        public MotionContact ContactAt(int index) =>
            (uint)index < (uint)_d.ContactCount ? _d.Contacts[index] : throw new ArgumentOutOfRangeException(nameof(index));
    }

    internal struct FrameData
    {
        internal Player Player;
        internal float Dt;
        internal double Time;
        internal Vector3 Position, Center, Velocity, PreviousCommand, Gravity, GroundNormal, SupportVelocity, Input, Facing, Wind;
        internal bool HoldDisplaced, HasPreviousCommand, PreviousFresh, PreviousStepPending, OnGround, Crouching, InSwimDepth, InWater, WaterContactKnown, Swimming;
        internal BodyMode PreviousBody;
        internal float RunSpeed, GroundContactAge;
        internal MotionBranch Branch;
        internal WindContribution[] WindSources;
        internal int WindCount;
        internal MotionContact[] Contacts;
        internal int ContactCount;
    }
}

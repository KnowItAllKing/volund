namespace Volund
{
    /// <summary>Why a motion lease ended. Each lease ends exactly once.</summary>
    public enum MotionEnd
    {
        /// <summary>The holder disposed the lease or its step returned Finish.</summary>
        Released = 0,

        /// <summary>A higher-ranked source took the player. Nothing resumes automatically.</summary>
        Preempted = 1,

        /// <summary>The player entered a state no controller may move: dead, teleporting, attached, asleep, in a cutscene, debug flying, encumbered and so on.</summary>
        Blocked = 2,

        /// <summary>This machine no longer owns the player, or it is no longer the local player. Volund stopped writing at once.</summary>
        OwnershipLost = 3,

        /// <summary>The player object was destroyed (logout, world change). Nothing was written.</summary>
        WorldLeft = 4,

        /// <summary>The step function threw, or Volund's motion service faulted. The player is back under the game's own movement.</summary>
        Faulted = 5,
    }

    /// <summary>Who applies gravity while a controller drives the body.</summary>
    public enum BodyMode
    {
        /// <summary>The physics engine adds gravity after the commanded velocity, as for any falling body.</summary>
        EngineGravity = 0,

        /// <summary>Engine gravity is off; the commanded velocity already includes whatever gravity the controller wants.</summary>
        ControllerGravity = 1,
    }

    /// <summary>How landing damage is judged while a controller drives the body.</summary>
    public enum FallMode
    {
        /// <summary>The game's own fall accounting runs untouched (highest point minus landing height).</summary>
        Vanilla = 0,

        /// <summary>
        /// The game's fall reference is held at the current height every driven tick, so the game charges no landing
        /// damage; the controller judges impacts itself (from the contacts in <c>MotionFrame</c>; it delivers the damage itself, as an ordinary fall hit).
        /// When the game takes over again in the air, the current downward speed is credited as fall height.
        /// </summary>
        TrackControllerImpact = 1,
    }

    /// <summary>The look of a driven player, written to the synchronised animator so every client sees it.</summary>
    public enum MotionPose
    {
        /// <summary>In the air, legs still.</summary>
        Airborne = 0,

        /// <summary>The swimming pose.</summary>
        Swimming = 1,

        /// <summary>Sliding along the ground; the game's slipping pose where it exists.</summary>
        Sliding = 2,

        /// <summary>Carried by momentum through the air; like <see cref="Airborne"/>, but the game's walking velocity follows the body.</summary>
        Coasting = 3,

        /// <summary>
        /// Carried along the ground in the low crouched pose: the game's walking velocity follows the body as in
        /// <see cref="Coasting"/>; on the ground the crouch animation shows without the player counting as sneaking, and
        /// the wind in the frame is each source's crouch share. Needs the player-pose service; without it the pose behaves
        /// as <see cref="Coasting"/> (full wind, no animation). For the rest of a form, airborne steps and the moments
        /// before the first Drive included, hold <c>PlayerPose.SuppressSneak</c> and <c>PlayerPose.ClaimJump</c>.
        /// </summary>
        LowSlide = 4,

        /// <summary>A low slide supported by the controller on a surface without a ground collider.</summary>
        SupportedSlide = 5,
    }

    /// <summary>Which of the game's movement branches the player is in this tick.</summary>
    public enum MotionBranch
    {
        /// <summary>Walking (on the ground or in the air).</summary>
        Walking = 0,

        /// <summary>Swimming, including the game's short grace period after leaving swim depth.</summary>
        Swimming = 1,
    }
}

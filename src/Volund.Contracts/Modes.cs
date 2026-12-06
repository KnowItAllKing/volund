namespace Volund.Contracts
{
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
        /// <summary>The game's own fall accounting (highest point minus landing height). A Drive in the swimming branch resets
        /// the highest point to the current height.</summary>
        Vanilla = 0,

        /// <summary>
        /// Before each driven tick, the game's fall reference is reset to the current height, so the game's own landing
        /// damage sees at most that tick's drop. The controller judges impacts itself (from the contacts in
        /// <c>Frame</c>) and delivers any damage itself, as an ordinary fall hit. When the game takes over again (a
        /// release while this machine owns the player, a Walk, or a Vanilla Drive), the current downward speed is credited as
        /// fall height.
        /// </summary>
        TrackControllerImpact = 1,
    }

    /// <summary>The look of a driven player. Volund writes it to the player's synchronised animator, when there is one,
    /// so every client sees it.</summary>
    public enum MotionPose
    {
        /// <summary>In the air, legs still.</summary>
        Airborne = 0,

        /// <summary>The swimming pose.</summary>
        Swimming = 1,

        /// <summary>Sliding along the ground; the game's slipping pose where it exists.</summary>
        Sliding = 2,

        /// <summary>Carried by momentum through the air; like <see cref="MotionPose.Airborne"/>, but the game's walking velocity follows the body.</summary>
        Coasting = 3,

        /// <summary>
        /// Carried along the ground in the low crouched pose: the game's walking velocity follows the body as in
        /// <see cref="Coasting"/>; on the ground the crouch animation shows without the player counting as sneaking, except
        /// during an attack, bow draw, block, dodge or stagger. From the next step on, the wind in the frame is each source's
        /// crouch share. Needs the player-pose service; without it the pose behaves as <see cref="Coasting"/> (full wind, no
        /// animation). To keep the same input behavior in the air and before the first Drive, hold
        /// <c>PlayerPose.SuppressSneak</c> and <c>PlayerPose.ClaimJump</c>.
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

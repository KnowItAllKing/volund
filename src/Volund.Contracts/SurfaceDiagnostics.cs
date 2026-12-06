namespace Volund.Contracts
{
    /// <summary>First failed check in one footprint measurement, route plan or route step.</summary>
    public enum SurfaceRefusal
    {
        /// <summary>All checks passed.</summary>
        None,
        /// <summary>The required service or binding is unavailable.</summary>
        Unavailable,
        /// <summary>The target exceeds reach.</summary>
        OutOfReach,
        /// <summary>No supporting contact was found.</summary>
        NoSupport,
        /// <summary>The contact is on a movable or ineligible surface.</summary>
        NotFixed,
        /// <summary>The selected support changed.</summary>
        SupportChanged,
        /// <summary>The contacts belong to different support groups.</summary>
        DifferentSupportGroup,
        /// <summary>The current pose needs a zero-travel check.</summary>
        UncheckedPose,
        /// <summary>The checked body pose has moved.</summary>
        PoseMoved,
        /// <summary>The query dimensions are invalid.</summary>
        InvalidDimensions,
        /// <summary>The face normal exceeds the angular limit.</summary>
        FaceAngle,
        /// <summary>No left boot contact.</summary>
        LeftBootMissing,
        /// <summary>No right boot contact.</summary>
        RightBootMissing,
        /// <summary>The boot contacts do not share a plane within tolerance.</summary>
        BootsNotCoplanar,
        /// <summary>A discontinuity separates the foot contacts.</summary>
        FootDiscontinuity,
        /// <summary>The upright capsule lacks clearance.</summary>
        UprightBlocked,
        /// <summary>The turn needs more sweep segments than allowed.</summary>
        TurnBudget,
        /// <summary>A sweep blocked the turn.</summary>
        TurnBlocked,
        /// <summary>The displayed capsule lacks clearance.</summary>
        DisplayBlocked,
        /// <summary>The surface exceeds the native walking slope.</summary>
        NotWalkable,
        /// <summary>The landing is wet.</summary>
        Wet,
        /// <summary>No ground was found below the sample.</summary>
        NoGroundBelow,
        /// <summary>No inward crossing direction could be established.</summary>
        NoInwardDirection,
        /// <summary>No standing surface was found above the lip.</summary>
        NoTop,
        /// <summary>The standing surface exceeds the allowed reach.</summary>
        TopBeyondReach,
        /// <summary>A required rim contact is absent.</summary>
        RimMissing,
        /// <summary>The rim contact is too steep to walk on.</summary>
        RimNotWalkable,
        /// <summary>The rim falls outside the accepted plane tolerance.</summary>
        RimNotCoplanar,
        /// <summary>A character occupies the landing.</summary>
        LandingOccupied,
        /// <summary>An obstruction blocks the lift.</summary>
        LiftBlocked,
        /// <summary>An obstruction blocks the crossing.</summary>
        CrossingBlocked,
        /// <summary>An obstruction blocks the descent.</summary>
        DescentBlocked,
        /// <summary>An obstruction prevents walking onto the ground.</summary>
        WalkOnBlocked,
        /// <summary>The destination capsule lacks clearance.</summary>
        LandingBlocked,
        /// <summary>An obstruction blocks the next route step.</summary>
        RouteStepBlocked,
        /// <summary>The body did not settle within the allowed time.</summary>
        SettleTimedOut,
        /// <summary>No standing route passed the checks.</summary>
        NoRoute,
        /// <summary>The physics query filled its result buffer.</summary>
        QueryBufferFull,
        /// <summary>The support lies outside the permitted wall angles.</summary>
        OutsideWallBand,
        /// <summary>The support ends ahead of the proposed step.</summary>
        SupportEndsAhead,
        /// <summary>The fitted plane residual exceeds tolerance.</summary>
        FitResidual,
        /// <summary>A ray normal exceeds the angular tolerance.</summary>
        FitRayAngle,
    }

    /// <summary>Optional companion to a footprint or standing route. Read immediately after the
    /// operation, before another measurement. Success clears the reason.</summary>
    public interface ISurfaceDiagnostics
    {
        /// <summary>The last operation’s reason, or None when it succeeded. A footprint and the routes planned from it share
        /// one value.</summary>
        SurfaceRefusal LastRefusal { get; }
    }

    /// <summary>Measurements at the last surface check. Angles are degrees; boot offsets
    /// are signed metres from the middle contact plane. Read before the next query. A value is updated only when the
    /// query reaches the check that measures it; after an earlier refusal it can still hold an older value.</summary>
    public interface ISurfaceAngles
    {
        /// <summary>Angle between the measured and reference face normals in degrees.</summary>
        float FaceDegrees { get; }
        /// <summary>Maximum accepted face angle in degrees.</summary>
        float LimitDegrees { get; }
        /// <summary>Signed distance of the left boot from the middle contact plane in metres.</summary>
        float LeftOffset { get; }
        /// <summary>Signed distance of the right boot from the middle contact plane in metres.</summary>
        float RightOffset { get; }
        /// <summary>Angle between the two boot contact normals in degrees.</summary>
        float BootDegrees { get; }
        /// <summary>Largest rotation the last capsule and skin can sweep in 32 segments, in degrees.</summary>
        float SweepLimitDegrees { get; }
    }
}

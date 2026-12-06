using System;
using System.Numerics;

namespace Volund.Contracts
{
    /// <summary>Disc and clearance dimensions in metres, angular bounds in degrees.
    /// RayCount includes the centre and 4–8 equally spaced rays around the rim.</summary>
    public struct FittedFootprintSettings
    {
        /// <summary>Total number of probes, including the centre.</summary>
        public int RayCount;
        /// <summary>Radius of the footprint sampling disc in metres.</summary>
        public float Radius;
        /// <summary>Largest allowed distance of a contributing contact from the fitted plane, in metres.</summary>
        public float MaxResidual;
        /// <summary>Maximum allowed angular deviation of a contributing contact normal, in degrees.</summary>
        public float RayDegrees;
        /// <summary>Maximum probe reach in metres.</summary>
        public float Reach;
        /// <summary>Clearance allowance in metres.</summary>
        public float Skin;
        /// <summary>Presentation rotation allowed per second, added to the per-metre allowance. The display turns further
        /// when needed to stay within the maximum display lag.</summary>
        public float DisplayDegreesPerSecond;
        /// <summary>Presentation rotation allowed per metre of travel, added to the per-second allowance. The display turns
        /// further when needed to stay within the maximum display lag.</summary>
        public float DisplayDegreesPerMetre;
        /// <summary>Maximum angle between the displayed body and the proof, also limited by RayDegrees.
        /// Zero preserves the ray bound for callers using the original settings.</summary>
        public float MaxDisplayLagDegrees;
        /// <summary>Allow one lower rim ray on adjacent fixed, walkable ground within Skin of the
        /// plane. The centre and remaining rays must surround and prove the footing on the original
        /// support. Needs a RayCount of at least six; with five it has no effect. Defaults to false.</summary>
        public bool AllowAdjacentGround;
        /// <summary>Full-speed travel in metres for this tick, used by Retrace and TryReturn. Rests farther
        /// than two strides away are approached one stride per tick. Zero keeps the original spacing.</summary>
        public float RetraceStride;
    }

    /// <summary>Measure the same world-space disc at rest or at a proposed displacement.
    /// First establish the current pose with zero travel. Only an actual measurement advances
    /// the presentation clock (seconds) or saves a footing. Normal is the support proof;
    /// DisplayNormal is the clearance-checked presentation at the actual body.</summary>
    public interface IFittedFootprint
    {
        /// <summary>Measure support and clearance over the disc for the proposed displacement. Return the fitted feet, normal
        /// and separation. Settings must be filled in: 5 to 9 rays; positive, finite radius and residual; a ray angle above 0
        /// and below 90 degrees; positive skin; reach greater than skin; finite, non-negative display rates; and a display
        /// lag from 0 to 90 degrees. Seconds must be finite and non-negative. Otherwise the result is Obstructed with
        /// InvalidDimensions.</summary>
        SurfaceResult SampleFitted(Vector3 travel, in FittedFootprintSettings settings, float seconds,
            out Vector3 feet, out Vector3 normal, out float separation);
        /// <summary>Clearance-checked normal used for presentation at the actual body.</summary>
        Vector3 DisplayNormal { get; }
    }

    /// <summary>Choose a displacement in metres for reversing along recently proved capsule centres,
    /// including undoing a separation correction. Back input within 45 degrees takes one recorded
    /// step at its original spacing, subject to RetraceStride. Other input keeps its proposed displacement.
    /// The returned displacement requires a fresh forecast before the body moves.</summary>
    public interface IFittedRestTrail
    {
        /// <summary>Choose a proposed displacement back along measured rests. The caller must check it before moving.</summary>
        Vector3 Retrace(Vector3 proposedTravel, in FittedFootprintSettings settings);
        /// <summary>Discard the recorded rests.</summary>
        void ClearTrail();
    }

    /// <summary>Controls and their reference frame for an accepted walking step. View and
    /// Forward are world-space directions. Axes are the side and forward inputs in that frame.</summary>
    public readonly struct RestWalkCommand
    {
        /// <summary>Sideways and forward input in the recorded reference frame.</summary>
        public readonly Vector2 Axes;
        /// <summary>World-space viewing direction when the step was admitted.</summary>
        public readonly Vector3 View;
        /// <summary>World-space forward direction when the step was admitted.</summary>
        public readonly Vector3 Forward;
        /// <summary>Record the input axes and directions used to admit a walking step.</summary>
        public RestWalkCommand(Vector2 axes, Vector3 view, Vector3 forward)
        { Axes = axes; View = view; Forward = forward; }
    }

    /// <summary>Match controls separately from the measured travel between rests. Record the
    /// command only for a freshly admitted walking step. A correction carries no new command.
    /// A return travel (metres) still requires the usual fresh footprint and clearance checks.</summary>
    public interface ICommandedRestTrail
    {
        /// <summary>Input recorded with the most recent rest in the trail.</summary>
        RestWalkCommand LastWalk { get; }
        /// <summary>Associate the admitted walking step with its input. Call after accepting the forecast and before the
        /// actual sample that measures the new rest; that sample consumes it, and LastWalk shows it only if a new rest is
        /// recorded. Ignored before the first fitted sample.</summary>
        void RecordWalk(RestWalkCommand command);
        /// <summary>Propose travel toward a recorded rest. The caller must check clearance again.</summary>
        bool TryReturn(in FittedFootprintSettings settings, out Vector3 travel);
        /// <summary>Stop following the return trail.</summary>
        void CancelReturn();
    }

    /// <summary>The actual capsule centre in world metres at the last successful zero-travel sample.</summary>
    public interface ICheckedCapsuleCenter
    {
        /// <summary>World-space capsule centre at the last successful zero-travel sample.</summary>
        Vector3 CheckedCenter { get; }
    }

    /// <summary>A clear uphill forecast can see a walkable triangle under the leading rim
    /// before the fitted plane itself is walkable. Valid until the next sample. Planning the
    /// upright settle checks that contact, the ground below and clearance from the current pose.</summary>
    public interface IFittedWalkOnFootprint
    {
        /// <summary>Whether the leading rim reached a walkable contact in the preceding forecast.</summary>
        bool WalkableAhead { get; }
        /// <summary>Plan an upright settle from the leading rim's walkable contact.</summary>
        IStandingRoute FindWalkOnAhead(float skin);
    }

    /// <summary>Measurements of the last disc, including failed measurements.</summary>
    public interface IFittedSurfaceDiagnostics
    {
        /// <summary>Number of rays that hit in the most recent disc measurement.</summary>
        int RaysHit { get; }
        /// <summary>Largest deviation from the fitted plane in metres.</summary>
        float LargestResidual { get; }
        /// <summary>Largest angle between a contributing ray's contact normal and the fitted normal, in degrees.</summary>
        float WorstRayDegrees { get; }
    }

    /// <summary>Location of a sample on the fitted support disc.</summary>
    public enum DiscRayPosition
    {
        /// <summary>Centre of the disc.</summary>
        Centre,
        /// <summary>Upper rim.</summary>
        Above,
        /// <summary>Lower rim.</summary>
        Below,
        /// <summary>Lateral rim.</summary>
        Side,
    }

    /// <summary>One ray of the last disc. Leading is relative to the proposed tangent travel.
    /// Contact is None on the selected support. Signed offset (metres) and normal angle (degrees)
    /// are NaN when no plane was fitted or this contact did not contribute to it.</summary>
    public readonly struct DiscRayReading
    {
        /// <summary>Location of this ray on the disc.</summary>
        public readonly DiscRayPosition Position;
        /// <summary>Whether the ray lies on the leading side of proposed travel.</summary>
        public readonly bool Leading;
        /// <summary>Reason this contact failed, or None for the selected support.</summary>
        public readonly SurfaceRefusal Contact;
        /// <summary>Signed distance from the fitted plane in metres, or NaN if unused.</summary>
        public readonly float PlaneOffset;
        /// <summary>Angle from the fitted normal in degrees, or NaN if unused.</summary>
        public readonly float NormalDegrees;
        /// <summary>Record one disc sample and its contributions to the fitted plane.</summary>
        public DiscRayReading(DiscRayPosition position, bool leading, SurfaceRefusal contact,
            float planeOffset = float.NaN, float normalDegrees = float.NaN)
        { Position = position; Leading = leading; Contact = contact; PlaneOffset = planeOffset; NormalDegrees = normalDegrees; }
    }

    /// <summary>Read before the next fitted sample. Ray zero is the centre. An early refusal
    /// before casting has no rays. FitRefusal precedes retention and clearance checks.</summary>
    public interface IFittedRayDiagnostics : IFittedSurfaceDiagnostics
    {
        /// <summary>Per-ray results of the most recent disc measurement, centre first.</summary>
        ReadOnlySpan<DiscRayReading> Rays { get; }
        /// <summary>Whether the last disc measurement produced a plane.</summary>
        bool HasMeasuredPlane { get; }
        /// <summary>First refusal recorded while fitting the last disc.</summary>
        SurfaceRefusal FitRefusal { get; }
    }
}

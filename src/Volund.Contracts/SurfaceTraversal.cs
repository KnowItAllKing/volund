using System;
using System.Numerics;

namespace Volund.Contracts
{
    /// <summary>Native actions a traversal input hold may prevent.</summary>
    [Flags]
    public enum TraversalActions
    {
        /// <summary>No actions selected.</summary>
        None = 0,
        /// <summary>Attack input.</summary>
        Attack = 1,
        /// <summary>Block input.</summary>
        Block = 2,
        /// <summary>Dodge input.</summary>
        Dodge = 4,
        /// <summary>Build input.</summary>
        Build = 8,
        /// <summary>Using an item on an interactable: the use-on action, and item use while hovering one. Item use from the
        /// inventory is not blocked.</summary>
        Tool = 16,
        /// <summary>Interaction input.</summary>
        Interact = 32,
    }

    /// <summary>Missing support, obstructed clearance, or a safe footprint and path.</summary>
    public enum SurfaceResult
    {
        /// <summary>Required support is missing.</summary>
        Missing,
        /// <summary>Geometry blocks the tested pose or path.</summary>
        Obstructed,
        /// <summary>Support and clearance checks passed.</summary>
        Clear,
    }

    /// <summary>Support under both feet and clearance for the upright and oriented capsules.</summary>
    public interface ISurfaceFootprint
    {
        /// <summary>Sample zero travel at the body's current pose first. A nonzero travel is a world-space
        /// displacement in metres from that checked pose and requires a successful zero-travel sample there.
        /// Heading is a unit tangent. Reach, boot spacing, clearance skin and signed normal correction
        /// (separation) are in metres. A clear sample returns the world-space foot position and outward unit normal.
        /// A zero-travel sample within the skin of a proven pose may retain its footing after verifying the
        /// original contacts and both clearances. Every nonzero displacement requires its own complete measurement.</summary>
        SurfaceResult Sample(Vector3 travel, Vector3 heading, float reach, float width, float skin,
            out Vector3 feet, out Vector3 normal, out float separation);
    }

    /// <summary>Owner input for a live motion lease. Read the latches on the game thread.</summary>
    public interface ITraversalInput
    {
        /// <summary>Whether the hold can still receive traversal input.</summary>
        bool IsActive { get; }
        /// <summary>The native actions to prevent while this hold is active.</summary>
        TraversalActions Blocked { get; set; }
        /// <summary>Latest movement axes in the input's own local frame, X right and Y forward, before native rotation.</summary>
        Vector2 Move { get; }
        /// <summary>Whether a jump press was captured since the last take. Clears the latch.</summary>
        bool TakeJump();
        /// <summary>Whether a blocked attack, block, dodge, tool use or interaction was attempted since the last take. A
        /// blocked build does not set it, in the game or in the testing kit. Clears the latch.</summary>
        bool TakeRefusal();
        /// <summary>Largest received pushback speed in metres per second since the last take. Resets to zero.</summary>
        float TakePushSpeed();
    }

    /// <summary>Orient the visible rig and head pivot during an owned motion lease.</summary>
    public interface IOrientedPresentation
    {
        /// <summary>Whether the hold can still present a pose.</summary>
        bool IsActive { get; }
        /// <summary>Whether the last pivot clearance check permitted the camera to use the displayed head.</summary>
        bool CameraClear { get; }
        /// <summary>Place the boots at a world-space position in metres with outward unit normal and unit facing tangent.
        /// Expiry is an absolute time in ZNet seconds after which observers stop showing the pose; this machine keeps
        /// showing it until Clear or the end of the hold. The game ignores it inside a Volund callback.</summary>
        void Place(Vector3 feet, Vector3 normal, Vector3 facing, double expiry);
        /// <summary>Drop the published pose and restore the rig. The hold and its input remain active for another Place.
        /// The game ignores it inside a Volund callback.</summary>
        void Clear();
    }

    /// <summary>From a checked footprint, find room to stand on the fixed surface immediately above the lip.</summary>
    public interface IStandingFootprint
    {
        /// <summary>Maximum distance from the last supported feet to the standing surface, in metres.
        /// Returns null unless the complete upright route has clearance.</summary>
        IStandingRoute FindStandingRoute(float reach, float skin);
    }

    /// <summary>Native walking transitions from the most recently sampled clear footprint.</summary>
    public interface IWalkableFootprint : IStandingFootprint
    {
        /// <summary>Minimum world-up component of a unit normal on which the player can walk.</summary>
        float WalkableNormalY { get; }
        /// <summary>A character alone blocked the most recent standing-route or room check.</summary>
        bool LandingOccupied { get; }
        /// <summary>Measure a direct upright settle onto the last sampled walkable contact, with no lift or crossing leg.</summary>
        IStandingRoute FindWalkOnRoute(float skin);
    }

    /// <summary>Read-only measurements for an upright motion controller. All positions are world-space capsule centres in metres.</summary>
    public interface IStandingRoute
    {
        /// <summary>World-space capsule centre at the end of the standing route, in metres.</summary>
        Vector3 Destination { get; }
        /// <summary>World height of the crossing leg of the route in metres. A walk-on route has no crossing leg: this is
        /// the capsule centre's height when the route was planned.</summary>
        float CrossingHeight { get; }
        /// <summary>Recheck ownership, fixed support and room to stand. Grounded means fresh native
        /// walkable contact on the selected collider, its fixed support group or the neighbouring terrain at a seam.
        /// When only a character blocks the destination, the measured centre is still available. A route from a read-only
        /// survey always reports grounded false.</summary>
        bool Measure(out Vector3 center, out bool grounded);
        /// <summary>Sweep the current upright capsule along the proposed world-space displacement, in metres.</summary>
        bool ClearStep(Vector3 displacement);
    }
}

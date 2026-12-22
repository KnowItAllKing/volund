using System.Numerics;

namespace Volund.Bodies
{
    /// <summary>Reports whether the captured collider is the body's current locomotion support.</summary>
    public interface IFixedGroundContact
    {
        /// <summary>Whether the captured collider is the body's current ground contact.</summary>
        bool SupportsBody { get; }
    }

    /// <summary>Experimental. Measures displacement from a captured stationary surface without moving either body.</summary>
    public interface IFixedContact
    {
        /// <summary>Recheck the captured surface and return the correction from the body point to the contact in metres.</summary>
        bool TryError(out Vector3 displacement);
        /// <summary>Whether nothing else is in the way of the short correction that TryError returns, given as a world-space
        /// step. The captured surface and the rest of its support never refuse it; for terrain the support is the whole tile, a
        /// rise in it included. A longer step needs a check of its own, such as IBodyPath.ShapeSweep for a loose body. The game
        /// answers true for a zero step without checking.</summary>
        bool Clear(Vector3 step);
    }
}

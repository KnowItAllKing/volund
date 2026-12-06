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
        /// <summary>Whether the body can take the proposed world-space step without an obstruction. The game answers true for a
        /// zero step without checking.</summary>
        bool Clear(Vector3 step);
    }
}

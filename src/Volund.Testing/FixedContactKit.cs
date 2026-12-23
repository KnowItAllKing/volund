using System.Numerics;
using Volund.Bodies;

namespace Volund.Testing
{
    /// <summary>Script the presence, correction and clearance of a captured surface.</summary>
    public sealed class FixedContactKit : IFixedContact, IFixedGroundContact
    {
        /// <summary>Whether the object still exists in the simulated scene. Controls only TryError: to simulate a lost
        /// support, also set SupportsBody and Obstructed.</summary>
        public bool Present = true;
        /// <summary>Whether Clear refuses every step, a zero one included. The kit simulates no obstacles.</summary>
        public bool Obstructed;
        /// <summary>Correction to return when measuring the contact.</summary>
        public Vector3 Error;
        /// <inheritdoc/>
        public bool SupportsBody { get; set; } = true;
        /// <inheritdoc/>
        public bool TryError(out Vector3 displacement) { displacement = Error; return Present; }
        /// <inheritdoc/>
        public bool Clear(Vector3 step) => !Obstructed;
    }
}

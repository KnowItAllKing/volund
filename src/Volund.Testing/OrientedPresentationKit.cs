using System.Numerics;
using Volund.Contracts;

namespace Volund.Testing
{
    /// <summary>Records oriented presentation requests without creating a visible rig.</summary>
    public sealed class OrientedPresentationKit : IOrientedPresentation, System.IDisposable
    {
        /// <inheritdoc/>
        public bool IsActive { get; private set; } = true;
        /// <summary>World position of the feet in metres.</summary>
        public Vector3 Feet;
        /// <summary>Outward normal of the presented footing.</summary>
        public Vector3 Up;
        /// <summary>World-space direction the simulated player faces.</summary>
        public Vector3 Facing;
        /// <summary>Absolute network time in seconds when the published pose expires.</summary>
        public double Expiry;
        /// <inheritdoc/>
        public bool CameraClear { get; set; } = true;
        /// <inheritdoc/>
        public void Clear()
        {
            Feet = Up = Facing = default;
            Expiry = 0;
            CameraClear = true;
        }
        /// <summary>Release this handle and stop applying its effect.</summary>
        public void Dispose() { Clear(); IsActive = false; }
        /// <inheritdoc/>
        public void Place(Vector3 feet, Vector3 normal, Vector3 facing, double expiry)
        {
            if (!IsActive) return;
            Feet = feet;
            Up = normal;
            Facing = facing;
            Expiry = expiry;
        }
    }
}

using System;
using System.Numerics;
using Volund.Bodies;

namespace Volund.Testing
{
    /// <summary>Scriptable scene queries for a loose body.</summary>
    public sealed class BodyPathKit : IBodyPath, IBodyFallPath, IBodyCorridor, IBodyContactClearance
    {
        /// <summary>Return the allowed travel distance for a shape sweep.</summary>
        public Func<Vector3,float,float> Sweep = (_, distance) => distance;
        /// <summary>Return whether the necessary zones are loaded.</summary>
        public Func<Vector3,float,bool> Zone = (_, __) => true;
        /// <summary>Return whether ward protection applies at the position and margin.</summary>
        public Func<Vector3,float,bool> Ward = (_, __) => false;
        /// <summary>Return the liquid level at the sampled position.</summary>
        public Func<Vector3,float> Water = _ => -10000;
        /// <summary>Return the dry floor height, or null if no floor is found within depth.</summary>
        public Func<Vector3,float,float?> Ground = (_, __) => 0;
        /// <summary>Classify nearby obstructions in the landing column.</summary>
        public Func<Vector3,Vector3,float,BodyObstacle> Nearby = (_, __, ___) => BodyObstacle.None;
        /// <summary>Optional full landing-column check, including departure geometry.</summary>
        public Func<Vector3, Vector3, float, float, BodyDeparture, BodyObstacle> ClearanceQuery;
        /// <summary>Receive the segment and margins before repeated path queries.</summary>
        public Action<Vector3, Vector3, float, float> PrepareCorridor;
        /// <summary>Return the lower bound for dry support along the complete strip, or null.</summary>
        public Func<Vector3, Vector3, float, float, float?> LandingStrip;
        /// <inheritdoc/>
        public bool TryLandingFloor(Vector3 start, Vector3 end, float radius, float depth, out float floor)
        {
            var result = LandingStrip?.Invoke(start, end, radius, depth);
            floor = result.GetValueOrDefault();
            return result.HasValue;
        }
        /// <summary>Return true for a player in the fall column.</summary>
        public Func<Vector3, float, bool> FallingOnPlayer = (_, __) => false;
        /// <inheritdoc/>
        public bool PlayerBelow(Vector3 center, float radius) => FallingOnPlayer(center, radius);
        /// <inheritdoc/>
        public void Prepare(Vector3 start, Vector3 end, float margin, float depth) => PrepareCorridor?.Invoke(start, end, margin, depth);
        /// <inheritdoc/>
        public float ShapeSweep(Vector3 dir, float distance) => Sweep(dir, distance);
        /// <inheritdoc/>
        public bool Loaded(Vector3 p, float margin) => Zone(p, margin);
        /// <inheritdoc/>
        public bool Warded(Vector3 p, float margin) => Ward(p, margin);
        /// <inheritdoc/>
        public float LiquidLevel(Vector3 p) => Water(p);
        /// <inheritdoc/>
        public bool DrySupport(Vector3 p, float depth, out float height)
        {
            var value = Ground(p, depth);
            height = value.GetValueOrDefault();
            return value.HasValue;
        }
        /// <inheritdoc/>
        public bool ClearOfPlayersBoatsAndStructures(Vector3 p, Vector3 landing, float footprint, float clearance) =>
            Nearby(p, landing, footprint + clearance) == BodyObstacle.None;
        /// <inheritdoc/>
        public BodyObstacle Clearance(Vector3 p, Vector3 landing, float footprint, float clearance, BodyDeparture departure) =>
            ClearanceQuery?.Invoke(p, landing, footprint, clearance, departure) ?? Nearby(p, landing, footprint + clearance);
    }
}

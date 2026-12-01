using System.Numerics;

namespace Volund.Bodies
{
    /// <summary>Reason a loose-body path or landing was refused.</summary>
    public enum BodyObstacle
    {
        /// <summary>No obstruction.</summary>
        None,
        /// <summary>Solid geometry obstructs travel.</summary>
        Solid,
        /// <summary>A ward protects this area.</summary>
        Ward,
        /// <summary>The required zone is unavailable.</summary>
        Zone,
        /// <summary>Liquid covers the landing.</summary>
        Water,
        /// <summary>Ground support is too far below.</summary>
        Drop,
        /// <summary>A boat intersects the path.</summary>
        Boat,
        /// <summary>A player intersects the path.</summary>
        Player,
        /// <summary>A structure intersects the path.</summary>
        Structure,
        /// <summary>The query exceeds its supported range.</summary>
        Range,
    }

    /// <summary>Experimental interface. Query members may be added. Owned loose-body scene measurements. Positions and distances are in world metres.</summary>
    public interface IBodyPath
    {
        /// <summary>Measure how far the body can travel along the direction before hitting an obstruction.</summary>
        float ShapeSweep(Vector3 direction, float distance);
        /// <summary>Whether the zones within the requested margin are ready.</summary>
        bool Loaded(Vector3 position, float margin);
        /// <summary>Whether ward protection restricts the proposed position.</summary>
        bool Warded(Vector3 position, float margin);
        /// <summary>Height of the liquid surface at the world position.</summary>
        float LiquidLevel(Vector3 position);
        /// <summary>Find dry support within the specified depth and return its height.</summary>
        bool DrySupport(Vector3 position, float depth, out float height);
        /// <summary>Classify the first obstruction to the proposed landing and its clearance column.</summary>
        BodyObstacle Clearance(Vector3 position, Vector3 landing, float footprint, float clearance, BodyDeparture departure);
    }

    /// <summary>Experimental acceleration for repeated queries along one segment.</summary>
    public interface IBodyCorridor
    {
        /// <summary>Prepare repeated path queries along this segment, with the supplied margin and depth.</summary>
        void Prepare(Vector3 start, Vector3 end, float margin, float depth);
        /// <summary>Certify continuous dry support under the whole strip. Floor is a lower bound for clearance.</summary>
        bool TryLandingFloor(Vector3 start, Vector3 end, float radius, float depth, out float floor);
    }

    /// <summary>Clearance for short contact corrections whose static geometry is checked by a separate shape sweep.</summary>
    public interface IBodyContactClearance
    {
        /// <summary>Check the landing column for players, boats and structures.</summary>
        bool ClearOfPlayersBoatsAndStructures(Vector3 center, Vector3 landing, float footprint, float clearance);
    }

    /// <summary>Experimental check for a player in the vertical fall column.</summary>
    public interface IBodyFallPath
    {
        /// <summary>Whether a player occupies the fall column beneath the body.</summary>
        bool PlayerBelow(Vector3 center, float radius);
    }

    /// <summary>Experimental outward-only passage from an initially overlapping player collider.</summary>
    public readonly struct BodyDeparture
    {
        /// <summary>Network ID of the player overlapping the launch point.</summary>
        public readonly long Player;
        /// <summary>World position of the player at launch.</summary>
        public readonly Vector3 PlayerPosition;
        /// <summary>Body centre at launch, in world metres.</summary>
        public readonly Vector3 Origin;
        /// <summary>Body centre at the current step, in world metres.</summary>
        public readonly Vector3 Current;
        /// <summary>Direction of travel away from the initial overlap.</summary>
        public readonly Vector3 Direction;
        private readonly float? _initialRadius;
        /// <summary>Record the player and geometry of an initially overlapping launch.</summary>
        public BodyDeparture(long player, Vector3 playerPosition, Vector3 origin, Vector3 current, Vector3 direction)
            : this(player, playerPosition, origin, current, direction, null) { }
        /// <summary>Record the player and geometry of an initially overlapping launch.</summary>
        public BodyDeparture(long player, Vector3 playerPosition, Vector3 origin, Vector3 current, Vector3 direction,
            float? initialRadius)
        {
            _initialRadius = initialRadius;
            Player = player;
            PlayerPosition = playerPosition;
            Origin = origin;
            Current = current;
            Direction = direction;
        }

        /// <summary>Prove full clearance using the nearest point on the live collider and both ends of the landing column.</summary>
        public bool ClearsPlayer(Vector3 closestNow, Vector3 position, Vector3 landing)
        {
            if (!_initialRadius.HasValue) return false;
            var normal = Current - closestNow;
            float distance = normal.Length();
            if (distance == 0 || distance < _initialRadius.Value) return false;
            float required = _initialRadius.Value * distance;
            return Vector3.Dot(position - closestNow, normal) >= required &&
                Vector3.Dot(landing - closestNow, normal) >= required;
        }

        /// <summary>Check whether the proposed landing stays outside the moving player's separating plane or beside the player's feet.</summary>
        public bool Allows(long player, Vector3 playerPosition, Vector3 closestAtOrigin, Vector3 closestNow,
            Vector3 landing, float radius)
            => Allows(player, playerPosition, closestAtOrigin, closestNow, landing, radius, Current, 0);

        /// <summary>Also certify an outward landing column beside the live player's bounds.</summary>
        public bool Allows(long player, Vector3 playerPosition, Vector3 closestAtOrigin, Vector3 closestNow,
            Vector3 landing, float radius, Vector3 closestOnColumn, float footprint)
        {
            if (Player == 0 || player != Player)
                return false;
            // closestAtOrigin is measured on the live collider at the translated launch point.
            var initial = Origin - PlayerPosition - (closestAtOrigin - playerPosition);
            var outward = Current - closestNow;
            // The nearest point on the live collider defines a separating plane for the proposed
            // movement and its landing. A caster who steps across that plane loses the exception.
            float launchRadius = _initialRadius ?? radius;
            if (!(initial.LengthSquared() < launchRadius * launchRadius && Vector3.Dot(Direction, outward) > 0))
                return false;
            if (Vector3.Dot(landing - Current, outward) >= -.0001f) return true;
            // Near the rounded foot of a capsule, the floor under a tilted drop can be on the
            // other side of the tangent plane. Prove the whole column stays beside the player.
            var lateral = Current - closestOnColumn;
            lateral.Y = 0;
            return lateral.LengthSquared() > footprint * footprint && Vector3.Dot(Direction, lateral) > 0 &&
                Vector3.Dot(landing - Current, lateral) >= 0;
        }
    }

}

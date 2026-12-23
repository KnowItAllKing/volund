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
        /// <summary>Measure how far the body can travel along the direction before hitting an obstruction. Characters are
        /// not obstructions here: check players separately, for example with Clearance.</summary>
        float ShapeSweep(Vector3 direction, float distance);
        /// <summary>Whether the zones within the requested margin are ready.</summary>
        bool Loaded(Vector3 position, float margin);
        /// <summary>Whether ward protection restricts the proposed position.</summary>
        bool Warded(Vector3 position, float margin);
        /// <summary>Height of the liquid surface at the world position.</summary>
        float LiquidLevel(Vector3 position);
        /// <summary>Find fixed ground within the specified depth and return its height. The ground may be under liquid:
        /// compare with <see cref="LiquidLevel"/>.</summary>
        bool DrySupport(Vector3 position, float depth, out float height);
        /// <summary>Classify an obstruction to the proposed landing and its clearance column. A player or boat is
        /// reported as soon as one is found; otherwise a structure is reported before a solid. Solids count only within
        /// the footprint. A full candidate buffer reports Solid.</summary>
        BodyObstacle Clearance(Vector3 position, Vector3 landing, float footprint, float clearance, BodyDeparture departure);
    }

    /// <summary>Experimental acceleration for repeated queries along one segment.</summary>
    public interface IBodyCorridor
    {
        /// <summary>Prepare repeated path queries along this segment, with the supplied margin and depth.</summary>
        void Prepare(Vector3 start, Vector3 end, float margin, float depth);
        /// <summary>Certify continuous dry support under the whole strip. Floor is a lower bound for clearance. Needs a
        /// prepared corridor and a terrain tile found by an earlier DrySupport on it; until then, or for a strip off that
        /// tile, it returns false. It also returns false for a strip that the corridor does not cover, with the strip's
        /// radius and from its top down to the lowest ground under it; a Clearance beyond the prepared corridor can replace
        /// that corridor. On false, check support point by point.</summary>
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

        /// <summary>Prove full clearance using the nearest point on the live collider and both ends of the landing column.
        /// Always false for a departure built without an initial radius.</summary>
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

        /// <summary>Check whether the proposed landing stays outside the moving player's separating plane, for an outward
        /// departure that began overlapping this player. To also accept a landing beside the player's feet, use the
        /// overload that takes the closest point on the column.</summary>
        public bool Allows(long player, Vector3 playerPosition, Vector3 closestAtOrigin, Vector3 closestNow,
            Vector3 landing, float radius)
            => Allows(player, playerPosition, closestAtOrigin, closestNow, landing, radius, Current, 0);

        /// <summary>Also certify an outward landing column beside the live player's bounds.</summary>
        public bool Allows(long player, Vector3 playerPosition, Vector3 closestAtOrigin, Vector3 closestNow,
            Vector3 landing, float radius, Vector3 closestOnColumn, float footprint)
        {
            if (Player == 0 || player != Player)
                return false;
            var initial = Origin - PlayerPosition - (closestAtOrigin - playerPosition);
            var outward = Current - closestNow;
            float launchRadius = _initialRadius ?? radius;
            if (!(initial.LengthSquared() < launchRadius * launchRadius && Vector3.Dot(Direction, outward) > 0))
                return false;
            if (Vector3.Dot(landing - Current, outward) >= -.0001f) return true;
            var lateral = Current - closestOnColumn;
            lateral.Y = 0;
            return lateral.LengthSquared() > footprint * footprint && Vector3.Dot(Direction, lateral) > 0 &&
                Vector3.Dot(landing - Current, lateral) >= 0;
        }
    }

}

namespace Volund.Bodies
{
    internal struct FixedSweep
    {
        internal enum Hit { Endpoint, SameSupport, StandingGround, Obstacle }
        private const float ContactSkin = .01f;

        internal bool Blocked { get; private set; }

        internal Hit Check(float travel, float distance, bool selected, bool sameSupport, bool standing, float normalDot)
        {
            var hit = Classify(travel, distance, selected, sameSupport, standing, normalDot);
            Blocked |= hit == Hit.Obstacle;
            return hit;
        }

        private static Hit Classify(float travel, float distance, bool selected, bool sameSupport, bool standing, float normalDot)
        {
            if (!(distance >= 0 && float.IsFinite(distance) && travel >= 0 && float.IsFinite(travel))) return Hit.Obstacle;
            if (selected && distance >= travel - ContactSkin) return Hit.Endpoint;
            if (sameSupport) return Hit.SameSupport;
            // Only travel after the foot meets its recorded floor can penetrate that floor.
            float remaining = System.Math.Max(0, travel - distance);
            if (standing && float.IsFinite(normalDot) &&
                remaining * System.Math.Max(0, -normalDot) <= ContactSkin) return Hit.StandingGround;
            return Hit.Obstacle;
        }
    }
}

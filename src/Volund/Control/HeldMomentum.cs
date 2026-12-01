using System.Numerics;

namespace Volund.Control
{
    // One first-tick snapshot per uninterrupted hold. Position is in world metres.
    internal struct HeldMomentum
    {
        private const float PushSpeed = .10f;
        private const float MaxTravel = .01f;
        internal bool Active { get; private set; }
        private Vector3 origin, incoming;

        internal static bool CanObserveLanding(bool hook, bool contactFlag, bool contactNormal) =>
            hook && contactFlag && contactNormal;

        internal static bool CanHold(bool landingAvailable, bool displaced) => landingAvailable && !displaced;

        internal void Begin(Vector3 position, Vector3 velocity)
        {
            if (Active) return;
            origin = position;
            incoming = velocity;
            Active = true;
        }

        // UpdateGroundContact raises its landing event for a drop over 0.8 m, before it
        // resets the fall peak. A wall brush or another resting solve consumes no fall.
        internal void GroundContact(bool hasGround, float fallDistance, Vector3 normal)
        {
            if (!Active || !hasGround || !(fallDistance > .8f)) return;
            float lengthSquared = normal.LengthSquared();
            if (!(lengthSquared > 0) || !float.IsFinite(lengthSquared)) { incoming = default; return; }
            float into = Vector3.Dot(incoming, normal);
            if (into < 0) incoming -= normal * (into / lengthSquared);
        }

        // Ignore small resting-solver corrections. Slow movement still breaks the hold
        // once its total travel from the first solve exceeds one centimetre.
        internal Vector3 Resume(Vector3 position, Vector3 solved, out bool displaced)
        {
            displaced = Active && (solved.LengthSquared() > PushSpeed * PushSpeed ||
                Vector3.DistanceSquared(origin, position) > MaxTravel * MaxTravel);
            if (!Active) return solved;
            return displaced ? incoming + solved : incoming;
        }
    }
}

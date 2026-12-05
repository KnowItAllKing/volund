using System.Numerics;

namespace Volund.Control
{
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

        internal void GroundContact(bool hasGround, float fallDistance, Vector3 normal)
        {
            if (!Active || !hasGround || !(fallDistance > .8f)) return;
            float lengthSquared = normal.LengthSquared();
            if (!(lengthSquared > 0) || !float.IsFinite(lengthSquared)) { incoming = default; return; }
            float into = Vector3.Dot(incoming, normal);
            if (into < 0) incoming -= normal * (into / lengthSquared);
        }

        internal Vector3 Resume(Vector3 position, Vector3 solved, out bool displaced)
        {
            displaced = Active && (solved.LengthSquared() > PushSpeed * PushSpeed ||
                Vector3.DistanceSquared(origin, position) > MaxTravel * MaxTravel);
            if (!Active) return solved;
            return displaced ? incoming + solved : incoming;
        }
    }
}

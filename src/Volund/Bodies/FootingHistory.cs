using System.Numerics;

namespace Volund.Bodies
{
    // A completed step can land a few millimetres off its swept endpoint. Keep the
    // original world centres: a recovered measurement must never advance the anchor.
    internal sealed class FootingHistory<T> where T : struct
    {
        internal struct Proof
        {
            internal Vector3 Center, Heading, Extents;
            internal float Reach, Width, Skin;
            internal T Contacts;

            internal bool Near(Vector3 center, Vector3 extents, float reach, float width, float skin) =>
                skin > 0 && Skin == skin && Reach == reach && Width == width &&
                Vector3.Distance(Center, center) + Vector3.Distance(Extents, extents) <= skin;

            internal bool Faces(Vector3 heading) =>
                Skin > 0 && Vector3.DistanceSquared(Heading, heading) * Width * Width * .25f <= Skin * Skin;
        }

        private Proof actual, proposed;

        internal void Save(bool atRest, Proof proof)
        {
            if (atRest) { actual = proof; proposed = default; }
            else proposed = proof;
        }

        internal bool TryAt(Vector3 center, Vector3 heading, Vector3 extents, float reach, float width, float skin, out Proof proof)
        {
            if (!actual.Near(center, extents, reach, width, skin)) actual = default;
            if (!proposed.Near(center, extents, reach, width, skin)) proposed = default;
            proof = actual.Faces(heading) ? actual : proposed;
            return proof.Faces(heading);
        }

        internal void ForgetProposal() => proposed = default;
    }
}

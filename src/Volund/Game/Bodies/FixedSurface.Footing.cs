using UnityEngine;
using Volund.Bodies;
using Volund.Contracts;
using N = System.Numerics.Vector3;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Game
{
    public sealed partial class FixedSurface
    {
        public sealed partial class Footprint
        {
            private readonly struct Witness
            {
                internal readonly RaycastHit Hit;
                private readonly Collider collider;
                private readonly Matrix4x4 transform;

                internal Witness(RaycastHit hit)
                {
                    Hit = hit;
                    collider = hit.collider;
                    transform = collider.transform.localToWorldMatrix;
                }

                internal bool StillThere(Player player, Vector3 from, Vector3 axis, float reach) =>
                    collider && collider.enabled && collider.gameObject.activeInHierarchy && !collider.attachedRigidbody &&
                    transform.Equals(collider.transform.localToWorldMatrix) &&
                    First(player, from, -axis, reach, out var hit, out _, Solids.Get()) &&
                    hit.collider == collider && hit.point == Hit.point && hit.normal == Hit.normal;
            }

            private struct Contacts
            {
                internal Witness Middle, Left, Right;
                internal Vector3 Axis, Across;
                internal bool Unchanged(Player player, Vector3 center, float reach) =>
                    Middle.StillThere(player, center, Axis, reach) &&
                    Left.StillThere(player, center + Across, Axis, reach) &&
                    Right.StillThere(player, center - Across, Axis, reach);
            }

            private readonly FootingHistory<Contacts> footing = new();
            private Matrix4x4 supportTransform;
            private static bool StillFixed(FixedSurface support, Matrix4x4 whenMeasured) =>
                support._surface && whenMeasured.Equals(support._surface.transform.localToWorldMatrix) && support.TryError(out _);

            private SurfaceResult AtFooting(Bounds bounds, FootingHistory<Contacts>.Proof proof,
                out N feet, out N normal, out float separation)
            {
                var contacts = proof.Contacts;
                var hit = contacts.Middle.Hit;
                float h = bounds.extents.y, r = Mathf.Max(bounds.extents.x, bounds.extents.z);
                var axis = Vector3.up * (h - r);
                var reason = Clearance(bounds.center - axis, bounds.center + axis, r - proof.Skin, default, R.UprightBlocked);
                var sole = hit.point + hit.normal * (r + proof.Skin);
                if (reason == R.None)
                    reason = Clearance(sole, sole + hit.normal * (2 * (h - r)), r - proof.Skin, default, R.DisplayBlocked);
                feet = normal = default;
                separation = 0;
                if (reason != R.None) return RefuseSample(reason, SurfaceResult.Obstructed);
                if (!CheckHere(hit, bounds.center, contacts.Axis, proof.Skin)) return RefuseSample(R.NotFixed);
                sampled = hit;
                feet = ToN(hit.point);
                normal = ToN(hit.normal);
                // A retained pose holds still. Every requested displacement, including a step
                // back from the edge, still goes through the ordinary support and clearance sweeps.
                footing.Save(true, proof);
                LastRefusal = R.None;
                return SurfaceResult.Clear;
            }

            private bool CheckHere(RaycastHit hit, Vector3 center, Vector3 axis, float skin)
            {
                if (hit.collider != _patch._surface)
                {
                    if (FixedRejection(hit, out var view, out var id, out var group) != null) return false;
                    _patch = new FixedSurface(_patch._body, hit, view, id, group, default, skin, _patch._alignment);
                    supportTransform = hit.collider.transform.localToWorldMatrix;
                }
                checkedHere = true;
                checkedCenter = center;
                checkedFoot = hit.point;
                checkedNormal = hit.normal;
                checkedAxis = axis;
                return true;
            }
        }
    }
}

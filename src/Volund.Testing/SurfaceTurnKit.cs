using System;
using System.Numerics;
using Volund.Bodies;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Testing
{
    /// <summary>Contacts encountered by a scripted turn sweep.</summary>
    [Flags]
    public enum TurnContactsKit
    {
        /// <summary>The sweep found no contact.</summary>
        Clear = 0,
        /// <summary>The sweep hit the selected support.</summary>
        Support = 1,
        /// <summary>The sweep hit geometry outside the selected support.</summary>
        Other = 2,
        /// <summary>The query filled its result buffer.</summary>
        FullBuffer = 4,
    }

    public sealed partial class SurfaceFootprintKit
    {
        /// <summary>Contacts along a capsule moving by the supplied displacement, including both endpoints.</summary>
        public Func<Vector3, Vector3, Vector3, float, TurnContactsKit> TurnContacts;

        private struct TurnProbeKit : ITurnProbe
        {
            internal SurfaceFootprintKit Body;
            public R Probe(Vector3 sole, Vector3 head, Vector3 travel, float radius, TurnPass pass)
            {
                var hits = Body.TurnContacts(sole, head, travel, radius);
                if ((hits & TurnContactsKit.FullBuffer) != 0) return R.QueryBufferFull;
                if (pass == TurnPass.OtherRoots) hits &= ~TurnContactsKit.Support;
                return hits == TurnContactsKit.Clear ? R.None : R.TurnBlocked;
            }
        }

        /// <summary>Sweep the display between two measured feet and outward unit normals in world space.</summary>
        public R CheckDisplayTurn(Vector3 from, Vector3 first, Vector3 to, Vector3 last, float skin)
        {
            var radius = Math.Max(CapsuleExtents.X, CapsuleExtents.Z);
            float sole = radius + skin, head = 2 * CapsuleExtents.Y - radius + skin;
            float angle = MathF.Acos(Math.Clamp(Vector3.Dot(first, last), -1, 1));
            int count = SurfaceFit.TurnSegments(angle, head, skin);
            if (count == 0) return R.TurnBudget;
            var probe = new TurnProbeKit { Body = this };
            var foot = from;
            var axis = first;
            var toward = last - Vector3.Dot(last, first) * first;
            if (toward != default) toward = Vector3.Normalize(toward);
            for (int i = 1; i <= count; i++)
            {
                float t = (float)i / count;
                var next = Vector3.Lerp(from, to, t);
                var nextAxis = i == count ? last : MathF.Cos(t * angle) * first + MathF.Sin(t * angle) * toward;
                float padded = radius - skin + head * angle / count;
                var hits = TurnContacts(foot + axis * sole, foot + axis * head, next - foot, padded);
                if ((hits & TurnContactsKit.FullBuffer) != 0) return R.QueryBufferFull;
                if (hits != TurnContactsKit.Clear)
                {
                    // Exercise the game query's least favourable ordering: the first contact
                    // is the support even when another collider is also in the padded volume.
                    if ((hits & TurnContactsKit.Support) == 0 || padded <= radius - skin) return R.TurnBlocked;
                    var result = SupportTurn.Check(ref probe, foot, next, axis, nextAxis, sole, head,
                        radius - skin, padded, angle / count);
                    if (result != R.None) return result;
                }
                foot = next;
                axis = nextAxis;
            }
            return R.None;
        }
    }
}

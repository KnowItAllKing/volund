using UnityEngine;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Game
{
    public sealed partial class FixedSurface
    {
        /// <summary>The collider and world-space capsule segment that refused a read-only survey turn.
        /// Sole and Head are the initial capsule endpoints. Travel translates both by the same displacement.
        /// EndAxis is the orientation at the next subdivision. All lengths are in metres.</summary>
        public sealed class SurveyTurnHit
        {
            /// <summary>Collider that blocked the turn sweep.</summary>
            public readonly Collider Blocker;
            /// <summary>Selected supporting collider.</summary>
            public readonly Collider Support;
            /// <summary>World-space lower end of the swept capsule axis.</summary>
            public readonly Vector3 Sole;
            /// <summary>World-space upper end of the swept capsule axis.</summary>
            public readonly Vector3 Head;
            /// <summary>Displacement tested on the blocked segment in metres.</summary>
            public readonly Vector3 Travel;
            /// <summary>Capsule axis at the end of the segment.</summary>
            public readonly Vector3 EndAxis;
            /// <summary>Segment on which the turn was blocked.</summary>
            public readonly int Segment;
            /// <summary>Total segment count for the planned turn.</summary>
            public readonly int Segments;
            /// <summary>Physics layers included in the sweep.</summary>
            public readonly int LayerMask;
            /// <summary>Original capsule sweep radius in metres.</summary>
            public readonly float BaseRadius;
            /// <summary>Radius used for the deciding sweep in metres.</summary>
            public readonly float SweptRadius;
            /// <summary>NaN when an overlap test found the blocker: at the translated endpoint, or at the start of a fitted
            /// retry, which then reports zero Travel. Otherwise the native cast hit distance.</summary>
            public readonly float Distance;
            /// <summary>The sweep which made the final decision on this segment.</summary>
            public readonly string Pass;

            internal SurveyTurnHit(Collider blocker, Collider support, int segment, int segments, int mask,
                Vector3 sole, Vector3 head, Vector3 travel, Vector3 endAxis, float baseRadius, float sweptRadius, float distance)
                : this(blocker, support, segment, segments, mask, sole, head, travel, endAxis, baseRadius, sweptRadius,
                    distance, Bodies.TurnPass.Original) { }

            internal SurveyTurnHit(Collider blocker, Collider support, int segment, int segments, int mask,
                Vector3 sole, Vector3 head, Vector3 travel, Vector3 endAxis, float baseRadius, float sweptRadius, float distance,
                Bodies.TurnPass pass)
            {
                Blocker = blocker;
                Support = support;
                Segment = segment;
                Segments = segments;
                LayerMask = mask;
                Sole = sole;
                Head = head;
                Travel = travel;
                EndAxis = endAxis;
                BaseRadius = baseRadius;
                SweptRadius = sweptRadius;
                Distance = distance;
                Pass = pass.ToString();
            }
        }

        public sealed partial class Footprint
        {
            private bool traceSurveyTurns;
            private SurveyTurnHit turnHit;

            /// <summary>Enable hit capture for subsequent samples on this read-only survey.
            /// Live footprints do not collect turn diagnostics.</summary>
            public void TraceSurveyTurns() => traceSurveyTurns = surveyCenter.HasValue;

            /// <summary>The first refused segment (one-based) and the collider that returned TurnBlocked
            /// for the most recent sample. Null for other outcomes or when tracing was disabled.</summary>
            public SurveyTurnHit LastSurveyTurn => LastRefusal == R.TurnBlocked ? turnHit : null;
        }
    }
}

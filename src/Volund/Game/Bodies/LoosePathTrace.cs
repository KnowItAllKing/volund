using System.Collections.Generic;
using UnityEngine;
using Volund.Bodies;
using N = System.Numerics.Vector3;

namespace Volund.Game
{
    public static partial class LooseBodies
    {
        /// <summary>Collect the next path decision's observations on this measured body for a diagnostic report.</summary>
        public static void BeginPathTrace(IBodyPath path)
        {
            if (path is Loose loose) loose.BeginTrace();
        }

        /// <summary>Read the observations already made by the path queries. Performs no physics queries.</summary>
        public static string DescribePath(IBodyPath path, BodyObstacle obstacle) =>
            path is Loose loose ? loose.Describe(obstacle) : "path unavailable";

        private sealed partial class Loose
        {
            private struct Observation
            {
                internal string Query;
                internal Component Object;
                internal float Distance;
            }

            private Dictionary<BodyObstacle, Observation> _trace;
            internal void BeginTrace()
            {
                _trace ??= new Dictionary<BodyObstacle, Observation>();
                _trace.Clear();
            }

            private void Trace(BodyObstacle kind, string query, Component obj, float distance)
            {
                if (_trace != null && !_trace.ContainsKey(kind))
                    _trace.Add(kind, new Observation { Query = query, Object = obj, Distance = distance });
            }

            private float TraceDistance(N p) => Vector3.Distance(Unity(p), _bounds.center);

            internal string Describe(BodyObstacle obstacle)
            {
                if (_trace == null || !_trace.TryGetValue(obstacle, out var hit))
                    return $"no collider recorded; support={(_support ? _support.name : "none")}";
                var obj = hit.Object;
                if (obj == null) return $"query={hit.Query} collider=none layer=none prefabRoot=none distance={hit.Distance:F3}m";
                var view = obj.GetComponentInParent<ZNetView>();
                var root = view == null ? obj.transform.root : view.transform;
                var collider = obj is Collider ? obj.name : "none";
                return $"query={hit.Query} collider={collider} layer={LayerMask.LayerToName(obj.gameObject.layer)} " +
                    $"prefabRoot={root.name} distance={hit.Distance:F3}m support={(_support ? _support.name : "none")}";
            }
        }
    }
}

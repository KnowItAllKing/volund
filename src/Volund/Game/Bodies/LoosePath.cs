using System.Collections.Generic;
using UnityEngine;
using Volund.Bodies;
using N = System.Numerics.Vector3;
using B = Volund.Game.LooseBindings;

namespace Volund.Game
{
    public static partial class LooseBodies
    {
        private sealed partial class Loose
        {
            public float ShapeSweep(N direction, float distance)
            {
                ++_sweeps;
                var axis = Unity(direction);
                if (!B.Sweep.Call(_body, axis, out var hit, distance, QueryTriggerInteraction.Ignore)) return distance;
                if (hit.collider.GetComponentInParent<Character>() == null && Vector3.Dot(hit.normal, axis) < -.001f)
                {
                    Trace(BodyObstacle.Solid, "rigidbody sweep", hit.collider, hit.distance);
                    ++ShapeStops;
                    return Mathf.Max(0, hit.distance - .015f);
                }
                // A character or a tangent floor can hide a second solid from the nearest-hit sweep.
                // The enclosing box is conservative. Characters remain available for vanilla collision callbacks.
                int count = B.BoxSweep.Call(_bounds.center, _bounds.extents, axis, _hits, Quaternion.identity,
                    distance, Physics.DefaultRaycastLayers & ~Characters, QueryTriggerInteraction.Ignore);
                if (count == _hits.Length)
                {
                    Trace(BodyObstacle.Solid, "box sweep buffer full", null, 0);
                    return 0;
                }
                float clear = distance;
                RaycastHit nearest = default;
                for (int i = 0; i < count; ++i)
                {
                    var next = _hits[i];
                    if (next.collider.attachedRigidbody == _body || next.collider.GetComponentInParent<Character>() != null ||
                        (next.collider == _support && Vector3.Dot(_supportNormal, axis) >= -.001f)) continue;
                    var nextClear = Mathf.Min(clear, Mathf.Max(0, next.distance - .015f));
                    if (nextClear < clear) nearest = next;
                    clear = nextClear;
                }
                if (clear < distance)
                {
                    Trace(BodyObstacle.Solid, "box sweep", nearest.collider, nearest.distance);
                    ++ShapeStops;
                }
                return clear;
            }

            private static readonly int Characters = LayerMask.GetMask("character", "character_net", "character_ghost", "character_noenv", "hitbox");
            private readonly RaycastHit[] _hits = new RaycastHit[32];
            private Bounds _bounds;
            private Vector3 _supportPoint, _supportNormal;

            public bool PlayerBelow(N p, float radius)
            {
                var at = Unity(p);
                // Test every loaded player directly. An obstructing boat or a full physics buffer cannot hide one.
                foreach (var player in B.Players.Call())
                {
                    if (player == null) continue;
                    var capsule = BodyWorld.Capsule.Call(player);
                    if (capsule == null || !capsule.enabled) continue;
                    var bounds = capsule.bounds;
                    var point = at;
                    point.y = Mathf.Clamp(point.y, bounds.min.y, bounds.max.y);
                    if (bounds.min.y <= at.y && (bounds.ClosestPoint(point) - point).sqrMagnitude <= radius * radius) return true;
                }
                return false;
            }

            private static readonly int Terrain = LayerMask.GetMask("terrain");
            private static readonly int Static = LayerMask.GetMask("static_solid", "Default", "Default_small", "piece", "blocker");
            private int _supportLayers = Static | Terrain;
            private static readonly int Water = LayerMask.GetMask("WaterVolume");
            private static readonly int CorridorMask = Static | Water | Characters | LayerMask.GetMask("vehicle", "piece_nonsolid");
            private struct Candidate
            {
                public Bounds Bounds;
                public Player Player;
                public long PlayerId;
                public bool HasDeparture;
                public N PlayerPosition, ClosestAtLaunch, ClosestNow, ClosestOnColumn;
                public BodyObstacle Kind;
                public bool Water, Static;
                public WaterVolume WaterVolume;
                public LiquidSurface LiquidSurface;
            }
            private readonly Dictionary<Collider, Candidate> _classification = new Dictionary<Collider, Candidate>();
            private readonly Candidate[] _details = new Candidate[128];
            private bool _hasStatic;
            private readonly Collider[] _candidates = new Collider[128];
            private readonly List<(PrivateArea ward, Vector3 center, float radius)> _knownWards = new();
            private Vector3 _wardCenter;
            private float _wardReach;
            private readonly List<PrivateArea> _wards = new List<PrivateArea>();
            private MeshCollider _terrain;
            private Heightmap _map;
            private int _mapWidth;
            private float _mapScale;
            private int _count;
            private bool _prepared, _capturedSupport;
            private Bounds _region;
            private Collider _support;
            private float _readyUntil;
            private bool _singleZone, _singleReady;
            public void Prepare(N start, N end, float margin, float depth)
            {
                var a = Unity(start);
                var b = Unity(end);
                _region = new Bounds(a, Vector3.zero);
                _region.Encapsulate(b);
                _region.Encapsulate(a + Vector3.down * depth);
                _region.Encapsulate(b + Vector3.down * depth);
                _region.Expand(2 * margin);
                ++_overlaps;
                _count = B.Nearby.Call(a - Vector3.up * (depth / 2), b - Vector3.up * (depth / 2),
                    margin + depth / 2, _candidates, CorridorMask | (_supportLayers & ~Terrain), QueryTriggerInteraction.Collide);
                _hasStatic = false;
                for (int i = 0; i < _count; ++i)
                {
                    var c = _candidates[i];
                    if (!_classification.TryGetValue(c, out var info))
                    {
                        info.Player = c.GetComponentInParent<Player>();
                        info.Water = ((1 << c.gameObject.layer) & Water) != 0;
                        if (info.Water)
                        {
                            info.WaterVolume = c.GetComponent<WaterVolume>();
                            info.LiquidSurface = c.GetComponent<LiquidSurface>();
                        }
                        info.Static = !c.isTrigger && c.attachedRigidbody == null &&
                            ((1 << c.gameObject.layer) & _supportLayers & ~(Water | Characters | Terrain)) != 0;
                        info.Kind = info.Player != null ? (c.isTrigger ? BodyObstacle.None : BodyObstacle.Player) :
                            c.GetComponentInParent<Ship>() != null ? BodyObstacle.Boat :
                            c.GetComponentInParent<Piece>() != null ? BodyObstacle.Structure :
                            info.Static ? BodyObstacle.Solid : BodyObstacle.None;
                        _classification[c] = info;
                    }
                    if (info.Kind == BodyObstacle.Player && info.PlayerId == 0)
                    {
                        info.PlayerId = BodyWorld.CharacterIdentity(BodyWorld.Id(info.Player));
                        _classification[c] = info;
                    }
                    info.Bounds = c.bounds;
                    _details[i] = info;
                    _hasStatic |= info.Static;
                }
                var middle = (a + b) * .5f;
                float reach = margin + Vector3.Distance(a, b) * .5f;
                var wards = B.Wards.Get();
                bool rebuild = wards.Count != _knownWards.Count || Vector3.Distance(middle, _wardCenter) + reach > _wardReach;
                for (int i = 0; !rebuild && i < wards.Count; ++i)
                    rebuild = wards[i] == null || _knownWards[i].ward != wards[i] || _knownWards[i].center != wards[i].transform.position ||
                        _knownWards[i].radius != B.WardRadius.Get(wards[i]);
                if (rebuild)
                {
                    _knownWards.Clear();
                    _wards.Clear();
                    _wardCenter = middle;
                    _wardReach = reach + 8;
                    foreach (var w in wards)
                    {
                        _knownWards.Add((w, w == null ? default : w.transform.position, w == null ? 0 : B.WardRadius.Get(w)));
                        if (w != null && B.Inside.Call(w, middle, _wardReach)) _wards.Add(w);
                    }
                }
                var min = _region.min;
                _singleZone = EqualityComparer<Vector2s>.Default.Equals(B.Zone.Call(min), B.Zone.Call(_region.max));
                _singleReady = _singleZone && ZoneReady(min);
                _prepared = true;
            }

            public bool Warded(N p, float margin)
            {
                var delta = Unity(p) - _wardCenter;
                delta.y = 0;
                bool cached = _prepared && delta.magnitude + margin <= _wardReach;
                foreach (var w in cached ? _wards : B.Wards.Get())
                    if (w != null && B.Enabled.Call(w) && B.Inside.Call(w, Unity(p), margin))
                    {
                        if (_trace != null) Trace(BodyObstacle.Ward, "ward radius", w, TraceDistance(p));
                        return true;
                    }
                return false;
            }
            public bool Loaded(N p, float margin)
            {
                var at = Unity(p);
                if (_singleZone && _prepared && _region.Contains(at + new Vector3(margin, 0, margin)) &&
                    _region.Contains(at - new Vector3(margin, 0, margin)))
                {
                    if (!_singleReady && _trace != null) Trace(BodyObstacle.Zone, "zone readiness", null, TraceDistance(p));
                    return _singleReady;
                }
                for (int x = -1; x <= 1; x += 2)
                    for (int z = -1; z <= 1; z += 2)
                        if (!ZoneReady(at + new Vector3(x * margin, 0, z * margin)))
                        {
                            if (_trace != null) Trace(BodyObstacle.Zone, "zone footprint", null, TraceDistance(p));
                            return false;
                        }
                return true;
            }

            private bool ZoneReady(Vector3 at)
            {
                var zones = B.Zones.Get();
                if (zones == null || !B.Loaded.Call(zones, at)) return false;
                var zone = B.Zone.Call(at);
                if (!_ready.TryGetValue(zone, out var ready))
                    _ready[zone] = ready = B.Ready.Call(BodyWorld.Scene.Get(), at);
                return ready;
            }

            private bool Surface(N p, float depth, out RaycastHit hit)
            {
                ++_rays;
                int count = B.Ground.Call(Unity(p) + Vector3.up * .04f, Vector3.down, _hits, depth + .04f,
                    _supportLayers & ~(Water | Characters), QueryTriggerInteraction.Ignore);
                hit = default;
                if (count == _hits.Length) return false;
                float nearest = float.PositiveInfinity;
                for (int i = 0; i < count; ++i)
                {
                    var next = _hits[i];
                    if (next.rigidbody != null || next.normal.y <= .05f || next.distance >= nearest ||
                        next.collider.GetComponentInParent<Ship>() != null) continue;
                    nearest = next.distance;
                    hit = next;
                }
                return count > 0 && hit.collider != null;
            }

            private bool HasStaticAt(N point, float depth)
            {
                if (!_hasStatic) return false;
                for (int i = 0; i < _count; ++i)
                {
                    var info = _details[i];
                    if (!info.Static) continue;
                    var min = info.Bounds.min;
                    var max = info.Bounds.max;
                    if (point.X >= min.x && point.X <= max.x && point.Z >= min.z && point.Z <= max.z &&
                        point.Y + .04f >= min.y && point.Y - depth <= max.y) return true;
                }
                return false;
            }

            public bool DrySupport(N p, float depth, out float height)
            {
                // On bare terrain we already know which collision mesh is under the corridor.
                // Use its live vertex heights and the same two triangles as Heightmap.RebuildCollisionMesh.
                if (_prepared && _count < _candidates.Length && !HasStaticAt(p, depth) && _map != null && _terrain != null &&
                    _terrain.enabled && _terrain.gameObject.activeInHierarchy && _terrain.sharedMesh != null)
                {
                    var local = Unity(p) - _terrain.transform.position;
                    float x = local.x / _mapScale + _mapWidth * .5f, z = local.z / _mapScale + _mapWidth * .5f;
                    int ix = Mathf.FloorToInt(x), iz = Mathf.FloorToInt(z);
                    if (ix >= 0 && iz >= 0 && ix < _mapWidth && iz < _mapWidth)
                    {
                        x -= ix;
                        z -= iz;
                        float east = B.Vertex.Call(_map, ix + 1, iz), north = B.Vertex.Call(_map, ix, iz + 1);
                        float h = x + z <= 1 ?
                            (1 - x - z) * B.Vertex.Call(_map, ix, iz) + x * east + z * north :
                            (x + z - 1) * B.Vertex.Call(_map, ix + 1, iz + 1) + (1 - z) * east + (1 - x) * north;
                        height = h + _terrain.transform.position.y;
                        bool reachable = height <= p.Y + .04f && height >= p.Y - depth;
                        if (!reachable && _trace != null) Trace(BodyObstacle.Drop, "terrain height", _terrain, TraceDistance(p));
                        return reachable;
                    }
                }
                if (!Surface(p, depth, out var hit))
                {
                    if (_trace != null) Trace(BodyObstacle.Drop, "support ray missed", null, TraceDistance(p));
                    height = 0;
                    return false;
                }
                height = hit.point.y;
                if (hit.collider is MeshCollider mesh && (Terrain & (1 << mesh.gameObject.layer)) != 0 && mesh != _terrain)
                {
                    _terrain = mesh;
                    _map = mesh.GetComponent<Heightmap>();
                    if (_map != null && mesh.transform.rotation == Quaternion.identity && mesh.transform.lossyScale == Vector3.one)
                    {
                        _mapWidth = B.Width.Get(_map);
                        _mapScale = B.Scale.Get(_map);
                    }
                    else _map = null;
                }
                return true;
            }

            public bool TryLandingFloor(N start, N end, float radius, float depth, out float floor)
            {
                floor = 0;
                if (!_prepared || _count == _candidates.Length || _map == null || _terrain == null ||
                    !_terrain.enabled || !_terrain.gameObject.activeInHierarchy || _terrain.sharedMesh == null || !(_mapScale > 0)) return false;
                var strip = new Bounds(Unity(start), Vector3.zero);
                strip.Encapsulate(Unity(end));
                strip.Expand(new Vector3(2 * radius, 0, 2 * radius));
                var mapOrigin = _terrain.transform.position;
                var lo = (strip.min - mapOrigin) / _mapScale;
                var hi = (strip.max - mapOrigin) / _mapScale;
                float offset = _mapWidth * .5f;
                int x0 = Mathf.FloorToInt(lo.x + offset), x1 = Mathf.CeilToInt(hi.x + offset);
                int z0 = Mathf.FloorToInt(lo.z + offset), z1 = Mathf.CeilToInt(hi.z + offset);
                if (x0 < 0 || z0 < 0 || x1 > _mapWidth || z1 > _mapWidth || (x1 - x0 + 1) * (z1 - z0 + 1) > 128)
                    return false;
                // Every point of a terrain triangle lies between its three vertex heights.
                float low = float.PositiveInfinity, high = float.NegativeInfinity;
                for (int z = z0; z <= z1; ++z)
                    for (int x = x0; x <= x1; ++x)
                    {
                        float h = B.Vertex.Call(_map, x, z) + mapOrigin.y;
                        low = Mathf.Min(low, h);
                        high = Mathf.Max(high, h);
                    }
                if (!(low >= strip.max.y - depth && high <= strip.min.y + .04f && high - low <= .5f * _mapScale)) return false;
                strip.Encapsulate(new Vector3(strip.center.x, low, strip.center.z));
                for (int i = 0; i < _count; ++i)
                {
                    var info = _details[i];
                    if ((info.Static || info.Water) && info.Bounds.Intersects(strip)) return false;
                }
                floor = low;
                return true;
            }

            public float LiquidLevel(N p)
            {
                var at = Unity(p);
                if (_prepared && _count < _candidates.Length && _region.Contains(at))
                {
                    float level = -10000;
                    for (int i = 0; i < _count; ++i)
                    {
                        var info = _details[i];
                        if (!info.Water || !info.Bounds.Contains(at)) continue;
                        float previous = level;
                        if (info.WaterVolume != null) level = Mathf.Max(level, B.WaterSurface.Call(info.WaterVolume, at, 1));
                        else if (info.LiquidSurface != null) level = Mathf.Max(level, B.LiquidSurface.Call(info.LiquidSurface, at));
                        if (level > previous && _trace != null) Trace(BodyObstacle.Water, "liquid volume", _candidates[i], TraceDistance(p));
                    }
                    return level;
                }
                float sampled = B.Liquid.Call(at, 1f, LiquidType.All);
                if (_trace != null) Trace(BodyObstacle.Water, "liquid level", null, TraceDistance(p));
                return sampled;
            }

            public bool ClearOfPlayersBoatsAndStructures(N p, N landing, float footprint, float clearance) =>
                Clearance(p, landing, footprint, clearance, default, false) == BodyObstacle.None;

            public BodyObstacle Clearance(N p, N landing, float footprint, float clearance, BodyDeparture departure) =>
                Clearance(p, landing, footprint, clearance, departure, true);

            private BodyObstacle Clearance(N p, N landing, float footprint, float clearance, BodyDeparture departure, bool includeSolids)
            {
                float radius = footprint + clearance;
                if (!_prepared || !_region.Contains(Unity(p)) || !_region.Contains(Unity(landing)))
                    Prepare(p, landing, radius, 0);
                if (_count == _candidates.Length)
                {
                    if (_trace != null) Trace(BodyObstacle.Solid, "clearance buffer full", null, TraceDistance(p));
                    return BodyObstacle.Solid;
                }
                if (_support != null && p == Value(_bounds.center) &&
                    _support.bounds.SqrDistance(_bounds.center) > radius * radius) _support = null;
                var column = new Bounds(Unity(p), Vector3.zero);
                column.Encapsulate(Unity(landing));
                var solids = column;
                solids.Expand(2 * footprint);
                column.Expand(2 * radius);
                BodyObstacle result = BodyObstacle.None;
                for (int i = 0; i < _count; ++i)
                {
                    var c = _candidates[i];
                    var info = _details[i];
                    if (info.Kind == BodyObstacle.None || !info.Bounds.Intersects(column)) continue;
                    if (c == _support && Vector3.Dot(Unity(p) - _supportPoint, _supportNormal) >= -.005f) continue;
                    var player = info.Player;
                    if (info.Kind == BodyObstacle.Player)
                    {
                        if (departure.Player != 0)
                        {
                            if (!info.HasDeparture)
                            {
                                info.ClosestNow = Value(BodyWorld.Closest.Call(c, Unity(departure.Current)));
                                info.ClosestOnColumn = Value(info.Bounds.ClosestPoint(Unity(departure.Current)));
                                info.ClosestOnColumn.Y = departure.Current.Y;
                                if (departure.Player == info.PlayerId)
                                {
                                    info.PlayerPosition = Value(player.transform.position);
                                    var launch = departure.Origin + info.PlayerPosition - departure.PlayerPosition;
                                    info.ClosestAtLaunch = Value(BodyWorld.Closest.Call(c, Unity(launch)));
                                }
                                info.HasDeparture = true;
                                _details[i] = info;
                            }
                            if (departure.ClearsPlayer(info.ClosestNow, p, landing) ||
                                departure.ClearsPlayer(info.ClosestOnColumn, p, landing) ||
                                departure.Allows(info.PlayerId, info.PlayerPosition, info.ClosestAtLaunch, info.ClosestNow,
                                    landing, radius, info.ClosestOnColumn, footprint)) continue;
                        }
                        if (_trace != null && !_trace.ContainsKey(BodyObstacle.Player))
                            Trace(BodyObstacle.Player, $"player clearance (caster={departure.Player}, player={info.PlayerId}, " +
                                $"current={departure.Current}, closest={info.ClosestNow}, landing={landing}, direction={departure.Direction})",
                                c, TraceDistance(p));
                        return BodyObstacle.Player;
                    }
                    if (info.Kind == BodyObstacle.Boat)
                    {
                        if (_trace != null) Trace(BodyObstacle.Boat, "boat clearance", c, TraceDistance(p));
                        return BodyObstacle.Boat;
                    }
                    if (info.Kind == BodyObstacle.Structure)
                    {
                        if (_trace != null) Trace(BodyObstacle.Structure, "structure clearance", c, TraceDistance(p));
                        result = BodyObstacle.Structure;
                    }
                    if (includeSolids && info.Kind == BodyObstacle.Solid && info.Bounds.Intersects(solids) && result == BodyObstacle.None)
                    {
                        if (_trace != null) Trace(BodyObstacle.Solid, "solid bounds", c, TraceDistance(p));
                        result = BodyObstacle.Solid;
                    }
                }
                return result;
            }
        }
    }
}

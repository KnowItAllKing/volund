using UnityEngine;
using System.Linq;
using System.Collections.Generic;
using Volund.Bodies;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.BodyDependencies;
using L = Volund.Registry.Dependencies.LooseDependencies;
using N = System.Numerics.Vector3;

namespace Volund.Game
{
    /// <summary>Experimental, read-only contact with terrain, stationary natural objects or fixed location geometry.</summary>
    public sealed partial class FixedSurface : IFixedContact, IFixedGroundContact
    {
        private static readonly EqualityComparer<ZDOID> Ids = EqualityComparer<ZDOID>.Default;
        private static readonly GameMethod<System.Func<Character, Collider>> GroundCollider =
            Bind.Method<System.Func<Character, Collider>>(D.GroundCollider);
        /// <summary>Match the live owner's last locomotion contact to this exact collider.</summary>
        public bool SupportsBody => D.GroundCollider.Resolved != null && _body != null && _body.TryGetComponent<Character>(out var c) &&
            CreatureBodies.Ground.Call(c) && GroundCollider.Call(c) == _surface;

        private static readonly GameField<ZoneSystem, List<ZoneSystem.ZoneVegetation>> Vegetation =
            Bind.Field<ZoneSystem, List<ZoneSystem.ZoneVegetation>>(D.Vegetation);
        private static readonly GameField<ZoneSystem.ZoneVegetation, GameObject> Prefab =
            Bind.Field<ZoneSystem.ZoneVegetation, GameObject>(D.VegetationPrefab);
        private static readonly GameMethod<System.Func<ZNetView, string>> PrefabName = Bind.Method<System.Func<ZNetView, string>>(D.ViewPrefabName);

        private static readonly GameMethod<System.Func<Rigidbody, Vector3, float, QueryTriggerInteraction, RaycastHit[]>> SweepAll =
            Bind.Method<System.Func<Rigidbody, Vector3, float, QueryTriggerInteraction, RaycastHit[]>>(D.ContactSweepAll);
        private static readonly GameMethod<System.Func<Vector3, bool, Location>> LocationAt =
            Bind.Method<System.Func<Vector3, bool, Location>>(D.ContactLocation);

        private static readonly GameMethod<System.Func<ZoneSystem, Vector3, float>> GroundHeight =
            Bind.Method<System.Func<ZoneSystem, Vector3, float>>(D.ContactGroundHeight);
        private static readonly GameField<SnapToGround, float> SnapOffset = Bind.Field<SnapToGround, float>(D.ContactSnapOffset);
        private static readonly GameField<ItemStand, GameObject> StandVisual = Bind.Field<ItemStand, GameObject>(D.StandVisual);
        private static readonly GameField<BossStone, GameObject> StoneEffect = Bind.Field<BossStone, GameObject>(D.StoneEffect);

        /// <summary>Whether the optional contact operations resolved for this kind of body.</summary>
        public static bool AvailableFor(Component subject) => subject != null &&
            (subject is Character ? Api.IsUsable(ServiceNames.Bodies) && D.GroundCollider.Resolved != null :
            subject is ItemDrop && LooseBodies.Available && Registry.Dependencies.MotionDependencies.AngularVelocity.Resolved != null) &&
            D.Vegetation.Resolved != null && D.VegetationPrefab.Resolved != null && D.ViewPrefabName.Resolved != null &&
            L.Ground.Resolved != null && L.BoxSweep.Resolved != null && D.ContactSweepAll.Resolved != null &&
            LocalCharacters != 0 && RemoteCharacters != 0 &&
            L.Zones.Resolved != null && L.Identity.Resolved != null;

        private static bool Natural(ZNetView view)
        {
            if (view.GetComponent<TreeBase>() || view.GetComponent<MineRock>() || view.GetComponent<MineRock5>()) return true;
            var zones = LooseBindings.Zones.Get();
            if (zones == null) return false;
            var name = PrefabName.Call(view);
            foreach (var entry in Vegetation.Get(zones))
                if (entry != null && Prefab.Get(entry) is GameObject prefab && prefab != null && prefab.name == name) return true;
            return false;
        }

        private static readonly int Terrain = LayerMask.GetMask("terrain");
        private static readonly int LocalCharacters = LayerMask.GetMask("character");
        private static readonly int RemoteCharacters = LayerMask.GetMask("character_net");
        private static readonly RaycastHit[] TraceHits = new RaycastHit[32];
        private readonly List<Collider> _sweepParts = new List<Collider>();
        private readonly Rigidbody _body;
        private readonly Collider _surface;
        private readonly Component _supportGroup;
        private readonly float _tolerance, _alignment;
        private readonly ZNetView _view;
        /// <summary>Network identity of the captured support when it has a view.</summary>
        public ZDOID Id { get; }
        /// <summary>Captured world-space contact point in metres.</summary>
        public Vector3 Point { get; private set; }
        /// <summary>Captured outward normal in world space.</summary>
        public Vector3 Normal { get; private set; }
        /// <summary>Contact point in the supporting collider's local coordinates.</summary>
        public Vector3 LocalPoint { get; private set; }
        /// <summary>Contact normal in the supporting collider's local coordinates.</summary>
        public Vector3 LocalNormal { get; private set; }
        /// <summary>Contact point on the controlled body in its local coordinates.</summary>
        public Vector3 BodyPoint { get; }
        private FixedSurface(Rigidbody body, RaycastHit hit, ZNetView view, ZDOID id, Component group, Vector3 bodyPoint,
            float tolerance, float alignment)
        {
            _body = body;

            _surface = hit.collider;
            _view = view;
            _supportGroup = group;
            Id = id;
            Point = hit.point;
            Normal = hit.normal;
            LocalPoint = _surface.transform.InverseTransformPoint(Point);
            LocalNormal = _surface.transform.InverseTransformDirection(Normal);
            BodyPoint = bodyPoint;
            _tolerance = tolerance;
            _alignment = alignment;
        }

        // ZoneSystem spawns network children separately and disables the corresponding templates
        // in the proxy copy. Room geometry stays parented to its dungeon generator.
        private static Component Layout(Collider c, ZNetView view)
        {
            var location = c.GetComponentInParent<Location>();
            if (location && location.GetComponentInParent<LocationProxy>()) return location;
            var room = c.GetComponentInParent<Room>();
            if (room && room.GetComponentInParent<DungeonGenerator>() is DungeonGenerator dungeon) return dungeon;
            if (!view || D.ContactLocation.Resolved == null) return null;
            location = LocationAt.Call(view.transform.position, true);
            if (!location || !location.GetComponentInParent<LocationProxy>()) return null;
            var prefab = PrefabName.Call(view);
            foreach (var slot in location.GetComponentsInChildren<ZNetView>(true))
            {
                if (slot.gameObject.activeSelf || PrefabName.Call(slot) != prefab ||
                    Quaternion.Angle(slot.transform.rotation, view.transform.rotation) > .5f) continue;
                var target = slot.transform.position;
                if (Vector3.Distance(target, view.transform.position) <= .03f) return location;
                if (D.ContactGroundHeight.Resolved == null || D.ContactSnapOffset.Resolved == null ||
                    !slot.TryGetComponent<SnapToGround>(out var snap)) continue;
                target.y = GroundHeight.Call(LooseBindings.Zones.Get(), target) + SnapOffset.Get(snap);
                if (Vector3.Distance(target, view.transform.position) <= .03f) return location;
            }
            return null;
        }

        // A location interaction may change other objects while leaving the support itself fixed.
        // A stand's displayed item and a boss stone's switchable effect are separate children.
        private static string LocationRejection(Collider c)
        {
            if (c.GetComponentInParent<IDestructible>() != null) return "destructible location part";
            if (c.GetComponentInParent<Animator>() || c.GetComponentInParent<Animation>()) return "animated location part";
            // A consumer may inspect geometry before the next world probe tick.
            VolundPlugin.CompleteWorldTypes(inspectingLocation: true);
            foreach (var script in c.GetComponentsInParent<Behaviour>(true))
            {
                // The temple rock and waystone fade their LOD renderers. The location
                // instance also holds its loaded asset. Neither changes a collider.
                if (script && LocationComponents.Allows(script.GetType())) continue;
                if (script is ZNetView || script is LocationProxy || script is Location || script is Room ||
                    script is DungeonGenerator || script is SnapToGround || script is TerrainModifier) continue;
                if (script is RuneStone || script is Vegvisir || script is OfferingBowl || script is Teleport ||
                    script is TeleportWorldTrigger || script is SpawnArea || script is SpawnPrefab ||
                    script is TriggerSpawner || script is LootSpawner) continue;
                if (script is ItemStand stand)
                {
                    if (D.StandVisual.Resolved == null) return "unverified stand display";
                    var display = StandVisual.Get(stand);
                    if (display && c.transform.IsChildOf(display.transform)) return "removable stand display";
                    continue;
                }
                if (script is BossStone stone)
                {
                    if (D.StoneEffect.Resolved == null) return "unverified boss stone effect";
                    var effect = StoneEffect.Get(stone);
                    if (effect && c.transform.IsChildOf(effect.transform)) return "switchable boss stone effect";
                    continue;
                }
                return "unverified location behaviour " + (script ? script.GetType().Name : "missing script");
            }
            return null;
        }

        private static string FixedRejection(RaycastHit hit, out ZNetView view, out ZDOID id, out Component group) =>
            FixedRejection(hit.collider, out view, out id, out group);

        private static string FixedRejection(Collider c, out ZNetView view, out ZDOID id, out Component group)
        {
            view = null;
            id = default;
            group = null;
            if (c == null) return "no collider";
            if (c.attachedRigidbody != null) return "attached rigidbody";
            if (c.GetComponentInParent<Piece>() != null) return "piece";
            if (c.GetComponentInParent<WearNTear>() != null) return "wear and tear";
            if (c.GetComponentInParent<Door>() != null) return "door";
            if (c.GetComponentInParent<Ship>() != null) return "ship";
            if (c.GetComponentInParent<Character>() != null) return "character";
            if (c.GetComponentInParent<ItemDrop>() != null) return "item drop";
            if (c.GetComponentInParent<ZSyncTransform>() != null) return "synced transform";
            if (((1 << c.gameObject.layer) & Terrain) != 0)
            {
                group = c.GetComponentInParent<Heightmap>();
                return group ? null : "terrain without Heightmap";
            }
            view = c.GetComponentInParent<ZNetView>();
            if (view == null) return "no network view";
            if (!CreatureBodies.Valid.Call(view)) return "invalid network view";
            if (Natural(view)) group = view;
            else
            {
                group = Layout(c, view);
                if (!group) return "no matching location layout or natural prefab";
                var rejection = LocationRejection(c);
                if (rejection != null) return rejection;
            }
            id = LooseBindings.Identity.Get(CreatureBodies.ViewData.Call(view));
            return Ids.Equals(id, default) ? "empty network identity" : null;
        }

        private static void Log(string text) => VolundPlugin.LogInfo("[Bind contact] " + text);

        private static void LogHit(RaycastHit hit, Rigidbody subject)
        {
            var c = hit.collider;
            var view = c.GetComponentInParent<ZNetView>();
            Log($"hit collider={c.name}#{c.GetInstanceID()} layer={LayerMask.LayerToName(c.gameObject.layer)} " +
                $"prefabRoot={(view ? view.name : c.transform.root.name)} Heightmap={c.GetComponentInParent<Heightmap>() != null} " +
                $"Piece={c.GetComponentInParent<Piece>() != null} Character={c.GetComponentInParent<Character>() != null} " +
                $"ItemDrop={c.GetComponentInParent<ItemDrop>() != null} ZSyncTransform={c.GetComponentInParent<ZSyncTransform>() != null} " +
                $"rigidbody={(c.attachedRigidbody ? c.attachedRigidbody.name : "none")} ownBody={hit.rigidbody == subject} " +
                $"distance={hit.distance:R} point={hit.point:F5} normal={hit.normal:F5} fixed={FixedRejection(hit, out _, out _, out _) ?? "accepted"}");
        }

        /// <summary>Find a fixed surface within the gap along the given direction and check clearance to the contact.
        /// Each enabled, non-trigger collider attached to the subject's own rigidbody casts one ray; a trigger, or a collider
        /// on a separate child rigidbody, casts none. Each ray takes its nearest hit without a rigidbody, so a corpse, dropped
        /// item or limb in front of fixed ground within the gap is skipped. Across colliders the smallest gap wins. A built
        /// piece without a rigidbody is refused when it is the winning hit; a piece that carries a rigidbody, such as a
        /// modded kinematic one, is skipped like any rigidbody hit.</summary>
        public static FixedSurface Capture(Component subject, Vector3 direction, float gap, float tolerance, float alignment) =>
            Capture(subject, direction, false, gap, tolerance, alignment, false);

        /// <summary>Find a fixed surface within the gap along the given direction and check clearance to the contact,
        /// skipping hits with a rigidbody as the other overload does.</summary>
        public static FixedSurface Capture(Component subject, Vector3 direction, float gap, float tolerance, float alignment, bool trace) =>
            Capture(subject, direction, false, gap, tolerance, alignment, trace);

        /// <summary>Reacquire a selected world point from the current collider of the subject.</summary>
        public static FixedSurface CaptureAt(Component subject, Vector3 point, float gap, float tolerance, float alignment) =>
            Capture(subject, point, true, gap, tolerance, alignment, false);

        /// <summary>Reacquire the selected world point from the body's collider, optionally logging the checks.</summary>
        public static FixedSurface CaptureAt(Component subject, Vector3 point, float gap, float tolerance, float alignment, bool trace) =>
            Capture(subject, point, true, gap, tolerance, alignment, trace);

        private static FixedSurface Capture(Component subject, Vector3 aim, bool worldPoint, float gap, float tolerance, float alignment, bool trace)
        {
            if (trace) Log($"capture subject={subject} aim={aim:F5} worldPoint={worldPoint} gap={gap:R} tolerance={tolerance:R} terrainMask={Terrain}");
            if (!AvailableFor(subject)) { if (trace) Log("capture unavailable"); return null; }
            var rb = subject.GetComponent<Rigidbody>();
            if (rb == null) { if (trace) Log("subject has no rigidbody"); return null; }
            RaycastHit best = default;
            var choice = new FixedCapture();
            Vector3 bodyPoint = default;
            foreach (var part in subject.GetComponentsInChildren<Collider>())
            {
                if (!part.enabled || part.isTrigger || part.attachedRigidbody != rb)
                {
                    if (trace) Log($"skip part={part.name} enabled={part.enabled} trigger={part.isTrigger} ownBody={part.attachedRigidbody == rb}");
                    continue;
                }
                var direction = worldPoint ? (aim - part.bounds.center).normalized : aim;
                if (!(direction.sqrMagnitude >= .99f)) { if (trace) Log($"skip part={part.name} direction={direction:F5}"); continue; }
                float length = part.bounds.extents.magnitude + gap;
                var hits = BodyWorld.Raycast.Call(part.bounds.center, direction, length,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                if (trace)
                {
                    Log($"part={part.name} ray origin={part.bounds.center:F5} extents={part.bounds.extents:F5} direction={direction:F5} length={length:R} mask={Physics.DefaultRaycastLayers} hits={hits.Length}");
                    foreach (var hit in hits.OrderBy(h => h.distance)) LogHit(hit, rb);
                }
                var candidates = new FixedCapture.Hit[hits.Length];
                for (int i = 0; i < hits.Length; i++)
                    candidates[i] = new FixedCapture.Hit(hits[i].distance, hits[i].rigidbody != null, hits[i].rigidbody == rb);
                int index = FixedCapture.First(candidates);
                if (index < 0) { if (trace) Log($"part={part.name} no hit without a rigidbody"); continue; }
                var first = hits[index];
                Vector3 onBody = BodyWorld.Closest.Call(part, first.point);
                float distance = Vector3.Distance(onBody, first.point);
                float previous = choice.Gap;
                bool skip = worldPoint && Vector3.Distance(first.point, aim) > tolerance || !choice.Closer(distance, gap);
                if (trace) Log($"nearest={first.collider.name}#{first.collider.GetInstanceID()} onBody={onBody:F5} gap={distance:R}/{gap:R} " +
                    $"previousBest={previous:R} aimError={Vector3.Distance(first.point, aim):R} consider={!skip}");
                if (skip) continue;
                best = first;
                bodyPoint = rb.transform.InverseTransformPoint(onBody);
            }
            var reason = FixedRejection(best, out var view, out var id, out var group);
            if (reason != null) { if (trace) Log($"capture rejected: {reason}"); return null; }
            var contact = new FixedSurface(rb, best, view, id, group, bodyPoint, tolerance, alignment);
            // Invariant: whatever Capture returns, Trace's first recheck (TryError) accepts on the same frame. The picker
            // looks past bodies on a ray of any length; Trace refuses a full buffer before it filters them.
            if (!contact.TryError(out _)) { if (trace) Log("capture rejected: first recheck refused the contact"); return null; }
            bool clear = contact.Clear(ToN(best.point - rb.transform.TransformPoint(bodyPoint)), trace);
            if (trace && subject is Character character)
            {
                var ground = GroundCollider.Call(character);
                Log($"grounded={CreatureBodies.Ground.Call(character)} lastGround={ground?.name}#{ground?.GetInstanceID()} matches={ground == best.collider}");
            }
            if (trace) Log($"selected={best.collider.name}#{best.collider.GetInstanceID()} normal={best.normal:F5} clearance={clear}");
            return clear ? contact : null;
        }

        /// <summary>Reconstruct a saved contact if the support and geometry can still be verified.</summary>
        public static FixedSurface Restore(Component subject, ZDOID id, Vector3 point, Vector3 normal,
            Vector3 localPoint, Vector3 localNormal, Vector3 bodyPoint, float tolerance, float alignment)
        {
            if (!AvailableFor(subject) || !Trace(point, normal, tolerance, out var hit) ||
                FixedRejection(hit, out var view, out var observed, out var group) != null || !Ids.Equals(observed, id) ||
                Vector3.Distance(hit.collider.transform.TransformPoint(localPoint), point) > tolerance ||
                Vector3.Dot(hit.collider.transform.TransformDirection(localNormal), normal) < alignment ||
                Vector3.Dot(hit.normal, normal) < alignment) return null;
            var rb = subject.GetComponent<Rigidbody>();
            return rb == null ? null : new FixedSurface(rb, hit, view, id, group, bodyPoint, tolerance, alignment)
                { Point = point, Normal = normal, LocalPoint = localPoint, LocalNormal = localNormal };
        }

        // Rechecks a contact for TryError and Restore. Capture returns only a contact whose TryError, and so this, accepts
        // it on the same frame.
        private static bool Trace(Vector3 p, Vector3 n, float tolerance, out RaycastHit hit)
        {
            hit = default;
            int count = LooseBindings.Ground.Call(p + n * tolerance, -n, TraceHits, tolerance * 2,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            if (count == TraceHits.Length) return false;
            for (int i = 0; i < count; ++i)
            {
                var h = TraceHits[i];
                if (h.rigidbody == null && (hit.collider == null || h.distance < hit.distance)) hit = h;
            }
            return hit.collider != null;
        }
        private static N ToN(Vector3 v) => new N(v.x, v.y, v.z);
        /// <summary>Measure the body's current contact on the same live collider and face.</summary>
        public FixedSurface Recapture(float gap)
        {
            if (!TryError(out _)) return null;
            Component subject = _body.GetComponent<Character>();
            if (subject == null) subject = _body.GetComponent<ItemDrop>();
            var current = Capture(subject, -Normal, gap, _tolerance, _alignment);
            return current != null && current._surface == _surface &&
                Vector3.Dot(current.Normal, Normal) >= _alignment ? current : null;
        }

        /// <summary>Recheck the captured surface and return the correction from the body point to the contact in metres.</summary>
        public bool TryError(out N displacement)
        {
            displacement = default;
            if (_body == null || _surface == null || !_surface.enabled || !_surface.gameObject.activeInHierarchy ||
                (_view != null || !Ids.Equals(Id, default)) && (_view == null || !CreatureBodies.Valid.Call(_view) ||
                !Ids.Equals(LooseBindings.Identity.Get(CreatureBodies.ViewData.Call(_view)), Id)) ||
                Vector3.Distance(_surface.transform.TransformPoint(LocalPoint), Point) > _tolerance ||
                Vector3.Dot(_surface.transform.TransformDirection(LocalNormal), Normal) < _alignment ||
                !Trace(Point, Normal, _tolerance, out var hit) || hit.collider != _surface ||
                Vector3.Dot(hit.normal, Normal) < _alignment) return false;
            displacement = ToN(Point - _body.transform.TransformPoint(BodyPoint));
            return true;
        }
        /// <summary>Whether the body can take the proposed world-space step without an obstruction.</summary>
        public bool Clear(N step) => Clear(step, false);

        // The body collision matrix can suppress a character layer. Sweep each part's bounds
        // against just those two layers as well, including when the native shape sweep is empty.
        private bool CharacterPathClear(Vector3 dir, float distance, bool trace)
        {
            _body.GetComponentsInChildren(false, _sweepParts);
            foreach (var part in _sweepParts)
            {
                if (!part.enabled || part.isTrigger || part.attachedRigidbody != _body) continue;
                var bounds = part.bounds;
                int mask = LocalCharacters | RemoteCharacters;
                int count = LooseBindings.BoxSweep.Call(bounds.center, bounds.extents, dir, TraceHits,
                    Quaternion.identity, distance, mask, QueryTriggerInteraction.Ignore);
                if (trace) Log($"character sweep part={part.name} origin={bounds.center:F5} extents={bounds.extents:F5} " +
                    $"direction={dir:F5} length={distance:R} mask={mask} hits={count}/{TraceHits.Length}");
                if (count == TraceHits.Length) return false;
                for (int i = 0; i < count; ++i)
                {
                    var hit = TraceHits[i];
                    if (hit.rigidbody == _body) continue;
                    if (trace) { LogHit(hit, _body); Log("clearance=Obstacle (character sweep)"); }
                    return false;
                }
            }
            return true;
        }

        private bool Clear(N step, bool trace)
        {
            var distance = step.Length();
            if (!float.IsFinite(distance)) return false;
            if (distance == 0) { if (trace) Log("clear: zero displacement"); return true; }
            var dir = new Vector3(step.X, step.Y, step.Z) / distance;
            if (!CharacterPathClear(dir, distance, trace)) return false;
            var hits = SweepAll.Call(_body, dir, distance, QueryTriggerInteraction.Ignore);
            if (trace) Log($"rigidbody sweep origin={_body.position:F5} direction={dir:F5} length={distance:R} mask=body-collision-layers hits={hits.Length}");
            if (hits.Length == 0) return true;
            var sweep = new FixedSweep();
            var character = _body.GetComponent<Character>();
            var standingOn = character && CreatureBodies.Ground.Call(character) ? GroundCollider.Call(character) : null;
            float floorDot = standingOn ? Vector3.Dot(dir, CreatureBodies.Normal.Get(character)) : 0;
            void Inspect(RaycastHit h)
            {
                var c = h.collider;
                bool selected = c == _surface;
                bool fixedHit = FixedRejection(h, out _, out _, out var group) == null;
                bool related = selected || fixedHit && _supportGroup && group == _supportGroup;
                bool standing = fixedHit && standingOn && standingOn == c;
                // Initial overlap hits can report the reverse cast direction in place of a face normal.
                float normalDot = h.distance > 0 ? Mathf.Min(floorDot, Vector3.Dot(dir, h.normal)) : floorDot;
                var verdict = sweep.Check(distance, h.distance, selected, related, standing, normalDot);
                if (trace) { LogHit(h, _body); Log($"clearance={verdict}"); }
            }
            if (trace) System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            foreach (var hit in hits) Inspect(hit);
            return !sweep.Blocked;
        }
    }
}

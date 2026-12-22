using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Volund.Bodies;
using Volund.Control;
using Volund.Registry;
using N = System.Numerics.Vector3;
using C = Volund.Game.CreatureBodies;
using B = Volund.Game.LooseBindings;
using I = Volund.Registry.Dependencies.ItemDependencies;

namespace Volund.Game
{
    /// <summary>Experimental fixed-step control of an existing owned ItemDrop.</summary>
    public static partial class LooseBodies
    {
        private static readonly Dictionary<ItemDrop, Loose> Held = new Dictionary<ItemDrop, Loose>();
        private static readonly BodySubjects Subjects = new BodySubjects(Callbacks.Guard, VolundPlugin.Warn);
        private static readonly GameField<ItemDrop, ItemDrop.ItemData> Data = Bind.Field<ItemDrop, ItemDrop.ItemData>(I.Drop);
        private static readonly GameField<ItemDrop.ItemData, int> Count = Bind.Field<ItemDrop.ItemData, int>(I.Stack);
        private static bool _running;
        private static long _rays, _overlaps, _sweeps;
        /// <summary>Fixed steps on which the loose-body service handled an active lease, including steps on which the lease
        /// ended or a gate blocked it before a command was evaluated.</summary>
        public static long StepCount { get; private set; }
        /// <summary>Elapsed Stopwatch ticks spent evaluating and applying those steps.</summary>
        public static long StepTicks { get; private set; }
        /// <summary>Rigidbody sweeps over evaluated steps.</summary>
        public static long ShapeSweeps { get; private set; }
        /// <summary>Sweeps shortened by an obstructing solid.</summary>
        public static long ShapeStops { get; private set; }
        private static readonly List<Loose> Steps = new List<Loose>();
        /// <summary>Static support rays over evaluated steps.</summary>
        public static long SupportRays { get; private set; }
        /// <summary>Broadphase overlap queries during handled steps: corridor preparation and, when requested at claim,
        /// character-contact checks.</summary>
        public static long Overlaps { get; private set; }
        /// <summary>Whether the loose-body service can accept work.</summary>
        public static bool Available => _running && !Callbacks.Guard.ShutdownPending &&
            Api.IsUsable(ServiceNames.LooseBodies);
        internal static void Start() => _running = true;
        internal static void Stop()
        {
            _running = false;
            foreach (var a in Held.Values.ToArray()) a.Subject.Close();
            Held.Clear();
            Subjects.Forget();
        }
        internal static void FixedStep(float dt)
        {
            if (Held.Count == 0) return;
            Steps.Clear();
            Steps.AddRange(Held.Values);
            foreach (var a in Steps)
            {
                try
                {
                    long start = System.Diagnostics.Stopwatch.GetTimestamp();
                    long rays = _rays, overlaps = _overlaps, sweeps = _sweeps;
                    if (a.Subject.FixedStep(dt))
                    {
                        StepTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
                        SupportRays += _rays - rays;
                        Overlaps += _overlaps - overlaps;
                        ShapeSweeps += _sweeps - sweeps;
                        ++StepCount;
                    }
                }
                catch (Exception e)
                {
                    ServiceStates.Fault(ServiceNames.LooseBodies, "applying loose-body movement", e);
                    a.Subject.Close(MotionEnd.Faulted);
                }
            }
            Steps.Clear();
        }

        /// <summary>Number of items in the stack, or zero if the drop has no item data.</summary>
        public static int Stack(ItemDrop item) => item != null && Data.Get(item) is ItemDrop.ItemData d ? Count.Get(d) : 0;
        /// <summary>Whether the drop has the components and network identity required for loose-body control.</summary>
        public static bool IsLoose(ItemDrop item) => Available && item != null && !B.Placed.Call(item) &&
            item.GetComponent<Rigidbody>() != null && item.GetComponent<ZSyncTransform>() != null &&
            item.GetComponentInChildren<ImpactEffect>() == null && !EqualityComparer<ZDOID>.Default.Equals(Id(item), default);
        /// <summary>Network identity of the drop, or the default identity if its view is invalid.</summary>
        public static ZDOID Id(ItemDrop item)
        {
            var view = item == null ? null : item.GetComponent<ZNetView>();
            return view != null && C.Valid.Call(view) ? B.Identity.Get(C.ViewData.Call(view)) : default;
        }
        /// <summary>Enumerate registered drops within the radius in world metres.</summary>
        public static IEnumerable<ItemDrop> Nearby(Vector3 center, float radius) => Available ?
            B.Drops.Get().Where(i => i != null && (i.transform.position - center).sqrMagnitude <= radius * radius) :
            Enumerable.Empty<ItemDrop>();
        /// <summary>Check local authority and transform synchronization. The output reports whether velocity is synchronized.</summary>
        public static bool HandoffReady(ItemDrop item, out bool velocity)
        {
            var sync = item == null ? null : item.GetComponent<ZSyncTransform>();
            velocity = sync != null && C.SyncVelocity.Get(sync);
            return sync != null && C.SyncedOwner.Get(sync) && Owns(item);
        }
        internal static bool Owns(ItemDrop item)
        {
            var v = item == null ? null : item.GetComponent<ZNetView>();
            return Available && v != null && C.Valid.Call(v) && C.Owner.Call(v);
        }

        private static Loose Resolve(ItemDrop item)
        {
            if (!Owns(item) || Callbacks.Guard.InCallback || !IsLoose(item)) return null;
            if (!Held.TryGetValue(item, out var a)) a = new Loose(item);
            return a.Authority == null ? a : null;
        }
        /// <summary>Read collision geometry on a loaded observer without acquiring a lease.</summary>
        public static bool TryInspect(ItemDrop item, out BodyFrame frame)
        {
            frame = default;
            if (!IsLoose(item)) return false;
            var a = Held.TryGetValue(item, out var held) ? held : new Loose(item);
            if (!a.HasShape) return false;
            frame = a.Measure();
            return true;
        }

        /// <summary>Returns whether this source holds the valid local lease, including a reserved lease awaiting activation.</summary>
        public static bool IsClaimedBy(ItemDrop item, Source source) => item != null &&
            Held.TryGetValue(item, out var held) && held.Subject.IsClaimedBy(source);

        /// <summary>Whether this source may acquire control of the owned drop. A true answer does not evaluate claim gates
        /// or rule out a same-source duplicate.</summary>
        public static bool CanClaim(ItemDrop item, Source source) =>
            Resolve(item) is Loose a && (a.Subject == null || a.Subject.CanClaim(source));
        /// <summary>Request fixed-step control of the owned drop. Returns null if admission fails. The lease starts dormant:
        /// call Activate on it before expecting fixed-step commands.</summary>
        public static BodyLease Claim(ItemDrop item, Source source, Func<BodyFrame, float, N> step, Action<MotionEnd> ended)
            => Claim(item, source, step, ended, false);

        /// <summary>As the other Claim overload; optionally also report actual shape overlaps with characters on
        /// non-colliding layers.</summary>
        public static BodyLease Claim(ItemDrop item, Source source, Func<BodyFrame, float, N> step, Action<MotionEnd> ended,
            bool observeCharacterOverlaps)
        {
            var a = Resolve(item);
            if (a == null) return null;
            var subject = a.LoadedSubject;
            var lease = subject.Claim(a, source, step, ended);
            if (lease != null)
            {
                a.Subject = subject;
                a.Listen(observeCharacterOverlaps);
                Held[item] = a;
            }
            return lease;
        }
        /// <summary>Read the current frame of an eligible locally owned drop.</summary>
        public static bool TryMeasure(ItemDrop item, out BodyFrame frame)
        {
            var a = Resolve(item);
            frame = a?.Measure() ?? default;
            return a != null;
        }

        /// <summary>Consume the next character contact recorded for this active lease.</summary>
        public static bool TakeContact(ItemDrop item, BodyLease lease, out Character contact)
        {
            contact = null;
            return Owns(item) && lease?.IsActive == true && Held.TryGetValue(item, out var a) &&
                ReferenceEquals(lease.Subject, a.Subject) && a.TakeContact(out contact);
        }

        private sealed partial class Loose : IBodyAdapter, IBodySpin, IBodyPath, IBodyCorridor, IBodyFallPath, IBodyContactClearance
        {
            private readonly ItemDrop _item;
            private readonly ItemDrop.ItemData _data;
            private readonly ZNetView _view;
            private readonly ZDO _zdo;
            private readonly ZDOID _id;
            private readonly Rigidbody _body;
            private readonly Collider[] _parts;
            private readonly int _stack;
            private readonly Dictionary<Vector2s, bool> _ready = new Dictionary<Vector2s, bool>();
            private LooseContactListener _listener;
            private Collider[] _contactCandidates;
            internal void Listen(bool observeCharacterOverlaps)
            {
                if (_listener == null) _listener = _item.gameObject.AddComponent<LooseContactListener>();
                _listener.Tracking = false;
                _listener.Contacts.Clear();
                _contactCandidates = observeCharacterOverlaps && B.Intersects.Entry.Resolved != null ? new Collider[32] : null;
            }

            private void ObserveSolvedContacts()
            {
                if (_contactCandidates == null || !_listener.Tracking) return;
                ++_overlaps;
                var center = _bounds.center;
                int count = B.Nearby.Call(center, center, _bounds.extents.magnitude, _contactCandidates,
                    Characters, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < count; ++i)
                {
                    var collider = _contactCandidates[i];
                    var target = collider.GetComponentInParent<Character>();
                    if (target == null || !_bounds.Intersects(collider.bounds) || _listener.Contacts.Contains(target)) continue;
                    foreach (var part in _parts)
                    {
                        if (!B.Intersects.Call(part, part.transform.position, part.transform.rotation, collider,
                            collider.transform.position, collider.transform.rotation, out _, out _)) continue;
                        _listener.Record(target);
                        break;
                    }
                }
            }
            internal bool TakeContact(out Character c)
            {
                c = null;
                while (_listener != null && _listener.Contacts.Count != 0 && c == null)
                    c = _listener.Contacts.Dequeue();
                return c != null;
            }
            internal BodySubject Subject;
            internal BodySubject LoadedSubject => Subject ?? Subjects.For(_item, _view, _zdo);
            internal Loose(ItemDrop item)
            {
                _item = item;
                _data = Data.Get(item);
                _stack = Stack(item);
                _body = item.GetComponent<Rigidbody>();
                _view = item.GetComponent<ZNetView>();
                _zdo = C.ViewData.Call(_view);
                _id = B.Identity.Get(_zdo);
                _parts = item.GetComponentsInChildren<Collider>().Where(p => p.enabled && !p.isTrigger &&
                    p.attachedRigidbody == _body).ToArray();
            }
            internal bool HasShape
            {
                get
                {
                    foreach (var p in _parts)
                        if (p == null || !p.enabled || p.isTrigger || p.attachedRigidbody != _body ||
                            p is MeshCollider mesh && !mesh.convex) return false;
                    return _parts.Length > 0;
                }
            }
            public MotionEnd? Authority
            {
                get
                {
                    if (!Api.IsUsable(ServiceNames.LooseBodies)) return MotionEnd.Faulted;
                    if (!HandoffReady(_item, out _) || _view != _item.GetComponent<ZNetView>() || !ReferenceEquals(_zdo, C.ViewData.Call(_view)) ||
                        !EqualityComparer<ZDOID>.Default.Equals(_id, B.Identity.Get(_zdo)) ||
                        _body == null || _body != _item.GetComponent<Rigidbody>()) return MotionEnd.OwnershipLost;
                    if (!ReferenceEquals(_data, Data.Get(_item)) || _stack != Stack(_item) || !HasShape ||
                        C.Kinematic.Get(_body) || B.Placed.Call(_item)) return MotionEnd.Blocked;
                    return null;
                }
            }
            private static N Value(Vector3 p) => new N(p.x, p.y, p.z);
            private static Vector3 Unity(N p) => new Vector3(p.X, p.Y, p.Z);
            public BodyFrame Measure()
            {
                if (Time.fixedTime >= _readyUntil)
                {
                    _ready.Clear();
                    _readyUntil = Time.fixedTime + .5f;
                }
                _prepared = false;
                Bounds bounds = _parts[0].bounds;
                foreach (var part in _parts) bounds.Encapsulate(part.bounds);
                _bounds = bounds;
                var center = Value(bounds.center);
                float bottom = bounds.extents.y;
                bool grounded = Surface(center, bottom + .06f, out var ground);
                if (!_capturedSupport)
                {
                    _capturedSupport = true;
                    if (!grounded && B.Sweep.Call(_body, Vector3.down, out ground, .06f, QueryTriggerInteraction.Ignore) &&
                        ground.rigidbody == null && ground.normal.y > .05f && ground.collider.GetComponentInParent<Ship>() == null)
                    {
                        _supportLayers |= 1 << ground.collider.gameObject.layer;
                        grounded = true;
                    }
                    if (grounded)
                    {
                        _support = ground.collider;
                        _supportPoint = ground.point;
                        _supportNormal = ground.normal;
                    }
                }
                return new BodyFrame(center, Value(C.Velocity.Get(_body)), Value(C.Gravity.Get()), N.UnitY,
                    C.Mass.Get(_body), grounded, path: this, radius: bounds.extents.magnitude, bottom: bottom);
            }
            public void StopSpin()
            {
                if (Registry.Dependencies.MotionDependencies.AngularVelocity.Resolved != null)
                    B.AngularVelocity.Set(_body, Vector3.zero);
            }
            public void Write(N velocity)
            {
                ObserveSolvedContacts();
                if (C.UsesGravity.Get(_body)) C.AddForce.Call(_body, -C.Gravity.Get(), ForceMode.Acceleration);
                C.Velocity.Set(_body, Unity(velocity));
                _listener.Tracking = true;
            }
            public void End(bool successor)
            {
                if (successor) return;
                Held.Remove(_item);
                if (_listener != null) UnityEngine.Object.Destroy(_listener);
            }


        }
    }

    internal sealed class LooseContactListener : MonoBehaviour
    {
        internal bool Tracking;
        internal readonly Queue<Character> Contacts = new Queue<Character>();
        private void OnCollisionEnter(Collision collision)
        {
            if (!Tracking) return;
            Record(collision.collider.GetComponentInParent<Character>());
        }
        internal void Record(Character character)
        {
            if (character != null && Contacts.Count < 16) Contacts.Enqueue(character);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using Volund.Bodies;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;
using NVector = System.Numerics.Vector3;
using M = Volund.Registry.Dependencies.MotionDependencies;
using D = Volund.Registry.Dependencies.BodyDependencies;

namespace Volund.Game
{
    /// <summary>Experimental owner-side claims for loaded ground creatures. Available on a client
    /// or on a server simulating the body. Never requests network ownership.</summary>
    public static class CreatureBodies
    {
        private static readonly Dictionary<Character, Creature> Held = new Dictionary<Character, Creature>();
        private static readonly Dictionary<BaseAI, Creature> ByAI = new Dictionary<BaseAI, Creature>();
        private static readonly BodySubjects Subjects = new BodySubjects(Callbacks.Guard, VolundPlugin.Warn);
        private static bool _installed;
        private static readonly GameField<Character, Rigidbody> Body = Bind.Field<Character, Rigidbody>(M.Body);
        private static readonly GameField<Character, ZNetView> View = Bind.Field<Character, ZNetView>(M.NView);
        internal static readonly GameField<Character, Vector3> Normal = Bind.Field<Character, Vector3>(M.LastGroundNormal);
        private static readonly GameField<Character, Vector3> Move = Bind.Field<Character, Vector3>(M.MoveDir);
        private static readonly GameField<Character, Vector3> Current = Bind.Field<Character, Vector3>(M.CurrentVel);
        private static readonly GameMethod<Func<Character, BaseAI>> AI = Bind.Method<Func<Character, BaseAI>>(D.GetAI);
        private static readonly GameMethod<Func<BaseAI, bool>> Sleeping = Bind.Method<Func<BaseAI, bool>>(D.Sleeping);
        private static readonly GameMethod<Func<Character, bool>> Flying = Bind.Method<Func<Character, bool>>(D.Flying);
        private static readonly GameMethod<Func<Character, bool>> Liquid = Bind.Method<Func<Character, bool>>(D.Liquid);
        private static readonly GameMethod<Func<Character, bool>> Attack = Bind.Method<Func<Character, bool>>(D.Attack);
        private static readonly GameMethod<Func<Character, bool>> Dead = Bind.Method<Func<Character, bool>>(M.IsDead);
        private static readonly GameMethod<Func<Character, bool>> Attached = Bind.Method<Func<Character, bool>>(M.IsAttached);
        internal static readonly GameMethod<Func<Character, bool>> Ground = Bind.Method<Func<Character, bool>>(M.IsOnGround);
        private static readonly GameMethod<Func<Character, Vector3>> Center = Bind.Method<Func<Character, Vector3>>(M.GetCenterPoint);
        internal static readonly GameMethod<Func<ZNetView, bool>> Valid = Bind.Method<Func<ZNetView, bool>>(M.ZNetViewIsValid);
        internal static readonly GameMethod<Func<ZNetView, bool>> Owner = Bind.Method<Func<ZNetView, bool>>(M.ZNetViewIsOwner);
        internal static readonly GameAccessor<Rigidbody, bool> Kinematic = Bind.Accessor<Rigidbody, bool>(M.IsKinematic);
        internal static readonly GameAccessor<Rigidbody, float> Mass = Bind.Accessor<Rigidbody, float>(M.Mass);
        internal static readonly GameAccessor<Rigidbody, bool> UsesGravity = Bind.Accessor<Rigidbody, bool>(M.UseGravity);
        internal static readonly GameAccessor<Rigidbody, Vector3> Velocity = Bind.Accessor<Rigidbody, Vector3>(M.LinearVelocity);
        internal static readonly GameStaticGetter<Vector3> Gravity = Bind.StaticGetter<Vector3>(M.Gravity);
        private static readonly GameField<BaseAI, float> PathTime = Bind.Field<BaseAI, float>(D.PathTime);
        private static readonly GameField<BaseAI, float> JumpTime = Bind.Field<BaseAI, float>(D.JumpTime);
        private static readonly GameField<BaseAI, List<Vector3>> Path = Bind.Field<BaseAI, List<Vector3>>(D.Path);

        internal static readonly GameMethod<Action<Rigidbody, Vector3, ForceMode>> AddForce =
            Bind.Method<Action<Rigidbody, Vector3, ForceMode>>(D.CancelGravity);
        internal static readonly GameField<ZSyncTransform, bool> SyncedOwner = Bind.Field<ZSyncTransform, bool>(D.SyncedOwner);
        internal static readonly GameField<ZSyncTransform, bool> SyncVelocity = Bind.Field<ZSyncTransform, bool>(D.SyncVelocity);

        /// <summary>Whether this machine owns the body and the game has taken over its transform sync. carriesVelocity reports,
        /// independently, whether that sync carries velocity.</summary>
        public static bool HandoffReady(Character character, out bool carriesVelocity)
        {
            var sync = character?.GetComponent<ZSyncTransform>();
            carriesVelocity = sync != null && SyncVelocity.Get(sync);
            return sync != null && SyncedOwner.Get(sync) && OwnsView(character);
        }

        private static readonly GameField<Character, Rigidbody> Support = Bind.Field<Character, Rigidbody>(M.LastGroundBody);
        private static readonly GameMethod<Func<Rigidbody, Vector3, Vector3>> PointVelocity =
            Bind.Method<Func<Rigidbody, Vector3, Vector3>>(M.GetPointVelocity);
        private static readonly GameMethod<Func<Collision, ContactPoint[], int>> Contacts =
            Bind.Method<Func<Collision, ContactPoint[], int>>(M.CollisionGetContacts);
        private static readonly ContactPoint[] ContactBuffer = new ContactPoint[32];

        private static readonly GameField<Character, Rigidbody> DeckAnchor = Bind.Field<Character, Rigidbody>(M.LastAttachBody);
        private static readonly GameField<Character, ZSyncAnimation> Animation = Bind.Field<Character, ZSyncAnimation>(M.ZAnim);
        private static readonly GameMethod<Func<string, int>> Hash = Bind.Method<Func<string, int>>(M.AnimatorGetHash);
        private static readonly GameMethod<Action<ZSyncAnimation, int, float>> SetFloat =
            Bind.Method<Action<ZSyncAnimation, int, float>>(M.AnimatorSetFloat);
        private static readonly GameMethod<Action<ZSyncAnimation, int, bool>> SetBool =
            Bind.Method<Action<ZSyncAnimation, int, bool>>(M.AnimatorSetBool);
        private static int? _forwardSpeed, _sidewaySpeed, _turnSpeed, _onGround;

        private static void ReadParameterIds()
        {
            _forwardSpeed = ParameterId(M.ForwardSpeed, M.AnimatorSetFloat);
            _sidewaySpeed = ParameterId(M.SidewaySpeed, M.AnimatorSetFloat);
            _turnSpeed = ParameterId(M.TurnSpeedParam, M.AnimatorSetFloat);
            _onGround = ParameterId(M.OnGround, M.AnimatorSetBool);
        }

        private static int? ParameterId(NamedKeyDependency parameter, MethodDependency setter) =>
            M.AnimatorGetHash.Resolved != null && setter.Resolved != null && MotionDriver.Usable(parameter)
                ? Hash.Call(parameter.Key) : (int?)null;

        internal static void Install()
        {
            if (!Api.IsUsable(ServiceNames.Bodies)) return;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var type = typeof(CreatureBodies);
            _installed = Hooks.Prefix(ServiceCatalog.Bodies, M.UpdateWalking, type.GetMethod(nameof(Walk), flags)) != null &&
                         Hooks.Postfix(ServiceCatalog.Bodies, M.OnCollisionStay, type.GetMethod(nameof(Contact), flags)) != null &&
                         Hooks.Postfix(ServiceCatalog.Bodies, D.BaseTick, type.GetMethod(nameof(Decision), flags)) != null;
        }

        /// <summary>Checks ownership, dynamic state and source rank before a reservation. False while the creature is dead,
        /// attacking, kinematic, in liquid, flying, attached or sleeping, or its AI is not a <c>MonsterAI</c>. At the next
        /// authority check, a held claim ends with <see cref="MotionEnd.Blocked"/> if one of these conditions persists, the
        /// creature is still owned here and the service is still usable. A true answer does not evaluate claim gates or rule
        /// out a same-source duplicate.</summary>
        public static bool CanClaim(Character character, Source source) =>
            Resolve(character) is Creature creature && (creature.Subject == null || creature.Subject.CanClaim(source));

        /// <summary>Measures the owned body without reserving or mutating it.</summary>
        public static bool TryMeasure(Character character, out BodyFrame frame)
        {
            frame = default;
            var creature = Resolve(character);
            if (creature == null) return false;
            frame = creature.Measure();
            return true;
        }

        /// <summary>Ranks and installs a dormant claim. Activate the returned lease to begin fixed-step
        /// commands. Returns null when admission fails: the creature is unavailable (see <see cref="CanClaim"/>), a claim
        /// outranks this source, this source already holds it, or a claim gate refuses.
        /// Callbacks must not synchronously transfer ownership, unload a zone, or destroy a body.
        /// The enclosing game method has already checked ownership when it enters locomotion.</summary>
        public static BodyLease Claim(Character character, Source source, Func<BodyFrame, float, NVector> step, Action<MotionEnd> ended)
        {
            var creature = Resolve(character);
            if (creature == null) return null;
            var subject = creature.LoadedSubject;
            var lease = subject.Claim(creature, source, step, ended);
            if (lease == null) return null;
            ReadParameterIds();
            creature.Subject = subject;
            Held[character] = creature;
            ByAI[creature.AI] = creature;
            return lease;
        }

        internal static readonly GameMethod<Func<ZNetView, ZDO>> ViewData = Bind.Method<Func<ZNetView, ZDO>>(D.ViewData);

        internal static bool OwnsView(Character c)
        {
            var view = View.Get(c);
            return view != null && Valid.Call(view) && Owner.Call(view);
        }

        private static Creature Resolve(Character character)
        {
            if (!_installed || Callbacks.Guard.InCallback || Callbacks.Guard.ShutdownPending ||
                character == null || character is Player || !Api.IsUsable(ServiceNames.Bodies)) return null;
            if (!Held.TryGetValue(character, out var creature))
            {
                BaseAI ai = AI.Call(character);
                if (!(ai is MonsterAI)) return null;
                creature = new Creature(character, ai);
            }
            return creature.Authority == null ? creature : null;
        }

        private static bool Walk(Character __instance, float dt)
        {
            if (Held.Count == 0 || !Held.TryGetValue(__instance, out var creature)) return true;
            try { return !creature.Tick(dt); }
            catch (Exception e)
            {
                ServiceStates.Fault(ServiceNames.Bodies, "applying creature movement", e);
                creature.Subject.Close(MotionEnd.Faulted);
                return false;
            }
        }

        private static void Contact(Character __instance, Collision collision)
        {
            if (Held.TryGetValue(__instance, out var creature))
                ServiceGate.TryRun(ServiceNames.Bodies, "sampling creature contacts", () => creature.Observe(collision));
        }

        private static void Decision(BaseAI __instance, ref bool __result)
        {
            if (!__result || !ByAI.TryGetValue(__instance, out var creature)) return;
            try { __result = !creature.Subject.SuppressDecision(); }
            catch (Exception e)
            {
                ServiceStates.Fault(ServiceNames.Bodies, "checking creature control", e);
                creature.Subject.Close(MotionEnd.Faulted);
                __result = false;
            }
        }

        internal static void Sweep()
        {
            if (Held.Count == 0) return;
            foreach (var c in Held.Values.ToArray()) c.Subject.Check();
        }

        internal static void Shutdown()
        {
            _installed = false;
            foreach (var c in Held.Values.ToArray()) c.Subject.Close();
            Held.Clear();
            ByAI.Clear();
            Subjects.Forget();
        }

        private sealed class Creature : IBodyAdapter, IBodyLocomotion
        {
            internal readonly BaseAI AI;
            internal BodySubject Subject;
            internal BodySubject LoadedSubject => Subject ?? Subjects.For(_character, _view, _zdo);
            private readonly Character _character;
            private readonly Rigidbody _body;
            private readonly ZNetView _view;
            private readonly ZDO _zdo;
            private readonly ZSyncAnimation _animation;
            private bool _drove;
            private int _contacts;
            private Vector3 _contact, _steepest;
            internal void Observe(Collision collision)
            {
                if (!Owns) return;
                int count = Contacts.Call(collision, ContactBuffer);
                for (int i = 0; i < count; ++i)
                {
                    var c = ContactBuffer[i];
                    if (_contacts++ > 0 && c.normal.y >= _steepest.y) continue;
                    _contact = c.point;
                    _steepest = c.normal;
                }
            }



            internal Creature(Character character, BaseAI ai)
            {
                _character = character;
                AI = ai;
                _body = Body.Get(character);
                _view = View.Get(character);
                _zdo = _view == null ? null : ViewData.Call(_view);
                _animation = M.ZAnim.Resolved == null ? null : Animation.Get(character);
            }

            private bool Owns => _installed && !Callbacks.Guard.ShutdownPending && _character != null && _body != null &&
                _view != null && _body == Body.Get(_character) && _view == View.Get(_character) &&
                Valid.Call(_view) && Owner.Call(_view) && _zdo != null && ReferenceEquals(_zdo, ViewData.Call(_view)) && Api.IsUsable(ServiceNames.Bodies);

            public MotionEnd? Authority
            {
                get
                {
                    if (!Api.IsUsable(ServiceNames.Bodies)) return MotionEnd.Faulted;
                    if (!Owns) return MotionEnd.OwnershipLost;
                    if (AI == null || CreatureBodies.AI.Call(_character) != AI || Kinematic.Get(_body) || Dead.Call(_character) ||
                        Liquid.Call(_character) || Flying.Call(_character) || Attack.Call(_character) ||
                        Attached.Call(_character) || Sleeping.Call(AI)) return MotionEnd.Blocked;
                    return null;
                }
            }

            internal bool Tick(float dt)
            {
                try { return Subject.FixedStep(dt); }
                finally { _contacts = 0; }
            }

            private static NVector Value(Vector3 v) => new NVector(v.x, v.y, v.z);
            public BodyFrame Measure()
            {
                Vector3 center = Center.Call(_character);
                bool ground = Ground.Call(_character);
                var support = ground ? Support.Get(_character) : null;
                return new BodyFrame(Value(center), Value(Velocity.Get(_body)), Value(Gravity.Get()),
                    Value(Normal.Get(_character)), Mass.Get(_body), ground, _contacts, Value(_contact), Value(_steepest),
                    support == null ? default : Value(PointVelocity.Call(support, center)));
            }

            public void StopLocomotion()
            {
                Move.Set(_character, Vector3.zero);
                Current.Set(_character, Vector3.zero);
                Velocity.Set(_body, Vector3.zero);
                _drove = true;
            }

            public void Write(NVector velocity)
            {
                var v = new Vector3(velocity.X, velocity.Y, velocity.Z);
                // PhysX adds gravity after this write; cancelling it for one step leaves no altered gravity flag behind if ownership is lost.
                if (UsesGravity.Get(_body)) AddForce.Call(_body, -Gravity.Get(), ForceMode.Acceleration);
                Move.Set(_character, Vector3.zero);
                Velocity.Set(_body, v);
                _drove = true;
                if (M.LastAttachBody.Resolved != null) DeckAnchor.Set(_character, null);
                RestAnimation();
            }

            private void RestAnimation()
            {
                if (_animation == null) return;
                if (_forwardSpeed.HasValue) SetFloat.Call(_animation, _forwardSpeed.Value, 0f);
                if (_sidewaySpeed.HasValue) SetFloat.Call(_animation, _sidewaySpeed.Value, 0f);
                if (_turnSpeed.HasValue) SetFloat.Call(_animation, _turnSpeed.Value, 0f);
                if (_onGround.HasValue) SetBool.Call(_animation, _onGround.Value, Ground.Call(_character));
            }

            public void End(bool successor)
            {
                _contacts = 0;
                if (successor) return;
                Held.Remove(_character);
                ByAI.Remove(AI);
                if (!_drove || !Owns || AI == null || Dead.Call(_character)) return;
                Path.Get(AI).Clear();
                PathTime.Set(AI, float.NegativeInfinity);
                JumpTime.Set(AI, 0);
                Current.Set(_character, Vector3.zero);
                Move.Set(_character, Vector3.zero);
            }
        }
    }
}

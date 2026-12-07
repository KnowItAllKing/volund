using System;
using UnityEngine;
using Volund.Control;
using D = Volund.Registry.Dependencies.MotionDependencies;

namespace Volund
{
    /// <summary>Collision entries on the local player's rigidbody. Delivery runs inside the shared callback guard.</summary>
    public static class PlayerContacts
    {
        internal static readonly ContactListeners Listeners = new ContactListeners(Callbacks.Guard, Game.VolundPlugin.Warn);
        private static readonly Game.GameStaticField<Player> Local = Game.Bind.StaticField<Player>(D.LocalPlayer);
        private static readonly Game.GameField<Character,ZNetView> View = Game.Bind.Field<Character,ZNetView>(D.NView);
        private static readonly Game.GameMethod<Func<ZNetView,bool>> Valid = Game.Bind.Method<Func<ZNetView,bool>>(D.ZNetViewIsValid);
        private static readonly Game.GameMethod<Func<ZNetView,bool>> Owner = Game.Bind.Method<Func<ZNetView,bool>>(D.ZNetViewIsOwner);
        private static readonly Game.GameAccessor<Collision,Rigidbody> Other = Game.Bind.Accessor<Collision,Rigidbody>(D.CollisionRigidbody);
        private static readonly Game.GameAccessor<Collision,Vector3> Relative = Game.Bind.Accessor<Collision,Vector3>(D.RelativeVelocity);

        private static readonly Game.GameMethod<Func<int,int,bool>> Ignored = Game.Bind.Method<Func<int,int,bool>>(D.ContactMatrix);
        internal static readonly Game.GameMethod<Func<Character,Vector3>> Velocity = Game.Bind.Method<Func<Character,Vector3>>(D.ContactSpeed);
        internal static int OverlapMask { get; private set; }
        internal static void CheckLayers()
        {
            int own = LayerMask.NameToLayer("character"), remote = LayerMask.NameToLayer("character_net");
            if (own < 0 || remote < 0) throw new InvalidOperationException("Missing character or character_net physics layer");
            bool remoteIgnored = Ignored.Call(own, remote);
            bool ownIgnored = Ignored.Call(own, own);
            OverlapMask = (remoteIgnored ? 1 << remote : 0) | (ownIgnored ? 1 << own : 0);
            string result = "contacts with remotely simulated bodies: " + (remoteIgnored ? "not delivered" : "delivered");
            Game.VolundPlugin.LogInfo("player-contacts: " + result);
            Game.VolundPlugin.Check.ApplyProbe(new[] { new Checking.EntryResult(D.ContactMatrix, Checking.EntryOutcome.Ok, found: result) });
        }

        /// <summary>Subscribe until disposal. Includes other players. Compound colliders can report multiple entries. Where
        /// the game does not collide two character layers, a new overlap is reported instead, once per character until it
        /// separates. Register at most one listener per source: a duplicate is ignored with a warning, and the original
        /// stays installed.</summary>
        public static IDisposable Watch(Source source, Action<PlayerBodyContact> entered)
        {
            var subscription = Listeners.Add(source, entered);
            if (!Callbacks.Guard.InCallback) Observe();
            return subscription;
        }

        internal static void Observe()
        {
            if (!Listeners.Active) return;
            ServiceGate.TryRun(ServiceNames.PlayerContacts, "attaching local collision receiver", Attach);
        }

        private static Game.PlayerContactProbe _probe;
        internal static Game.PlayerContactProbe CurrentProbe => _probe;
        private static void Attach()
        {
            var player = Local.Get();
            if (!player || (_probe && _probe.Player == player)) return;
            _probe = player.GetComponent<Game.PlayerContactProbe>() ?? player.gameObject.AddComponent<Game.PlayerContactProbe>();
            _probe.Player = player;
        }

        internal static void Overlap(Player p, Character c, float speed) =>
            Listeners.Enter(new PlayerBodyContact(p, c, speed), Owned);

        private static bool Owned(PlayerBodyContact contact)
        {
            var p = (Player)contact.Player;
            if (!p || p != Local.Get() || !(Character)contact.Other) return false;
            var view = View.Get(p);
            return view && Valid.Call(view) && Owner.Call(view);
        }

        internal static void Enter(Player p, Collision collision)
        {
            if (!Listeners.Active) return;
            ServiceGate.TryRun(ServiceNames.PlayerContacts, "reading a body collision", () =>
            {
                var body = Other.Get(collision);
                if (body && body.TryGetComponent<Character>(out var other) && other != p)
                    Listeners.Enter(new PlayerBodyContact(p, other, Relative.Get(collision).magnitude), Owned);
            });
        }

        internal static void Shutdown() { Listeners.Clear(); _probe = null; }
    }
}

namespace Volund.Game
{
    internal sealed class PlayerContactProbe : MonoBehaviour
    {
        internal Player Player;
        private CapsuleCollider _capsule;
        private Collider[] _nearby = new Collider[16];
        private readonly ContactEntries<Character> _entries = new();
        private void FixedUpdate()
        {
            if (PlayerContacts.OverlapMask == 0) return;
            if (!PlayerContacts.Listeners.Active || !ReferenceEquals(this, PlayerContacts.CurrentProbe))
            { _entries.Reset(); return; }
            ServiceGate.TryRun(ServiceNames.PlayerContacts, "sampling character overlaps", Sample);
        }

        private void Sample()
        {
            if (!_capsule) _capsule = GetComponent<CapsuleCollider>();
            if (!_capsule || !_capsule.enabled) { _entries.Reset(); return; }
            var b = _capsule.bounds;
            float radius = Mathf.Min(b.extents.x, b.extents.z);
            var axis = Vector3.up * Mathf.Max(0, b.extents.y - radius);
            int count;
            while ((count = LooseBindings.Nearby.Call(b.center - axis, b.center + axis, radius, _nearby,
                PlayerContacts.OverlapMask, QueryTriggerInteraction.Ignore)) == _nearby.Length)
                Array.Resize(ref _nearby, _nearby.Length * 2);
            _entries.BeginStep();
            for (int i = 0; i < count; ++i)
            {
                var body = _nearby[i].attachedRigidbody;
                _nearby[i] = null;
                if (!body || !body.TryGetComponent<Character>(out var other) || other == Player || !_entries.Enter(other)) continue;
                float speed = (PlayerContacts.Velocity.Call(Player) - PlayerContacts.Velocity.Call(other)).magnitude;
                PlayerContacts.Overlap(Player, other, speed);
            }
        }

        private void OnCollisionEnter(Collision collision) => PlayerContacts.Enter(Player, collision);
    }
}

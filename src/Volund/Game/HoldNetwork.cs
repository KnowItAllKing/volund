using System;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;
using Volund.Registry.Dependencies;
using Vector3 = System.Numerics.Vector3;

namespace Volund
{
    /// <summary>Timed effects driven by the machine simulating the target.</summary>
    public static class BodyHolds
    {
        /// <summary>Register on the server and on each client.</summary>
        public static BodyHoldScope Register(Source scope, BodyHoldRules rules)
        {
            Api.Require(ServiceNames.BodyHolds);
            return Game.HoldNetwork.Service.Register(scope, rules);
        }

        /// <summary>The longest <see cref="BodyHoldRules.ConfirmSeconds"/> of any scope registered on this machine since
        /// body holds started, disposed scopes included, whichever plugin registered them; zero before the first. It never
        /// decreases while the service runs. On the server it bounds the fence wait W in the latest-start guarantee
        /// (<see cref="BodyHoldRules"/>): a body's previous grant, from any scope, has at most this long left.</summary>
        public static double LongestConfirmSeconds => Game.HoldNetwork.Service?.LongestConfirm ?? 0;
    }
}

namespace Volund.Game
{
    internal sealed partial class HoldNetwork : IHoldWorld
    {
        private readonly OwnerNetwork objects = new OwnerNetwork();
        private readonly GameStaticGetter<ZNet> net = Bind.StaticGetter<ZNet>(PresentationDependencies.Net);
        private readonly GameMethod<Func<ZNet, double>> clock = Bind.Method<Func<ZNet, double>>(PresentationDependencies.Time);
        private readonly GameMethod<Func<ZNet, long>> worldUid = Bind.Method<Func<ZNet, long>>(HoldDependencies.WorldUid);
        public long WorldUid => worldUid.Call(net.Get());
        internal static HoldService Service { get; private set; }
        internal static void Install()
        {
            Api.Require(ServiceNames.PeerChannel);
            var world = new HoldNetwork();
            world.InstallNotes();
            Service = new HoldService(world, PeerNetwork.Instance.Protocol, Callbacks.Guard);
        }
        internal static void Update()
        {
            if (Service == null) return;
            if (!ServiceGate.TryRun(ServiceNames.BodyHolds, "updating body holds", () => Service?.Update()))
                Close()?.DeliverEndings();
        }
        private static HoldService Close()
        {
            var old = Service;
            Service = null;
            old?.Close();
            return old;
        }
        internal static void Stop(bool quitting)
        {
            var old = Close();
            if (quitting || old == null || !old.HasEndings && !old.Guard.InCallback) return;
            var pending = new UnityEngine.GameObject("Volund hold endings");
            UnityEngine.Object.DontDestroyOnLoad(pending);
            pending.AddComponent<HoldEndingDelivery>().Service = old;
        }
        public Guid NewId() => Guid.NewGuid();
        public bool Available => PeerNetwork.Instance.Available && Api.IsUsable(ServiceNames.BodyHolds);
        public double Now => PeerNetwork.Instance.Now;
        public double WorldTime => net.Get() is ZNet z ? clock.Call(z) : double.NaN;
        public long Owner(ObjectKey key) => objects.TryKey(key, out var id) ? BodyWorld.CurrentOwner(id) : 0;
        public object Loaded(ObjectKey key) => !UnityEngine.Application.isBatchMode && BodyWorld.Scene.Get() != null &&
            objects.TryKey(key, out var id) ? BodyWorld.LoadedBody(id) : null;
        public PeerIdentity Identity(long peer) => objects.Identity(peer);
        public void Warn(string text) => VolundPlugin.Warn("body-holds: " + text);
        public byte[] Read(ObjectKey key, string name) => objects.TryKey(key, out var id) ? BodyWorld.ReadRecord(id, name) : null;
        public void Write(object body, string name, byte[] bytes)
        {
            if (body is Character creature) BodyWorld.WriteRecord(creature, name, bytes);
            if (body is ItemDrop item) BodyWorld.WriteRecord(item, name, bytes);
        }
        public BodyLease Claim(object body, Source source, Func<BodyFrame, float, Vector3> step)
        {
            if (body is Character creature) return ClaimCreature(creature, source, step);
            return body is ItemDrop item ? ClaimItem(item, source, step) : null;
        }
        // Each kind of hold runs behind its body service's own check: without it that kind is refused (holds degraded).
        private static BodyLease ClaimCreature(Character creature, Source source, Func<BodyFrame, float, Vector3> step) =>
            Api.IsUsable(ServiceNames.Bodies) && CreatureBodies.HandoffReady(creature, out _) ? CreatureBodies.Claim(creature, source, step, null) : null;
        private static BodyLease ClaimItem(ItemDrop item, Source source, Func<BodyFrame, float, Vector3> step) =>
            Api.IsUsable(ServiceNames.LooseBodies) ? LooseBodies.Claim(item, source, step, null) : null;
        public void Observed(Guid id, double deadline) { }
        public void Paid(Guid id) { }
    }

    // The plugin's update stops on hot unload.
    internal sealed class HoldEndingDelivery : UnityEngine.MonoBehaviour
    {
        internal HoldService Service;
        private void Update()
        {
            Service.DeliverEndings();
            if (!Service.HasEndings) Destroy(gameObject);
        }
    }
}

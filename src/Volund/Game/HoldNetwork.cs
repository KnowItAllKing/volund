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
        /// <summary>Register on the server and on each client. Throws <see cref="ArgumentException"/> when a scope for the
        /// same plugin GUID and name is registered on this machine, or was disposed and is still closing
        /// (<see cref="IsClosing"/>; the window is given on <see cref="BodyHoldScope.Dispose"/>); a refused call leaves
        /// nothing behind. After a body-holds outage ends, scopes registered before it are closed: register again.</summary>
        public static BodyHoldScope Register(Source scope, BodyHoldRules rules) => Game.HoldNetwork.Running().Register(scope, rules);

        /// <summary>True while a scope for <paramref name="scope"/> (its plugin GUID and name) was disposed on this machine
        /// and is still closing; false otherwise, also when body holds are not running. Register that source again only
        /// once this is false. For the closing window in each role see <see cref="BodyHoldScope.Dispose"/>.</summary>
        public static bool IsClosing(Source scope) => Game.HoldNetwork.Live?.IsClosing(scope) ?? false;

        /// <summary>The longest <see cref="BodyHoldRules.ConfirmSeconds"/> of any scope registered on this machine since
        /// body holds started, disposed scopes included, whichever plugin registered them; zero before the first. It never
        /// decreases, also across the fresh start after an outage. On the server it bounds the fence wait W in the latest-start guarantee
        /// (<see cref="BodyHoldRules"/>): a body's previous grant, from any scope, has at most this long left.</summary>
        public static double LongestConfirmSeconds => Game.HoldNetwork.LongestConfirm;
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
        // The running service, or null while body holds are unusable or an interruption awaits its restart.
        internal static HoldService Live => Service is HoldService service && !Interrupted && Api.IsUsable(ServiceNames.BodyHolds) ? service : null;
        // Installed once at plugin start, with the notes' hooks; every later service runs on the same world.
        private static HoldNetwork installed;
        // The service an interruption closed, until a fresh one replaces it.
        private static HoldService stopped;
        private static long interruptions;
        private static bool shutDown;
        internal static double LongestConfirm => Service?.LongestConfirm ?? stopped?.LongestConfirm ?? 0;
        internal static void Install()
        {
            Api.Require(ServiceNames.PeerChannel);
            var world = new HoldNetwork();
            world.InstallNotes();
            installed = world;
            shutDown = false;
            stopped = null;
            Start(null);
        }
        private static void Start(HoldService previous)
        {
            interruptions = ServiceStates.Interruptions(ServiceNames.BodyHolds);
            Service = new HoldService(installed, PeerNetwork.Instance.Protocol, Callbacks.Guard, previous);
        }
        // An outage, however short, ends the service that ran before it, even if no update ran while it lasted.
        private static bool Interrupted => ServiceStates.Interruptions(ServiceNames.BodyHolds) != interruptions;

        /// <summary>The running service for a public entry: the documented unavailable exception, never a null, while
        /// the service is out or between an outage's end and the fresh start.</summary>
        internal static HoldService Running()
        {
            Api.Require(ServiceNames.BodyHolds);
            var service = Service;
            if (service == null || Interrupted)
                throw new ServiceUnavailableException(new ServiceStatus(ServiceNames.BodyHolds, ServiceState.Pending, null,
                    $"{ServiceNames.BodyHolds}: restarting after an outage; registrations from before it are gone. Register again after the next Volund update."));
            return service;
        }

        internal static void Update()
        {
            if (Service != null && (Interrupted || !ServiceGate.TryRun(ServiceNames.BodyHolds, "updating body holds", () => Service?.Update())))
                Close()?.DeliverEndings();
            Restart();
        }

        /// <summary>After an interruption, once body holds are usable again: a fresh service, as at plugin start, carrying
        /// only what other machines rely on (see <see cref="HoldService"/>). A genuine fault keeps the service unusable,
        /// so nothing restarts.</summary>
        internal static void Restart()
        {
            if (Service != null || stopped == null || installed == null || shutDown || !Api.IsUsable(ServiceNames.BodyHolds)) return;
            if (ServiceGate.TryRun(ServiceNames.BodyHolds, "restarting body holds", () =>
            {
                Api.Require(ServiceNames.PeerChannel);
                Start(stopped);
            })) stopped = null;
        }

        private static HoldService Close()
        {
            var old = Service;
            Service = null;
            old?.Close();
            if (old != null) stopped = old;
            return old;
        }
        internal static void Stop(bool quitting)
        {
            shutDown = true;
            var old = Close();
            stopped = null;
            if (quitting || old == null || !old.HasEndings && !old.Guard.InCallback) return;
            var pending = new UnityEngine.GameObject("Volund hold endings");
            UnityEngine.Object.DontDestroyOnLoad(pending);
            pending.AddComponent<HoldEndingDelivery>().Service = old;
        }
        public Guid NewId() => Guid.NewGuid();
        public bool Available => PeerNetwork.Instance.Available && !Interrupted && Api.IsUsable(ServiceNames.BodyHolds);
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

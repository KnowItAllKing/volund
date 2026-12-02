using System;
using System.Collections.Generic;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;
using Volund.Registry.Dependencies;

namespace Volund
{
    /// <summary>Register work on a body owner, or submit a request from another machine.</summary>
    public static class OwnerRequests
    {
        /// <summary>Register a guarded handler on this machine.</summary>
        public static IDisposable Handle(Source key, Func<OwnerRequest, OwnerVerdict> handler)
        {
            Api.Require(ServiceNames.OwnerRequests);
            return Game.OwnerNetwork.Router.Handle(key, handler);
        }
        /// <summary>Submit on the game thread. The final callback runs after Send returns.</summary>
        public static OwnerRequestTicket Send(Source key, ObjectKey target, byte[] payload, float timeoutSeconds,
            Action<OwnerAnswer> answered, Action<OwnerAnswer> ended = null)
        {
            var router = Game.OwnerNetwork.Router;
            if (router != null && Api.IsUsable(ServiceNames.OwnerRequests)) return router.Send(key, target, payload, timeoutSeconds, answered, ended);
            var t = new OwnerRequestTicket(Guid.NewGuid(), null, answered, null) { Pending = false };
            Game.OwnerRequestRejections.Enqueue(t);
            return t;
        }
        /// <summary>Call from the admitted effect's end notification.</summary>
        public static void NotifyEnded(OwnerRequest admitted, string reason) => admitted?.Router?.NotifyEnded(admitted, reason);
    }
}

namespace Volund.Game
{
    internal sealed class OwnerRequestRejections : UnityEngine.MonoBehaviour
    {
        private static OwnerRequestRejections instance;
        private readonly Queue<OwnerRequestTicket> tickets = new();
        internal static void Enqueue(OwnerRequestTicket t)
        {
            if (!instance)
            {
                var host = new UnityEngine.GameObject("Volund owner request answers");
                DontDestroyOnLoad(host);
                instance = host.AddComponent<OwnerRequestRejections>();
            }
            t.Pending = true;
            instance.tickets.Enqueue(t);
        }
        private void Update()
        {
            for (int n = tickets.Count; n > 0; n--)
            {
                var t = tickets.Dequeue();
                t.Pending = false;
                t.Answered.Notify(Callbacks.Guard, new OwnerAnswer(t.Id, OwnerAnswerKind.Unavailable), out string error);
                t.Answered = null;
                if (error != null) VolundPlugin.Warn(error);
            }
            if (tickets.Count == 0) { instance = null; Destroy(gameObject); }
        }
    }

    internal sealed class OwnerNetwork : IOwnerWorld
    {
        private readonly GameStaticField<List<long>> users = Bind.StaticField<List<long>>(OwnerDependencies.Users);
        private readonly Func<long, uint, ZDOID> key = Bind.Constructor<long, uint, ZDOID>(OwnerDependencies.Key);
        internal static OwnerRouter Router { get; private set; }
        internal static void Install()
        {
            Api.Require(ServiceNames.PeerChannel);
            var world = new OwnerNetwork();
            Router = new OwnerRouter(world, PeerNetwork.Instance.Protocol, Callbacks.Guard,
                message => ServiceGate.TryRun(ServiceNames.OwnerRequests, "receiving owner request", () => Router?.Receive(message)));
        }
        internal static void Update()
        {
            if (Router == null) return;
            if (!ServiceGate.TryRun(ServiceNames.OwnerRequests, "updating owner requests", () =>
            {
                Api.Require(ServiceNames.PeerChannel);
                Router.Update();
            })) Stop();
        }
        internal static void Stop() { var old = Router; Router = null; old?.Close(); }
        public Guid NewId() => Guid.NewGuid();
        public double Now => PeerNetwork.Instance.Now;
        public bool Available => PeerNetwork.Instance.Available && Api.IsUsable(ServiceNames.OwnerRequests) && !Callbacks.Guard.ShutdownPending;
        public void Warn(string text) => VolundPlugin.Warn("owner-requests: " + text);
        internal bool TryKey(ObjectKey target, out ZDOID id)
        {
            id = default;
            if (!users.Get().Contains(target.User)) return false;
            id = key(target.User, target.Id);
            return true;
        }
        public long Owner(ObjectKey target) => ServiceGate.Run(ServiceNames.OwnerRequests, "reading record owner",
            () => TryKey(target, out var id) ? BodyWorld.CurrentOwner(id) : 0L, 0L);
        public object Loaded(ObjectKey target) => ServiceGate.Run<object>(ServiceNames.OwnerRequests, "resolving loaded body",
            () => !UnityEngine.Application.isBatchMode && BodyWorld.Scene.Get() != null && TryKey(target, out var id) ? BodyWorld.LoadedBody(id) : null, null);
        public PeerIdentity Identity(long peer) => peer == Peers.Local ? PeerNetwork.Instance.LocalIdentity()
            : Peers.TryIdentify(peer, out var who) ? who : default;
    }
}

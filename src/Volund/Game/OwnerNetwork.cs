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
        /// <summary>Register a guarded handler on this machine for requests sent with <paramref name="key"/> (GUID and name).
        /// Dispose the handle to remove it. Throws <see cref="ArgumentException"/> for an invalid, reserved or already
        /// registered key, <see cref="ArgumentNullException"/> for a null handler, and <c>ServiceUnavailableException</c>
        /// while owner requests are unavailable. An outage drops every handler: register again after it ends.</summary>
        public static IDisposable Handle(Source key, Func<OwnerRequest, OwnerVerdict> handler) =>
            Game.OwnerNetwork.Running().Handle(key, handler);
        /// <summary>Submit a request to the owner of <paramref name="target"/>. Call on the game thread.
        /// <paramref name="answered"/> must not be null (<see cref="ArgumentNullException"/>); it runs once with the final
        /// answer, always after Send returns. <paramref name="ended"/> may be null; if given, it can later receive one end
        /// notification for an admitted effect. The ticket is answered Unavailable when <paramref name="payload"/> is null or
        /// over 512 bytes, a part of <paramref name="key"/> is over 512 UTF-8 bytes, <paramref name="target"/> is invalid,
        /// <paramref name="timeoutSeconds"/> is not above 0 and at most 10, or the service or server connection is
        /// unavailable. With 8 requests pending, or 20 sent in the last second, it is answered RateLimited. The deadline is
        /// <paramref name="timeoutSeconds"/> of real time from this call, not world time.</summary>
        public static OwnerRequestTicket Send(Source key, ObjectKey target, byte[] payload, float timeoutSeconds,
            Action<OwnerAnswer> answered, Action<OwnerAnswer> ended = null)
        {
            var router = Game.OwnerNetwork.Live;
            if (router != null && Api.IsUsable(ServiceNames.OwnerRequests)) return router.Send(key, target, payload, timeoutSeconds, answered, ended);
            var t = new OwnerRequestTicket(Guid.NewGuid(), null, answered, null) { Pending = false };
            Game.OwnerRequestRejections.Enqueue(t);
            return t;
        }
        /// <summary>Tell the requester that an effect you admitted has ended. Call it once, after your handler has returned
        /// Admit, with a reason of at most 512 UTF-8 bytes; otherwise, or after a reconnect, the call does nothing. Delivery is
        /// best effort: the requester gets it only if it passed <c>ended</c> and is still listening, which lasts up to 60
        /// seconds after its answer.</summary>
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
        private static OwnerNetwork installed;
        private static OwnerRouter stopped;
        private static long interruptions;
        private static bool shutDown;
        internal static void Install()
        {
            Api.Require(ServiceNames.PeerChannel);
            installed = new OwnerNetwork();
            shutDown = false;
            stopped = null;
            Start(null);
        }
        private static void Start(OwnerRouter previous)
        {
            interruptions = ServiceStates.Interruptions(ServiceNames.OwnerRequests);
            Router = new OwnerRouter(installed, PeerNetwork.Instance.Protocol, Callbacks.Guard,
                message => ServiceGate.TryRun(ServiceNames.OwnerRequests, "receiving owner request", () => Live?.Receive(message)), previous);
            if (previous != null) Health.ReopenRequests(Router);
        }
        private static bool Interrupted => ServiceStates.Interruptions(ServiceNames.OwnerRequests) != interruptions;

        internal static OwnerRouter Live => Router is OwnerRouter router && !Interrupted && Api.IsUsable(ServiceNames.OwnerRequests) ? router : null;

        internal static OwnerRouter Running()
        {
            Api.Require(ServiceNames.OwnerRequests);
            return Live ?? throw new ServiceUnavailableException(new ServiceStatus(ServiceNames.OwnerRequests, ServiceState.Pending, null,
                $"{ServiceNames.OwnerRequests}: restarting after an outage; handlers registered before it are gone. Register again after the next Volund update."));
        }

        internal static void Update()
        {
            if (Router != null && (Interrupted || !ServiceGate.TryRun(ServiceNames.OwnerRequests, "updating owner requests", () =>
            {
                Api.Require(ServiceNames.PeerChannel);
                Router.Update();
            }))) Close();
            Restart();
        }

        internal static void Restart()
        {
            if (Router != null || stopped == null || installed == null || shutDown || !Api.IsUsable(ServiceNames.OwnerRequests)) return;
            if (ServiceGate.TryRun(ServiceNames.OwnerRequests, "restarting owner requests", () =>
            {
                Api.Require(ServiceNames.PeerChannel);
                Start(stopped);
            })) stopped = null;
        }

        private static void Close()
        {
            var old = Router;
            Router = null;
            old?.Close();
            if (old != null) stopped = old;
        }
        internal static void Stop()
        {
            shutDown = true;
            Close();
            stopped = null;
        }
        public Guid NewId() => Guid.NewGuid();
        public double Now => PeerNetwork.Instance.Now;
        public bool Available => PeerNetwork.Instance.Available && !Interrupted && Api.IsUsable(ServiceNames.OwnerRequests) && !Callbacks.Guard.ShutdownPending;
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

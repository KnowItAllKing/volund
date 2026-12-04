using System;
using System.Collections.Generic;
using Volund.Contracts;
using Volund.Net;

namespace Volund.Testing
{
    public sealed partial class KitMachine
    {
        private readonly long fixtureId;
        private long nextRequest;
        internal sealed class OwnerWorld : IOwnerWorld
        {
            private readonly KitMachine machine;
            internal OwnerWorld(KitMachine machine) => this.machine = machine;
            public double Now => machine.kit.Elapsed + machine.fixtureId * 1024;
            public bool Available => machine.Connected && machine.Version != 0;
            public Guid NewId()
            {
                var bytes = new byte[16];
                BitConverter.GetBytes(machine.fixtureId).CopyTo(bytes, 0);
                BitConverter.GetBytes(++machine.nextRequest).CopyTo(bytes, 8);
                return new Guid(bytes);
            }
            public long Owner(ObjectKey key)
            {
                var record = machine.kit.Find(key);
                return record?.OwnerSeenBy(machine) ?? 0;
            }
            public object Loaded(ObjectKey key)
            {
                var record = machine.kit.Find(key);
                if (machine == machine.kit.Server && machine.kit.DedicatedServer) return null;
                return record?.Loaded(machine);
            }
            public PeerIdentity Identity(long peer) => peer == machine.Peer ? new PeerIdentity(peer, "", "", PeerBackend.Other, machine.kit.DedicatedServer ? 0 : machine.ReportedPlayerId,
                machine.kit.DedicatedServer ? default : machine.ReportedCharacter) :
                machine.TryIdentify(peer, out var who) ? who : default;
            public void Warn(string text) => machine.kit.Record(text);
        }
        internal OwnerRouter OpenRequests(OwnerRouter previous = null) => new OwnerRouter(new OwnerWorld(this), Protocol, guard, null, previous);
        /// <summary>True between <see cref="StopRequests"/> and <see cref="StartRequests"/>.</summary>
        public bool RequestsStopped { get; private set; }
        /// <summary>Do what the plugin does when owner requests have an outage on this machine alone, as
        /// <c>Volund.TestOutages</c> causes in a game: the router closes, and nothing runs on this machine until
        /// <see cref="StartRequests"/>. Other machines carry on.</summary>
        public void StopRequests()
        {
            if (RequestsStopped) return;
            RequestsStopped = true;
            Requests.Router.Close();
        }
        /// <summary>Start owner requests afresh on this machine after <see cref="StopRequests"/>, as the plugin does when
        /// the outage ends, with the library's requested-hit operation registered again. Handlers registered before the
        /// stop are gone: register them again. Throws <see cref="InvalidOperationException"/> without a preceding stop.</summary>
        public void StartRequests()
        {
            if (!RequestsStopped) throw new InvalidOperationException("Stop the owner router first.");
            Requests.Restart(this);
            Kills.Reopen(Requests.Router);
            RequestsStopped = false;
        }
        // Requests made while owner requests were stopped, answered Unavailable on the next step, as the plugin does.
        internal readonly Queue<OwnerRequestTicket> Rejected = new Queue<OwnerRequestTicket>();
        // Requests queued before a step are answered in it; one queued during the step, from a callback, waits for the next.
        internal int RejectedBeforeStep;
        internal void AnswerRejected()
        {
            // A callback may run a nested step that drains the queue first; stop when nothing is left.
            for (int n = Math.Min(RejectedBeforeStep, Rejected.Count); n > 0 && Rejected.Count > 0; n--)
            {
                var t = Rejected.Dequeue();
                t.Pending = false;
                string error = null;
                t.Answered?.Notify(guard, new OwnerAnswer(t.Id, OwnerAnswerKind.Unavailable), out error);
                t.Answered = null;
                if (error != null) kit.Record(error);
            }
        }
        internal int GuardedOwnerCalls { get; private set; }
        internal void CheckOwnerGuard() { GuardedOwnerCalls++; kit.CheckGuard(guard); }
        /// <summary>Owner request registration and submission on this machine.</summary>
        public KitOwnerRequests Requests { get; private set; }
    }

    /// <summary>The same owner router and wire protocol used in game.</summary>
    public sealed class KitOwnerRequests
    {
        internal OwnerRouter Router { get; private set; }
        private readonly KitMachine machine;
        internal KitOwnerRequests(KitMachine machine) { this.machine = machine; Router = machine.OpenRequests(); }
        internal void Restart(KitMachine machine) => Router = machine.OpenRequests(Router);
        /// <summary>Register a guarded handler. Throws <see cref="InvalidOperationException"/> while owner requests are stopped
        /// on this machine, as <c>OwnerRequests.Handle</c> does during an outage (there, <c>ServiceUnavailableException</c>).</summary>
        public IDisposable Handle(Source key, Func<OwnerRequest, OwnerVerdict> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (machine.RequestsStopped) throw new InvalidOperationException("Owner requests are stopped on this machine.");
            return Router.Handle(key, r => { machine.CheckOwnerGuard(); return handler(r); });
        }
        /// <summary>Send using the machine's local or network path. While owner requests are stopped on this machine the
        /// ticket is answered <see cref="OwnerAnswerKind.Unavailable"/> on the next kit step, as in a game, even if the
        /// service starts again before then.</summary>
        public OwnerRequestTicket Send(Source key, ObjectKey target, byte[] payload, float timeoutSeconds,
            Action<OwnerAnswer> answered, Action<OwnerAnswer> ended = null)
        {
            if (!machine.RequestsStopped) return Router.Send(key, target, payload, timeoutSeconds, answered, ended);
            var ticket = new OwnerRequestTicket(Guid.NewGuid(), null, answered, null) { Pending = true };
            machine.Rejected.Enqueue(ticket);
            return ticket;
        }
        /// <summary>Report an admitted effect ending on this owner.</summary>
        public void NotifyEnded(OwnerRequest admitted, string reason) => Router.NotifyEnded(admitted, reason);
    }
}

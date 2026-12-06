using System;
using System.Collections.Generic;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing
{
    /// <summary>Schedule inputs and sleep limits for one NetKit machine.</summary>
    public sealed class WorldClockKit
    {
        private readonly NetKit network;
        private readonly KitMachine machine;
        private readonly CallbackGuard guard;
        private readonly Queue<ClockState> endedSessions = new Queue<ClockState>();
        private ClockState state;
        private SkipLimits limits;
        private long? day;
        internal WorldClockKit(NetKit network, KitMachine machine, CallbackGuard guard)
        {
            this.guard = guard;
            this.network = network;
            this.machine = machine;
            state = new ClockState(guard, network.Record);
            limits = new SkipLimits(guard, network.Record);
        }

        internal void Restart()
        {
            state.EndSession();
            endedSessions.Enqueue(state);
            state = new ClockState(guard, network.Record);
            limits.Clear();
            limits = new SkipLimits(guard, network.Record);
            LastSkipTarget = null;
        }

        /// <summary>Install, change or remove this machine's environment independently of the connection.</summary>
        public void SetEnvironment(long? secondsPerDay)
        {
            day = secondsPerDay;
            Observe();
        }

        /// <summary>Raw time with small backward corrections held.</summary>
        public double? Now => state.Now;
        /// <summary>This machine's raw world time: the fixture's world time on the server, or this client's time with its
        /// offset. Null until the machine is admitted.</summary>
        public double? RawNow => state.RawNow;
        /// <summary>Current environment's day length.</summary>
        public long? DayLength => state.DayLength;
        /// <summary>Admitted world's seed.</summary>
        public int? Seed => state.Seed;
        /// <summary>Admitted world's UID.</summary>
        public long? WorldUid => state.WorldUid;
        /// <summary>Whether time and identity are available and the day length is positive.</summary>
        public bool Ready => state.Ready;
        /// <summary>Fires on <see cref="Update"/> when combined readiness changes. A server restart delivers false to the
        /// server's handlers and then starts a new session without them: subscribe again after the restart.</summary>
        public event Action<bool> ReadyChanged
        {
            add => state.Readiness.Add(value);
            remove => state.Readiness.Remove(value);
        }
        /// <summary>Published times across a reported correction. On the server, handlers do not carry over a server
        /// restart.</summary>
        public event Action<(double Old, double New)> Jumped
        {
            add => state.Jumps.Add(value);
            remove => state.Jumps.Remove(value);
        }
        /// <summary>Register a sleep limit on this machine. As in the game, only the server applies limits.</summary>
        public IDisposable Limit(Source owner, Func<double, double?> latestTarget) => limits.Add(owner, latestTarget);

        /// <summary>The target from the latest <see cref="SkipTarget"/>, after limits. Limits apply only on the server once it
        /// has a time; otherwise this is the proposed target. Inside a callback, it holds the proposed target until that
        /// callback returns. Null after a server restart.</summary>
        public double? LastSkipTarget { get; private set; }
        /// <summary>The server's skip flag on the server, or the received local bed-sleep flag on a client. On a client, null
        /// until it is admitted; on the server, never null.</summary>
        public bool? Active => machine == network.Server ? network.Skipping :
            machine.Connected && machine.HasPeerInfo ? machine.BedSleeping : null;

        /// <summary>Evaluate a proposed target as the server does when a sleep skip starts, and return the result. On a
        /// client, or before the server has a time, the target comes back unchanged. Inside a Volund callback the target also
        /// comes back unchanged; read <see cref="LastSkipTarget"/> after the callback returns.</summary>
        public double SkipTarget(double target)
        {
            Evaluate(target, _ => { });
            return LastSkipTarget.Value;
        }

        internal void Evaluate(double target, Action<double> commit)
        {
            LastSkipTarget = target;
            if (machine == network.Server && RawNow.HasValue)
            {
                var sessionLimits = limits;
                limits.Request(RawNow.Value, target, value =>
                {
                    if (sessionLimits != limits) return;
                    LastSkipTarget = value;
                    commit(value);
                });
            }
        }

        /// <summary>Deliver queued clock events as a library update would, without advancing time. Events from a session
        /// ended by a server restart come first.</summary>
        public void Update()
        {
            while (endedSessions.Count != 0) endedSessions.Dequeue().Deliver();
            state.Deliver();
        }

        internal void Observe()
        {
            bool admitted = machine.Version != 0 && machine.Connected &&
                (machine == network.Server || machine.HasPeerInfo);
            state.Observe(admitted ? (machine == network.Server ? network.WorldTime : machine.ClientSeconds + machine.ClockOffset) : null, admitted ? network.Seed : null,
                admitted ? network.WorldUid : null, day);
        }
    }
}

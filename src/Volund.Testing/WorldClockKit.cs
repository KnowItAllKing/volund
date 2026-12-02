using System;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing
{
    /// <summary>Schedule inputs and sleep limits for one NetKit machine.</summary>
    public sealed class WorldClockKit
    {
        private readonly NetKit network;
        private readonly KitMachine machine;
        private readonly ClockState state;
        private readonly SkipLimits limits;
        private long? day;
        internal WorldClockKit(NetKit network, KitMachine machine, CallbackGuard guard)
        {
            this.network = network;
            this.machine = machine;
            state = new ClockState(guard, network.Record);
            limits = new SkipLimits(guard, network.Record);
        }

        /// <summary>Install, change or remove this machine's environment independently of the connection.</summary>
        public void SetEnvironment(long? secondsPerDay)
        {
            day = secondsPerDay;
            Observe();
        }

        /// <summary>Raw time with small backward corrections held.</summary>
        public double? Now => state.Now;
        /// <summary>Fixture world time with this client's offset.</summary>
        public double? RawNow => state.RawNow;
        /// <summary>Current environment's day length.</summary>
        public long? DayLength => state.DayLength;
        /// <summary>Admitted world's seed.</summary>
        public int? Seed => state.Seed;
        /// <summary>Admitted world's UID.</summary>
        public long? WorldUid => state.WorldUid;
        /// <summary>Whether time and identity are available and the day length is positive.</summary>
        public bool Ready => state.Ready;
        /// <summary>Fires when combined readiness changes.</summary>
        public event Action<bool> ReadyChanged
        {
            add => state.Readiness.Add(value);
            remove => state.Readiness.Remove(value);
        }
        /// <summary>Published times across a reported correction.</summary>
        public event Action<(double Old, double New)> Jumped
        {
            add => state.Jumps.Add(value);
            remove => state.Jumps.Remove(value);
        }
        /// <summary>Register a sleep limit on this machine.</summary>
        public IDisposable Limit(Source owner, Func<double, double?> latestTarget) => limits.Add(owner, latestTarget);

        /// <summary>Apply this machine's limits on the server. Clients keep the supplied target.</summary>
        public double SkipTarget(double target) => machine == network.Server && RawNow.HasValue
            ? limits.Apply(RawNow.Value, target) : target;

        internal void Observe()
        {
            bool admitted = machine.Version != 0 && machine.Connected &&
                (machine == network.Server || machine.Protocol.Supports(network.Server.Peer));
            state.Observe(admitted ? machine.WorldTime : null, admitted ? network.Seed : null,
                admitted ? network.WorldUid : null, day);
            state.Deliver();
        }
    }
}

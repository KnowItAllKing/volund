using System;
using System.Collections.Generic;
using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;

namespace Volund.Testing
{
    public sealed partial class KitMachine
    {
        /// <summary>Register a replicated hold on this machine.</summary>
        public KitBodyHolds Holds { get; private set; }
        internal sealed class HoldWorld : IHoldWorld
        {
            private readonly KitMachine machine;
            private readonly OwnerWorld world;
            internal HoldWorld(KitMachine machine) { this.machine = machine; world = new OwnerWorld(machine); }
            public bool Available => world.Available;
            public double Now => world.Now;
            public long WorldUid => Present(machine.kit.WorldUid);
            public double WorldTime => Present(machine.Clock.RawNow ?? double.NaN);
            public Guid NewId() => world.NewId();
            public long Owner(ObjectKey key) => Present(world.Owner(key));
            public object Loaded(ObjectKey key) => Present(machine.kit.Find(key)?.Loaded(machine));
            public PeerIdentity Identity(long peer) => world.Identity(peer);
            public void Warn(string text) => world.Warn(text);
            public BodyLease Claim(object body, Source source, Func<BodyFrame, float, Vector3> step) =>
                Present(((KitInstance)body).Motion.Claim(source, step, null));
            public byte[] Read(ObjectKey key, string name) =>
                Present(machine.kit.Find(key)?.DataSeenBy(machine, name));
            private T Present<T>(T value) => machine.WorldGone ? throw new InvalidOperationException("No world is loaded.") : value;
            public void Write(object body, string name, byte[] bytes)
            {
                Present(body);
                var instance = (KitInstance)body;
                if (instance.Record.OwnerSeenBy(machine) == machine.Peer && instance.Record.Loaded(machine) == instance)
                    machine.kit.SetData(instance.Record, machine, name, bytes);
            }
            public void Remove(ObjectKey key, Guid id, bool publish, bool confirmAbsence = false)
            {
                Present(key);
                var obj = machine.kit.Find(key);
                if (obj == null) return;
                var bytes = Read(key, HoldNote.Name);
                if (bytes == null && confirmAbsence && publish && obj.OwnerSeenBy(machine) == machine.Peer)
                    machine.kit.PublishFields(obj, machine);
                else if (HoldNote.Id(bytes) == id) machine.kit.RemoveData(obj, machine, HoldNote.Name, publish);
            }
            public void Paid(Guid id) => machine.kit.MonitorPayment(id);
            public void Observed(Guid id, double deadline) => machine.kit.MonitorDeadline(id, deadline);
        }
        internal HoldService OpenHolds(HoldService previous = null) => new HoldService(new HoldWorld(this), Protocol, guard, previous);
        /// <summary>True between <see cref="StopHolds"/> and <see cref="StartHolds"/>.</summary>
        public bool HoldsStopped { get; private set; }
        internal bool WorldGone { get; set; }
        /// <summary>Do what the plugin does when body holds have an outage on this machine alone, as
        /// <c>Volund.TestOutages</c> causes in a game: the hold service closes and delivers its endings, at once outside a
        /// Volund callback, or on a later kit step when called inside one. No other hold work runs on this machine until
        /// <see cref="StartHolds"/>. Other machines carry on.</summary>
        public void StopHolds()
        {
            if (HoldsStopped) return;
            HoldsStopped = true;
            Holds.Service.Close();
            Holds.Service.DeliverEndings();
            kit.Retire(Holds.Service);
        }
        /// <summary>Start body holds afresh on this machine after <see cref="StopHolds"/>, as the plugin does when the
        /// outage ends. Scopes registered before the stop are gone: register them again. Throws
        /// <see cref="InvalidOperationException"/> without a preceding stop.</summary>
        public void StartHolds()
        {
            if (!HoldsStopped) throw new InvalidOperationException("Stop the hold service first.");
            Holds.Restart(this);
            HoldsStopped = false;
        }
    }

    /// <summary>Production hold protocol running against the kit's body claims and transport.</summary>
    public sealed class KitBodyHolds
    {
        internal HoldService Service { get; private set; }
        private readonly KitMachine machine;
        internal KitBodyHolds(KitMachine machine) { this.machine = machine; Service = machine.OpenHolds(); }
        internal void Restart(KitMachine machine) => Service = machine.OpenHolds(Service);
        /// <summary>Register one mechanic for this machine. Throws <see cref="InvalidOperationException"/> while body holds are
        /// stopped on this machine, as <c>BodyHolds.Register</c> does during an outage (there, <c>ServiceUnavailableException</c>).
        /// The rules' properties are read once, here. Throws ArgumentException for an invalid configuration:
        /// ResendSeconds outside 0.2–2, ConfirmSeconds not finite or below its minimum, MaxSeconds outside (0, 60],
        /// PrepareSeconds not finite and positive, MaxPerPayer outside 1–4, or MaxLiveHolds outside 1–512.</summary>
        public BodyHoldScope Register(Source source, BodyHoldRules rules) => machine.HoldsStopped
            ? throw new InvalidOperationException("Body holds are stopped on this machine.")
            : Service.Register(source, rules);
        /// <summary>As <c>BodyHolds.IsClosing</c>, for this machine: true while a disposed scope for the source still drains;
        /// false while body holds are stopped.</summary>
        public bool IsClosing(Source source) => !machine.HoldsStopped && Service.IsClosing(source);
        /// <summary>As <c>BodyHolds.LongestConfirmSeconds</c>, for this machine.</summary>
        public double LongestConfirmSeconds => Service.LongestConfirm;
    }

    public sealed partial class NetKit
    {
        private readonly HashSet<Guid> paidHolds = new HashSet<Guid>();
        private readonly Dictionary<Guid, double> holdDeadlines = new Dictionary<Guid, double>();
        internal void MonitorPayment(Guid id)
        {
            if (!paidHolds.Add(id)) FailObjectInvariant("A hold was paid twice.");
        }
        internal void MonitorDeadline(Guid id, double deadline)
        {
            if (holdDeadlines.TryGetValue(id, out var before) && deadline > before)
                FailObjectInvariant("A hold deadline moved later.");
            holdDeadlines[id] = deadline;
        }
    }
}

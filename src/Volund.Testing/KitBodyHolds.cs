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
            public long WorldUid => machine.kit.WorldUid;
            public double WorldTime => machine.Clock.RawNow ?? double.NaN;
            public Guid NewId() => world.NewId();
            public long Owner(ObjectKey key) => world.Owner(key);
            public object Loaded(ObjectKey key) => machine.kit.Find(key)?.Loaded(machine);
            public PeerIdentity Identity(long peer) => world.Identity(peer);
            public void Warn(string text) => world.Warn(text);
            public BodyLease Claim(object body, Source source, Func<BodyFrame, float, Vector3> step) =>
                ((KitInstance)body).Motion.Claim(source, step, null);
            public byte[] Read(ObjectKey key, string name) =>
                machine.kit.Find(key)?.DataSeenBy(machine).TryGetValue(name, out var bytes) == true ? bytes : null;
            public void Write(object body, string name, byte[] bytes)
            {
                var instance = (KitInstance)body;
                if (instance.Record.OwnerSeenBy(machine) == machine.Peer && instance.Record.Loaded(machine) == instance)
                {
                    instance.Record.DataSeenBy(machine)[name] = (byte[])bytes.Clone();
                    machine.kit.DataChanged(instance.Record, machine);
                }
            }
            public void Remove(ObjectKey key, Guid id, bool publish = true)
            {
                var obj = machine.kit.Find(key);
                if (obj != null && HoldNote.Id(Read(key, HoldNote.Name)) == id && obj.DataSeenBy(machine).Remove(HoldNote.Name) && publish)
                    machine.kit.DataChanged(obj, machine);
            }
            public void Paid(Guid id) => machine.kit.MonitorPayment(id);
            public void Observed(Guid id, double deadline) => machine.kit.MonitorDeadline(id, deadline);
        }
        internal HoldService OpenHolds() => new HoldService(new HoldWorld(this), Protocol, guard);
    }

    /// <summary>Production hold protocol running against the kit's body claims and transport.</summary>
    public sealed class KitBodyHolds
    {
        internal readonly HoldService Service;
        internal KitBodyHolds(KitMachine machine) => Service = machine.OpenHolds();
        internal void InspectRecord(KitObject record, KitMachine on)
        {
            var data = record.DataSeenBy(on);
            if (data.TryGetValue(HoldNote.Name, out var bytes) && !Service.NoteIsLive(record.Key, bytes))
                data.Remove(HoldNote.Name);
        }
        /// <summary>Register one mechanic for this machine.</summary>
        public BodyHoldScope Register(Source source, BodyHoldRules rules) => Service.Register(source, rules);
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

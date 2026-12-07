using System;
using System.IO;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing
{
    public sealed partial class KitMachine
    {
        private sealed class KillWorld : IKillWorld, ICreditHits
        {
            private readonly KitMachine machine;
            internal KillWorld(KitMachine machine) => this.machine = machine;
            public double Now => machine.kit.Elapsed;
            public void Warn(string message) => machine.kit.Record(message);
            public long Player(PeerConnection c) => c.Peer == machine.Peer
                ? machine.kit.DedicatedServer ? 0 : machine.ReportedPlayerId
                : machine.TryIdentify(c, out var who) ? who.ReportedPlayerId : 0;
            public bool Live(OwnerRequest r) => r.Body is KitInstance body && body.Record.OwnerSeenBy(machine) == machine.Peer &&
                ReferenceEquals(body.Record.Loaded(machine), body) && body.Health.Health > 0 && machine.Connected;
            public object Decode(byte[] data, ObjectKey attacker) => BitConverter.ToSingle(data, 4);
            public bool Apply(OwnerRequest r, byte[] data, ObjectKey attacker, CreditTag credit)
            {
                if (!Live(r)) return false;
                var health = ((KitInstance)r.Body).Health;
                health.WorldTime = machine.kit.WorldTime;
                health.HitWithCredit("Undefined", (float)Decode(data, attacker), credit, contributor:attacker);
                return true;
            }
        }
        /// <summary>Owner-reported kills and requested hit gates on this machine.</summary>
        public KitKills Kills { get; private set; }
        private KitKills OpenKills()
        {
            var world = new KillWorld(this);
            var gates = new CreditRequests(world,guard);
            Requests.Router.Register(CreditRequests.Key,gates);
            return new KitKills(new KillDelivery(Protocol, guard, world), gates, Requests);
        }
    }

    /// <summary>Runs the production kill channels and requested-hit gates against simulated bodies.</summary>
    public sealed class KitKills
    {
        internal readonly KillDelivery Delivery;
        private readonly CreditRequests gates;
        private readonly KitOwnerRequests requests;
        internal KitKills(KillDelivery delivery, CreditRequests gates, KitOwnerRequests requests)
        { Delivery = delivery; this.gates = gates; this.requests = requests; }
        internal void Reopen(OwnerRouter router) => router.Register(CreditRequests.Key, gates);
        /// <summary>Owner reports delivered on the server.</summary>
        public event Action<KillReport> Reported
        {
            add => Delivery.Listen(true, value, true);
            remove => Delivery.Listen(true, value, false);
        }
        /// <summary>Server notices delivered to this contributor.</summary>
        public event Action<KillReport> Credited
        {
            add => Delivery.Listen(false, value, true);
            remove => Delivery.Listen(false, value, false);
        }
        /// <summary>Admit requested hits whose credit source has the plugin GUID of <paramref name="key"/>, as in game. Hit is
        /// the proposed generic damage as a boxed float. Unlike the game, registering while owner requests are stopped
        /// (<see cref="KitMachine.StopRequests"/>) succeeds; the game throws then.</summary>
        public IDisposable AcceptCredit(Source key, Func<CreditRequest,string> gate) => gates.Accept(key, gate);
        /// <summary>Ask the target owner to apply generic damage with the requested attribution.</summary>
        public OwnerRequestTicket RequestHit(ObjectKey target, float amount, CreditTag credit, Action<OwnerAnswer> answered)
        {
            if (!credit.Source.IsValid || float.IsNaN(amount) || float.IsInfinity(amount))
                return requests.Router.Refuse("Invalid hit or credit source", answered);
            if (!credit.Fits) return requests.Router.Refuse(CreditRequests.CreditTooLarge, answered);
            return requests.Send(CreditRequests.Key, target, CreditRequests.Encode(credit, HitBytes(amount)), 5, answered);
        }

        internal static byte[] HitBytes(float amount)
        {
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write(1u); w.Write(amount); w.Write((short)0); w.Write((byte)0);
            for (int i = 0; i < 6; i++) w.Write(0f);
            w.Write(0); w.Write((short)0); w.Write((char)ushort.MaxValue); w.Write(0f);
            w.Write((short)0); w.Write((byte)0); w.Write((byte)0);
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write((short)0);
            return stream.ToArray();
        }
    }
}

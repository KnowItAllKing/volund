using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing
{
    /// <summary>Protocol versions for mixed-version fixtures. Zero models a missing plugin.</summary>
    public sealed class NetKitOptions
    {
        /// <summary>World generation seed, independent of the link fault seed.</summary>
        public int WorldSeed { get; set; }
        /// <summary>World identity reported by the server.</summary>
        public long WorldUid { get; set; } = 1;
        /// <summary>Server version.</summary>
        public int ServerVersion { get; set; } = PeerProtocol.Version;
        /// <summary>Per-client versions, in client order. Unspecified clients use the production version.</summary>
        public IReadOnlyList<int> ClientVersions { get; set; } = Array.Empty<int>();
    }

    /// <summary>Controls for one direction of a direct connection. Durations are in seconds.</summary>
    public sealed class KitLink
    {
        private readonly Action<KitLink> discard;
        private bool disconnected;
        internal KitLink(Action<KitLink> discard) => this.discard = discard;
        /// <summary>Base transit time.</summary>
        public double Delay { get; set; }
        /// <summary>Maximum random additional delay, preserving FIFO.</summary>
        public double Jitter { get; set; }
        /// <summary>Drop probability from zero to one.</summary>
        public double Loss { get; set; }
        /// <summary>Independent additional delay window that permits overtaking.</summary>
        public double Reorder { get; set; }
        /// <summary>Probability of an additional copy.</summary>
        public double Duplicate { get; set; }
        /// <summary>Disconnect this direction and discard in-flight packets, including held packets.</summary>
        public bool Disconnected
        {
            get => disconnected;
            set
            {
                if (value && !disconnected)
                {
                    discard(this);
                    LastArrival = 0;
                }
                disconnected = value;
            }
        }
        internal double LastArrival;
        internal bool Held;
        /// <summary>Hold in-flight and new traffic until release.</summary>
        public void Hold() => Held = true;
        /// <summary>Allow held traffic to arrive on the next eligible step.</summary>
        public void Release() => Held = false;
    }

    /// <summary>One endpoint running the production peer protocol.</summary>
    public sealed class KitMachine
    {
        private sealed class Adapter : IPeerTransport
        {
            private readonly KitMachine machine;
            internal Adapter(KitMachine machine) { this.machine = machine; }
            public double Now => machine.kit.Elapsed;
            public bool Available => machine.Version != 0;
            public bool Transmit(long peer, byte[] frame)
            {
                machine.kit.Transmit(machine, peer, frame);
                return machine.Connected;
            }
            public bool Admin(long peer) => machine.IsAdmin(peer);
            public void Warn(string message) => machine.kit.Record("warning " + message);
        }

        private readonly NetKit kit;
        private readonly CallbackGuard guard;
        internal readonly PeerProtocol Protocol;
        internal readonly int Version;
        internal KitMachine(NetKit kit, long peer, int version)
        {
            this.kit = kit;
            Peer = peer;
            PlayerId = 1000 + peer;
            PlatformUser = GamePlatformUser = "account-" + peer.ToString(CultureInfo.InvariantCulture);
            if (version < 0) throw new ArgumentOutOfRangeException(nameof(version));
            Version = version;
            guard = new CallbackGuard(kit.Record);
            Protocol = new PeerProtocol(new Adapter(this), guard, version);
            Clock = new WorldClockKit(kit, this, guard);
        }
        /// <summary>Current connection ID.</summary>
        public long Peer { get; internal set; }
        /// <summary>Reported character-file identity.</summary>
        public long PlayerId { get; }
        /// <summary>Reported character key for this login.</summary>
        public ObjectKey Character => new ObjectKey(Peer, 1);
        /// <summary>Socket-bound identity. Set empty for a reported-only backend.</summary>
        public string PlatformUser { get; set; }
        /// <summary>ID used by the game's lists.</summary>
        public string GamePlatformUser { get; set; }
        /// <summary>Whether the platform accepted the ticket-check request.</summary>
        public bool TicketAccepted { get; set; } = true;
        /// <summary>Server-side fixture admin list.</summary>
        public ISet<string> AdminList { get; } = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Direct peers that announced a matching version.</summary>
        public IReadOnlyList<long> Ready => Protocol.Ready;
        /// <summary>True while the endpoint has joined this world.</summary>
        public bool Connected { get; internal set; }
        /// <summary>Offset from the fixture world clock.</summary>
        public double ClockOffset
        {
            get => clockOffset;
            set { clockOffset = value; Clock.Observe(); }
        }
        private double clockOffset;
        /// <summary>This machine's world clock and sleep limits.</summary>
        public WorldClockKit Clock { get; }
        /// <summary>Time observed on this machine.</summary>
        public double WorldTime => kit.WorldTime + (this == kit.Server ? 0 : ClockOffset);
        /// <summary>Server-side frames dropped by the rate limiter.</summary>
        public long RateDrops => Protocol.RateDrops;

        /// <summary>Open a channel and monitor callback guard entry.</summary>
        public Channel Open(Source source, int maxBytes, Action<ChannelMessage> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            return Protocol.Open(source, maxBytes, message =>
            {
                kit.CheckGuard(guard);
                handler(message);
            });
        }

        /// <summary>Obtain a connected client's identity on the server.</summary>
        public bool TryIdentify(long peer, out PeerIdentity identity)
        {
            var other = kit.Clients.FirstOrDefault(c => c.Connected && c.Peer == peer);
            if (this != kit.Server || other == null) { identity = default; return false; }
            identity = new PeerIdentity(peer, other.PlatformUser, other.GamePlatformUser,
                other.TicketAccepted, other.PlayerId, other.Character);
            return true;
        }

        /// <summary>Check the server's list using the game's ID for this connection.</summary>
        public bool IsAdmin(long peer) => this == kit.Server &&
            (peer == Peer || (TryIdentify(peer, out var who) && AdminList.Contains(who.GamePlatformUser)));

        /// <summary>Request an admin answer for this connection.</summary>
        public void AskAdmin(Action<bool?> answered)
        {
            if (answered == null) throw new ArgumentNullException(nameof(answered));
            Protocol.AskAdmin(value => { kit.CheckGuard(guard); answered(value); });
        }
    }

    /// <summary>One world server and a fixed set of client machines with deterministic link faults.</summary>
    public sealed class NetKit
    {
        private sealed class Packet
        {
            internal double At;
            internal long Order;
            internal KitMachine From, To;
            internal KitLink Link;
            internal byte[] Frame;
        }
        private readonly Dictionary<(KitMachine, KitMachine), KitLink> links = new Dictionary<(KitMachine, KitMachine), KitLink>();
        private readonly List<Packet> pending = new List<Packet>();
        private readonly List<string> trace = new List<string>();
        private uint random;
        private long nextPeer = 1, order;
        private bool guardViolation;
        internal double Elapsed;
        /// <summary>World server.</summary>
        public KitMachine Server { get; }
        /// <summary>Client machines in creation order.</summary>
        public IReadOnlyList<KitMachine> Clients { get; }
        /// <summary>Schedule seed shared with admitted clients.</summary>
        public int Seed { get; }
        /// <summary>Current world identity.</summary>
        public long WorldUid { get; }
        /// <summary>Server world time.</summary>
        public double WorldTime { get; private set; }
        /// <summary>Timestamped transport events and frame bytes in delivery order.</summary>
        public IReadOnlyList<string> Trace => trace.AsReadOnly();

        /// <summary>Create and connect all clients. Step the kit to exchange version announcements.</summary>
        public NetKit(int clients, int seed = 1, NetKitOptions options = null)
        {
            if (clients < 0) throw new ArgumentOutOfRangeException(nameof(clients));
            options ??= new NetKitOptions();
            Seed = options.WorldSeed;
            WorldUid = options.WorldUid;
            random = unchecked((uint)seed);
            Server = new KitMachine(this, nextPeer, options.ServerVersion) { Connected = true };
            Server.Clock.Observe();
            Server.Protocol.Local = Server.Protocol.Server = Server.Peer;
            var machines = new List<KitMachine>();
            Clients = machines.AsReadOnly();
            for (int i = 0; i < clients; i++)
            {
                int version = i < options.ClientVersions.Count ? options.ClientVersions[i] : PeerProtocol.Version;
                var client = new KitMachine(this, ++nextPeer, version);
                machines.Add(client);
                links.Add((Server, client), new KitLink(Discard));
                links.Add((client, Server), new KitLink(Discard));
                Connect(client);
            }
        }

        private void Discard(KitLink link) => pending.RemoveAll(packet => packet.Link == link);

        internal void CheckGuard(CallbackGuard guard) { if (!guard.InCallback) guardViolation = true; }
        internal void Record(string detail) => trace.Add(Elapsed.ToString("R", CultureInfo.InvariantCulture) + " " + detail);
        /// <summary>Get the link for one direct direction.</summary>
        public KitLink Link(KitMachine from, KitMachine to) => links[(from, to)];
        /// <summary>Move world time independently of transport deadlines.</summary>
        public void JumpWorldTime(double seconds)
        {
            WorldTime += seconds;
            ObserveClocks();
        }

        private void ObserveClocks()
        {
            Server.Clock.Observe();
            foreach (var client in Clients) client.Clock.Observe();
        }

        /// <summary>Disconnect a client and discard all traffic belonging to this connection.</summary>
        public void Disconnect(KitMachine client)
        {
            var link = Link(Server, client);
            if (!client.Connected) return;
            client.Connected = false;
            pending.RemoveAll(p => p.From == client || p.To == client);
            link.LastArrival = Link(client, Server).LastArrival = 0;
            Server.Protocol.Disconnect(client.Peer);
            client.Protocol.Reset();
            client.Clock.SetEnvironment(null);
        }

        /// <summary>Reconnect with the current identity.</summary>
        public void Connect(KitMachine client)
        {
            _ = Link(Server, client);
            if (client.Connected) return;
            client.Connected = true;
            client.Protocol.Local = client.Peer;
            client.Protocol.Server = Server.Peer;
            if (Server.Version != 0) Server.Protocol.Connect(client.Peer);
            if (client.Version != 0) client.Protocol.Connect(Server.Peer);
        }

        /// <summary>Start a fresh connection and character key for the same account and player.</summary>
        public void Relog(KitMachine client)
        {
            Disconnect(client);
            client.Peer = ++nextPeer;
            Connect(client);
        }

        private double Draw()
        {
            random = unchecked(random * 1664525u + 1013904223u);
            return random / 4294967296d;
        }

        internal void Transmit(KitMachine from, long peer, byte[] frame)
        {
            var to = peer == Server.Peer ? Server : Clients.FirstOrDefault(c => c.Peer == peer);
            if (to == null || !from.Connected || !to.Connected) return;
            var link = Link(from, to);
            string route = FormattableString.Invariant($"{from.Peer}>{peer} {Convert.ToBase64String(frame)}");
            if (link.Disconnected || Draw() < link.Loss) { Record("drop " + route); return; }
            Record("send " + route);
            int copies = Draw() < link.Duplicate ? 2 : 1;
            for (int i = 0; i < copies; i++)
            {
                link.LastArrival = Math.Max(link.LastArrival, Elapsed + link.Delay + link.Jitter * Draw());
                pending.Add(new Packet { At = link.LastArrival + link.Reorder * Draw(), Order = order++,
                    Link = link, From = from, To = to, Frame = frame });
            }
        }

        /// <summary>Advance transport time, deliver due frames, then run one update per machine.</summary>
        public void Step(float seconds = .02f)
        {
            if (!(seconds > 0) || float.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            WorldTime += seconds;
            Elapsed += seconds;
            var due = pending.Where(p => !p.Link.Held && p.At <= Elapsed).OrderBy(p => p.At).ThenBy(p => p.Order).ToArray();
            foreach (var p in due)
            {
                if (!pending.Remove(p) || p.Link.Disconnected || p.To.Version == 0) continue;
                Record(FormattableString.Invariant($"receive {p.From.Peer}>{p.To.Peer} {Convert.ToBase64String(p.Frame)}"));
                if (p.To.Protocol.Admit(p.From.Peer, p.Frame.Length)) p.To.Protocol.Receive(p.From.Peer, p.Frame);
            }
            Server.Protocol.Update();
            foreach (var client in Clients) client.Protocol.Update();
            ObserveClocks();
            if (guardViolation) throw new InvalidOperationException("A handler ran outside the callback guard.");
        }

        /// <summary>Advance by default steps until the condition holds or the deadline passes.</summary>
        public bool RunUntil(Func<bool> done, float timeoutSeconds)
        {
            double end = Elapsed + timeoutSeconds;
            while (!done() && Elapsed < end) Step();
            return done();
        }
    }
}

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
        /// <summary>Register the client first to exercise the reverse handshake race.</summary>
        public bool ClientRegistersFirst { get; set; }
        /// <summary>Server version.</summary>
        public int ServerVersion { get; set; } = PeerProtocol.Version;
        /// <summary>Per-client versions, in client order. Unspecified clients use the production version.</summary>
        public IReadOnlyList<int> ClientVersions { get; set; } = Array.Empty<int>();
        /// <summary>Total simulated world-sync bytes queued for each joining client (0 keeps the fixed-queue mode).</summary>
        public int JoinSyncBytes { get; set; }
        /// <summary>Outbound server-to-client socket drain rate in bytes per second when <see cref="JoinSyncBytes"/> is positive.</summary>
        public double QueueDrainBytesPerSecond { get; set; } = 153600;
    }

    /// <summary>One deterministic transport or diagnostic event.</summary>
    public sealed class KitTrace
    {
        internal KitTrace(double time, string kind, long from, long to, string data)
        { Time = time; Kind = kind; From = from; To = to; Data = data; }
        /// <summary>Monotonic transport time.</summary>
        public double Time { get; }
        /// <summary>Event name.</summary>
        public string Kind { get; }
        /// <summary>Origin peer or zero for a diagnostic.</summary>
        public long From { get; }
        /// <summary>Destination or zero for a diagnostic.</summary>
        public long To { get; }
        /// <summary>Base64 frame or diagnostic text.</summary>
        public string Data { get; }
        /// <inheritdoc/>
        public override string ToString() => FormattableString.Invariant($"{Time:R} {Kind} {From}>{To} {Data}");
    }

    /// <summary>Controls for one direction of a direct connection. Durations are in seconds.</summary>
    public sealed class KitLink
    {
        private readonly Action<KitLink> discard;
        private bool disconnected;
        internal KitLink(Action<KitLink> discard) => this.discard = discard;
        /// <summary>World-sync refill ceiling matching ZDOMan.SendZDOs (10,240 bytes).</summary>
        public const int SyncRefillTarget = 10240;
        /// <summary>World-sync refill threshold matching ZDOMan.SendZDOs (8,192 bytes).</summary>
        public const int SyncRefillThreshold = 8192;
        private int syncBacklogBytes;
        private double drainBytesPerSecond, drainRemainder;
        /// <summary>Bytes of simulated background traffic already queued on this outbound socket.</summary>
        public int QueuedBytes { get; set; }
        /// <summary>Remaining world-sync bytes to refill into this link's queue (0 disables refill).</summary>
        public int SyncBacklogBytes
        {
            get => syncBacklogBytes;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                syncBacklogBytes = value;
            }
        }
        /// <summary>Outbound socket drain rate in bytes per second when positive (0 keeps fixed <see cref="QueuedBytes"/>).</summary>
        public double DrainBytesPerSecond
        {
            get => drainBytesPerSecond;
            set
            {
                if (!double.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                drainBytesPerSecond = value;
            }
        }
        /// <summary>Start simulated world-sync refill on this link: refills <see cref="QueuedBytes"/> to 10,240 whenever
        /// it is at or below 8,192 while draining at <paramref name="drainBytesPerSecond"/>.</summary>
        public void StartSyncRefill(int backlogBytes, double drainBytesPerSecond = 153600)
        {
            if (backlogBytes < 0) throw new ArgumentOutOfRangeException(nameof(backlogBytes));
            if (!double.IsFinite(drainBytesPerSecond) || drainBytesPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(drainBytesPerSecond));
            syncBacklogBytes = backlogBytes;
            this.drainBytesPerSecond = drainBytesPerSecond;
            drainRemainder = 0;
            RefillSync();
        }
        internal void ResetQueue()
        {
            if (drainBytesPerSecond > 0 || syncBacklogBytes > 0)
            {
                syncBacklogBytes = 0;
                QueuedBytes = 0;
                drainRemainder = 0;
            }
        }
        internal void RefillSync()
        {
            if (syncBacklogBytes <= 0 || QueuedBytes > SyncRefillThreshold) return;
            int add = Math.Min(syncBacklogBytes, SyncRefillTarget - QueuedBytes);
            QueuedBytes += add;
            syncBacklogBytes -= add;
        }
        internal void AdvanceQueue(float seconds)
        {
            if (drainBytesPerSecond <= 0 && syncBacklogBytes <= 0) return;
            RefillSync();
            if (drainBytesPerSecond <= 0) return;
            double drain = drainBytesPerSecond * seconds + drainRemainder;
            while (drain >= 1 && (QueuedBytes > 0 || syncBacklogBytes > 0))
            {
                RefillSync();
                if (QueuedBytes <= 0) { drain = 0; break; }
                if (syncBacklogBytes > 0 && QueuedBytes > SyncRefillThreshold)
                {
                    int toThreshold = QueuedBytes - SyncRefillThreshold;
                    int take = (int)Math.Min(Math.Floor(drain), toThreshold);
                    if (take <= 0) break;
                    QueuedBytes -= take;
                    drain -= take;
                    RefillSync();
                }
                else
                {
                    int take = (int)Math.Min(Math.Floor(drain), QueuedBytes);
                    if (take <= 0) break;
                    QueuedBytes -= take;
                    drain -= take;
                    if (QueuedBytes == 0) drain = 0;
                    break;
                }
            }
            RefillSync();
            drainRemainder = QueuedBytes > 0 || syncBacklogBytes > 0 ? drain : 0;
        }
        internal int QueueReads { get; set; }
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
    public sealed partial class KitMachine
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
            public int QueuedBytes(long peer)
            {
                var client = machine.kit.Clients.FirstOrDefault(c => c.Connected && c.Peer == peer);
                if (client == null) return 0;
                var link = machine.kit.Link(machine, client);
                link.QueueReads++;
                return link.QueuedBytes;
            }
            public bool Admin(long peer) => machine == machine.kit.Server && machine.RemoteAdmin(peer);
            public bool HostAdmin() => machine == machine.kit.Server;
            public void Warn(string message) => machine.kit.Record("warning " + message);
        }

        private readonly NetKit kit;
        private readonly CallbackGuard guard;
        internal CallbackGuard Guard => guard;
        internal PeerProtocol Protocol { get; private set; }
        internal readonly int Version;
        internal KitMachine(NetKit kit, long peer, int version)
        {
            this.kit = kit;
            fixtureId = peer;
            Peer = peer;
            ReportedPlayerId = 1000 + peer;
            PlatformUser = ReportedPlatformUser = "account-" + peer.ToString(CultureInfo.InvariantCulture);
            if (version < 0) throw new ArgumentOutOfRangeException(nameof(version));
            Version = version;
            guard = new CallbackGuard(kit.Record);
            Protocol = new PeerProtocol(new Adapter(this), guard, version);
            Requests = new KitOwnerRequests(this);
            Kills = OpenKills();
            Clock = new WorldClockKit(kit, this, guard);
            Holds = new KitBodyHolds(this);
        }
        internal void RestartProtocol()
        {
            ForgetHealthMemory();
            Kills.Delivery.Dispose();
            Requests.Router.Close();
            Protocol.Shutdown();
            kit.Retire(Protocol);
            Holds.Service.ResetSession();
            kit.Retire(Holds.Service);
            Protocol = new PeerProtocol(new Adapter(this), guard, Version);
            Requests = new KitOwnerRequests(this);
            Holds = new KitBodyHolds(this);
            Kills = OpenKills();
        }
        /// <summary>Matching direct connections joining on this machine's update.</summary>
        public event Action<PeerConnection> Joined
        {
            add => Protocol.Listen(true, value, true);
            remove => Protocol.Listen(true, value, false);
        }
        /// <summary>Matching direct connections leaving on this machine's update.</summary>
        public event Action<PeerConnection> Left
        {
            add => Protocol.Listen(false, value, true);
            remove => Protocol.Listen(false, value, false);
        }
        /// <summary>Excess relays dropped for their destinations.</summary>
        public long RelayDrops => Protocol.RelayDrops;
        /// <summary>Direct server-to-client sends refused for outbound socket queue room or kept bounds.</summary>
        public long QueueRefusals => Protocol.QueueRefusals;
        /// <summary>Kept server-to-client frames dropped before transmission.</summary>
        public long KeptDrops => Protocol.KeptDrops;
        /// <summary>Consumer warnings withheld by the log limit.</summary>
        public long SuppressedWarnings => Protocol.SuppressedWarnings;
        /// <summary>Current connection ID.</summary>
        public long Peer { get; internal set; }
        /// <summary>Reported character-file identity.</summary>
        public long ReportedPlayerId { get; set; }
        internal bool HasPeerInfo;
        internal double ClientSeconds;
        internal bool BedSleeping;
        internal double LastClockArrival;
        internal uint Login { get; set; }
        internal long JoinOrder { get; set; }
        /// <summary>Reported character key for this login.</summary>
        public ObjectKey ReportedCharacter => new ObjectKey(Peer, Login);
        /// <summary>Socket-bound identity. Set empty for a reported-only backend.</summary>
        public string PlatformUser { get; set; }
        /// <summary>ID used by the game's lists.</summary>
        public string ReportedPlatformUser { get; set; }
        /// <summary>Transport backend represented by this fixture.</summary>
        public PeerBackend Backend { get; set; } = PeerBackend.Steam;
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
        /// <summary>Fixture server time plus the configured offset. Clock.RawNow models received game time.</summary>
        public double WorldTime => kit.WorldTime + (this == kit.Server ? 0 : ClockOffset);
        /// <summary>Server-side frames dropped by the rate limiter.</summary>
        public long RateDrops => Protocol.RateDrops;

        /// <summary>Open a channel and monitor callback guard entry.</summary>
        public Channel Open(Source source, int maxBytes, Action<ChannelMessage> handler) =>
            Open(source, maxBytes, handler, null);

        /// <summary>Open a channel with optional kept-send settings and monitor callback guard entry.</summary>
        public Channel Open(Source source, int maxBytes, Action<ChannelMessage> handler, ChannelOptions options)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            var onDropped = options?.OnDropped;
            ChannelOptions guarded = options == null ? null : new ChannelOptions
            {
                KeepSeconds = options.KeepSeconds,
                OnDropped = onDropped == null ? null : drop =>
                {
                    kit.CheckGuard(guard);
                    onDropped(drop);
                }
            };
            return Protocol.Open(source, maxBytes, message =>
            {
                kit.CheckGuard(guard);
                handler(message);
            }, guarded);
        }

        /// <summary>Obtain a connected client's identity on the server.</summary>
        public bool TryIdentify(long peer, out PeerIdentity identity)
        {
            var other = kit.Clients.FirstOrDefault(c => c.Connected && c.Peer == peer);
            if (this != kit.Server || other == null) { identity = default; return false; }
            identity = new PeerIdentity(peer, other.PlatformUser, other.ReportedPlatformUser,
                other.Backend, other.ReportedPlayerId, other.ReportedCharacter);
            return true;
        }

        /// <summary>Read identity only for this live connection generation.</summary>
        public bool TryIdentify(PeerConnection connection, out PeerIdentity identity)
        {
            identity = default;
            return Protocol.IsCurrent(connection) && TryIdentify(connection.Peer, out identity);
        }

        /// <summary>Check the server's list using the game's ID for this connection. While <see cref="AdminListGuarded"/>
        /// is false every remote answer is false. The server's own ID answers true only on a listen host.</summary>
        public bool IsAdmin(long peer) => this == kit.Server && (peer == Peer ? !kit.DedicatedServer : RemoteAdmin(peer));
        /// <summary>The admin answer for this connection while it is current: the server's own handle answers for the
        /// server, a remote handle for that connection only.</summary>
        public bool IsAdmin(PeerConnection connection) => this == kit.Server &&
            (Protocol.IsLocalHandle(connection) || Protocol.IsCurrent(connection) && connection.Peer != Peer && RemoteAdmin(connection.Peer));
        internal bool RemoteAdmin(long peer) => Volund.Net.AdminAnswers.Decide(false, AdminListGuarded,
            TryIdentify(peer, out var who) && AdminList.Contains(who.ReportedPlatformUser));

        /// <summary>Whether the server's <c>admin-list-guard</c> service is usable (default true). Set false to model a
        /// server whose guard did not install: its list may then hold entries a client sent it.</summary>
        public bool AdminListGuarded { get; set; } = true;

        /// <summary>Request an admin answer for this connection.</summary>
        public void AskAdmin(Action<bool?> answered)
        {
            if (answered == null) throw new ArgumentNullException(nameof(answered));
            Protocol.AskAdmin(value => { kit.CheckGuard(guard); answered(value); });
        }
    }

    /// <summary>One world server and a fixed set of client machines with deterministic link faults.</summary>
    public sealed partial class NetKit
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
        private readonly List<(KitMachine Client, double At, double? Time, bool? Sleeping)> clockPackets =
            new List<(KitMachine, double, double?, bool?)>();
        private double nextClockSend = 2;
        private uint clockRandom;
        private double skipSpeed, skipTarget;
        private long skipNumber;
        private bool bedSkip;
        internal bool Skipping { get; private set; }

        /// <summary>Start a server sleep skip. Step the kit to walk the clock. Command skips omit the bed notifications.</summary>
        public void StartSleepSkip(double target, bool fromBed = true)
        {
            if (!double.IsFinite(target) || target < WorldTime) throw new ArgumentOutOfRangeException(nameof(target));
            skipSpeed = (target - WorldTime) / 12;
            bedSkip = fromBed;
            long number = ++skipNumber;
            skipTarget = target;
            Server.Clock.Evaluate(target, limited => { if (number == skipNumber) skipTarget = limited; });
            Skipping = true;
            if (bedSkip) BroadcastClock(null, true);
        }

        private void BroadcastClock(double? seconds, bool? sleeping)
        {
            foreach (var c in Clients)
            {
                var link = Link(Server, c);
                if (!c.HasPeerInfo || link.Disconnected) continue;
                clockRandom = unchecked(clockRandom * 1664525u + 1013904223u);
                c.LastClockArrival = Math.Max(c.LastClockArrival, Elapsed + link.Delay + link.Jitter * (clockRandom / 4294967296d));
                clockPackets.Add((c, c.LastClockArrival, seconds, sleeping));
            }
        }

        private void AdvanceClocks(float seconds)
        {
            WorldTime += seconds;
            if (Skipping)
            {
                double target = skipTarget;
                WorldTime = Math.Min(WorldTime + seconds * skipSpeed, target);
                if (WorldTime >= target)
                {
                    Skipping = false;
                    if (bedSkip) BroadcastClock(null, false);
                }
            }
            foreach (var c in Clients)
                if (c.HasPeerInfo) c.ClientSeconds += seconds;
            if (Elapsed >= nextClockSend)
            {
                BroadcastClock(WorldTime, null);
                nextClockSend = Elapsed + 2;
            }
            for (int i = 0; i < clockPackets.Count;)
            {
                var packet = clockPackets[i];
                var c = packet.Client;
                var link = Link(Server, c);
                if (packet.At > Elapsed || link.Held) { i++; continue; }
                clockPackets.RemoveAt(i);
                if (link.Disconnected) continue;
                c.Clock.Observe();
                if (packet.Time.HasValue) c.ClientSeconds = packet.Time.Value;
                if (packet.Sleeping.HasValue) c.BedSleeping = packet.Sleeping.Value;
                c.Clock.Observe();
            }
        }

        private readonly List<Packet> pending = new List<Packet>();
        private readonly List<KitTrace> trace = new List<KitTrace>();
        private readonly HashSet<(KitMachine, KitMachine)> registered = new HashSet<(KitMachine, KitMachine)>();
        private readonly List<KitMachine> joining = new List<KitMachine>();
        private readonly List<PeerProtocol> retired = new List<PeerProtocol>();
        private readonly List<HoldService> retiredHolds = new();
        private readonly bool clientFirst;
        private readonly int joinSyncBytes;
        private readonly double queueDrainBytesPerSecond;
        internal void Retire(PeerProtocol protocol) => retired.Add(protocol);
        internal void Retire(HoldService service)
        {
            if (service.HasEndings) retiredHolds.Add(service);
        }
        /// <summary>Register fresh server services here after a restart, before connections rejoin.</summary>
        public event Action<KitMachine> ServerStarted;
        /// <summary>Save, then restart the server protocol and reconnect the clients that were online. World time continues
        /// from the save.</summary>
        public void RestartServer()
        {
            SaveWorld();
            RestartFromSave();
        }

        private void RestartFromSave()
        {
            var online = Clients.Where(c => c.Connected).ToArray();
            foreach (var c in online) Disconnect(c);
            Server.CloseRecordScopes();
            Skipping = false;
            skipNumber++;
            LoadClock();
            Server.Clock.Restart();
            nextClockSend = Elapsed + 2;
            Server.RestartProtocol();
            Server.Peer = ++nextPeer;
            RestartObjects();
            LoadRecords();
            Server.Protocol.Local = Server.Protocol.Server = Server.Peer;
            ServerStarted?.Invoke(Server);
            Server.Clock.Observe();
            foreach (var c in online) Connect(c);
        }
        private uint random;
        private long nextPeer = 1, order, joinOrder;
        private bool guardViolation;
        internal double Elapsed;
        /// <summary>World server.</summary>
        public KitMachine Server { get; }
        /// <summary>Client machines in creation order.</summary>
        public IReadOnlyList<KitMachine> Clients { get; }
        /// <summary>Schedule seed shared with admitted clients.</summary>
        public int Seed { get; }
        /// <summary>Current world identity. <see cref="SwitchWorld"/> changes it.</summary>
        public long WorldUid { get; private set; }
        /// <summary>Server world time.</summary>
        public double WorldTime { get; private set; }
        /// <summary>Timestamped transport events and frame bytes in delivery order.</summary>
        public IReadOnlyList<KitTrace> Trace => trace.AsReadOnly();

        /// <summary>Create and connect all clients. Step the kit to exchange version announcements.</summary>
        public NetKit(int clients, int seed = 1, NetKitOptions options = null)
        {
            if (clients < 0) throw new ArgumentOutOfRangeException(nameof(clients));
            options ??= new NetKitOptions();
            DedicatedServer = clients > 0;
            Seed = options.WorldSeed;
            WorldUid = options.WorldUid;
            clientFirst = options.ClientRegistersFirst;
            if (options.JoinSyncBytes < 0) throw new ArgumentOutOfRangeException(nameof(options), "JoinSyncBytes cannot be negative.");
            if (options.JoinSyncBytes > 0 && (!double.IsFinite(options.QueueDrainBytesPerSecond) || options.QueueDrainBytesPerSecond <= 0))
                throw new ArgumentOutOfRangeException(nameof(options), "QueueDrainBytesPerSecond must be finite and positive.");
            joinSyncBytes = options.JoinSyncBytes;
            queueDrainBytesPerSecond = options.QueueDrainBytesPerSecond;
            clockRandom = random = unchecked((uint)seed);
            Server = new KitMachine(this, nextPeer, options.ServerVersion) { Connected = true };
            // Dedicated Game.FixedUpdate, line 674, pins the reference position outside the world.
            if (DedicatedServer) Server.ReferencePosition = new System.Numerics.Vector3(1000000, 0, 1000000);
            Server.Clock.Observe();
            Server.Protocol.Local = Server.Protocol.Server = Server.Peer;
            var machines = new List<KitMachine>();
            Clients = machines.AsReadOnly();
            vehicles = new Vehicles(this);
            LoadRecords();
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

        private void Discard(KitLink link)
        {
            pending.RemoveAll(packet => packet.Link == link);
            foreach (var update in updates.Where(u => Link(u.From, u.To) == link)) update.InTransit = false;
            clockPackets.RemoveAll(packet => Link(Server, packet.Client) == link);
        }

        internal void CheckGuard(CallbackGuard guard) { if (!guard.InCallback) guardViolation = true; }
        internal void Record(string detail) => trace.Add(new KitTrace(Elapsed, "warning", 0, 0, detail));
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
            clockPackets.RemoveAll(p => p.Client == client);
            client.BedSleeping = false;
            client.LastClockArrival = 0;
            client.HasPeerInfo = false;
            client.Connected = false;
            client.ForgetHealthMemory();
            foreach (var record in objects.Values.Where(o => o.Loaded(client) != null).ToArray()) Unload(client, record);
            // ZDOMan.RemoveOrphanNonPersistentZDOS: client 1458-1470, dedicated 1441-1453.
            foreach (var record in objects.Values.Where(o => !o.Persistent && o.OwnerSeenBy(Server) != Server.Peer &&
                !Clients.Any(c => c.Connected && c.Peer == o.OwnerSeenBy(Server))).ToArray()) DestroyRecord(record);
            updates.RemoveAll(u => u.From == client || u.To == client);
            foreach (var record in objects.Values)
            {
                record.Views.Remove(client);
                record.ReceivedSummaryExpiry.Remove(client);
            }
            joining.Remove(client);
            registered.Remove((Server, client));
            registered.Remove((client, Server));
            pending.RemoveAll(p => p.From == client || p.To == client);
            link.ResetQueue();
            link.LastArrival = Link(client, Server).LastArrival = 0;
            Server.Protocol.Disconnect(client.Peer);
            client.Protocol.Reset();
            client.Clock.SetEnvironment(null);
        }

        /// <summary>Reconnect with the current identity.</summary>
        public void Connect(KitMachine client)
        {
            var down = Link(Server, client);
            if (client.Connected) return;
            if (client.Peer == Server.Peer || Clients.Any(c => c.Connected && c.Peer == client.Peer))
                throw new ArgumentException("Peer ID already connected.");
            if (joinSyncBytes > 0)
            {
                down.QueuedBytes = 0;
                down.StartSyncRefill(joinSyncBytes, queueDrainBytesPerSecond);
            }
            foreach (var record in objects.Values) QueueOwner(record, Server, client);
            client.Login++;
            client.JoinOrder = ++joinOrder;
            client.Connected = true;
            client.Protocol.Local = client.Peer;
            client.Protocol.Server = Server.Peer;
            if (clientFirst) Register(client, Server);
            else Register(Server, client);
            joining.Add(client);
        }

        private void Register(KitMachine endpoint, KitMachine remote)
        {
            if (endpoint.Version == 0) return;
            registered.Add((endpoint, remote));
            endpoint.Protocol.Connect(remote.Peer);
        }

        /// <summary>Start a fresh connection and character key for the same account and player.</summary>
        public void Relog(KitMachine client)
        {
            Disconnect(client);
            client.Peer = ++nextPeer;
            Connect(client);
        }

        /// <summary>Reconnect this account under a specified unused peer ID.</summary>
        public void Relog(KitMachine client, long peer)
        {
            if (peer == 0 || peer == Server.Peer || Clients.Any(c => c != client && c.Connected && c.Peer == peer))
                throw new ArgumentException("Expected a nonzero, unused peer ID.", nameof(peer));
            Disconnect(client);
            client.Peer = peer;
            nextPeer = Math.Max(nextPeer, peer);
            Connect(client);
        }

        private double Draw()
        {
            random = unchecked(random * 1664525u + 1013904223u);
            return random / 4294967296d;
        }

        internal void Transmit(KitMachine from, long peer, byte[] frame)
        {
            var to = peer == Server.Peer ? Server : Clients.FirstOrDefault(c => c.Connected && c.Peer == peer);
            if (to == null || !from.Connected || !to.Connected) return;
            var link = Link(from, to);
            string data = Convert.ToBase64String(frame);
            if (!link.Disconnected && from == Server && link.DrainBytesPerSecond > 0)
                link.QueuedBytes += frame.Length + PeerProtocol.SocketOverhead;
            if (link.Disconnected || Draw() < link.Loss) { trace.Add(new KitTrace(Elapsed, "drop", from.Peer, peer, data)); return; }
            trace.Add(new KitTrace(Elapsed, "send", from.Peer, peer, data));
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
            StepTransport(seconds);
            Server.TickRecords();
            foreach (var client in Clients) client.TickRecords();
            Server.Kills.Delivery.Update();
            foreach (var client in Clients) client.Kills.Delivery.Update();
            Server.Requests.Router.Update();
            foreach (var client in Clients) client.Requests.Router.Update();
            ObserveClocks();
            Server.Clock.Update();
            foreach (var c in Clients) c.Clock.Update();
            Server.Holds.Service.Update();
            foreach (var client in Clients) client.Holds.Service.Update();
            foreach (var old in retiredHolds.ToArray())
            {
                old.DeliverEndings();
                if (!old.HasEndings) retiredHolds.Remove(old);
            }
            TickBodies(seconds);
            if (objectViolation != null) throw new InvalidOperationException(objectViolation);
            if (guardViolation) throw new InvalidOperationException("A handler ran outside the callback guard.");
        }

        // Let a replacement connection finish its handshake before the next service update.
        internal void StepTransport(float seconds = .02f)
        {
            if (!(seconds > 0) || float.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            Elapsed += seconds;
            AdvanceClocks(seconds);
            foreach (var client in Clients)
                if (client.Connected) Link(Server, client).AdvanceQueue(seconds);
            StepObjects(seconds);
            var due = pending.Where(p => !p.Link.Held && p.At <= Elapsed).OrderBy(p => p.At).ThenBy(p => p.Order).ToArray();
            foreach (var p in due)
            {
                if (!pending.Remove(p) || p.Link.Disconnected || p.To.Version == 0) continue;
                if (!registered.Contains((p.To, p.From))) continue;
                trace.Add(new KitTrace(Elapsed, "receive", p.From.Peer, p.To.Peer, Convert.ToBase64String(p.Frame)));
                if (p.To.Protocol.Admit(p.From.Peer, p.Frame.Length)) p.To.Protocol.Receive(p.From.Peer, p.Frame);
            }
            foreach (var c in joining.ToArray())
            {
                c.HasPeerInfo = true;
                c.ClientSeconds = WorldTime;
                if (clientFirst) Register(Server, c);
                else Register(c, Server);
                joining.Remove(c);
            }
            foreach (var old in retired.ToArray()) { retired.Remove(old); old.Update(); }
            Server.Protocol.Update();
            foreach (var client in Clients) client.Protocol.Update();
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

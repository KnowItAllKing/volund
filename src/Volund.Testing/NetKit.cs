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
        /// <summary>Total simulated world-sync object bytes queued for each joining client (0 keeps the fixed-queue mode).
        /// The default figures model a small test world; a join into a large base may be 1 to 3 MB, an unmeasured estimate.</summary>
        public int JoinSyncBytes { get; set; }
        /// <summary>Outbound server-to-client send rate in bytes per second when <see cref="JoinSyncBytes"/> or
        /// <see cref="JoinRoutedBytes"/> is positive. The default is the rate the game fixes for Steam (153,600 B/s).</summary>
        public double QueueDrainBytesPerSecond { get; set; } = 153600;
        /// <summary>How world sync refills the queue. The default is the game's rule.</summary>
        public SyncRefillMode SyncRefill { get; set; } = SyncRefillMode.Game;
        /// <summary>Bytes the server queues to each joining client at once, ignoring the queue, as routed messages do
        /// (game RPCs and mods' join-time messages; 0.1 to 1 MB for a large modded server is an unmeasured estimate).</summary>
        public int JoinRoutedBytes { get; set; }
        /// <summary>Game mode: the server's frame time in seconds (default 0.02, 50 fps). World sync runs once per frame.
        /// Step the kit by this time so the library updates once per server frame, as it does in the game.</summary>
        public double SyncFrameSeconds { get; set; } = 0.02;
        /// <summary>Game mode: peers on the server, which world sync visits one per frame. Zero or fewer than the kit's
        /// connected clients means the connected clients; extra peers stand for players without a kit machine.</summary>
        public int SyncPeers { get; set; }
        /// <summary>Game mode: bytes of one serialized world object. A sync package may pass its room by one object.</summary>
        public int SyncObjectBytes { get; set; } = 300;
        /// <summary>Game mode: seconds from a byte leaving the server to its acknowledgement (default 0.1). Server-to-client
        /// frames also arrive no earlier than half of it after they leave the socket.</summary>
        public double RoundTripSeconds { get; set; } = 0.1;
        /// <summary>Game mode: maximum random extra seconds added to each acknowledgement (default 0.02). Acknowledgements
        /// stay in send order.</summary>
        public double RoundTripJitterSeconds { get; set; } = 0.02;
        /// <summary>Game mode: run the library's update before world sync's check in the same frame. The game sets no order
        /// between ZNet.Update and the plugin's Update. The default (false) lets the check go first, the harsher order:
        /// with very regular acknowledgements the queue can then fall below the library's cap only in check frames.</summary>
        public bool LibraryUpdatesFirst { get; set; }
    }

    /// <summary>How the kit refills a joining client's server socket queue with simulated world sync.</summary>
    public enum SyncRefillMode
    {
        /// <summary>The game's rule, the default. World sync checks each peer once per send cycle and sends only while the
        /// queue is at or below 8,192 bytes; Steam counts sent bytes until they are acknowledged. Between checks the queue
        /// drains, and library frames pass in those gaps.</summary>
        Game,
        /// <summary>Harsher than the game, for routine use beside <see cref="Game"/>: the queue is refilled to 10,240 bytes
        /// the instant it reaches 8,192 and drains with no acknowledgement delay, so no server-to-client frame finds room
        /// until the whole sync has drained. It finds code that assumes a send goes through; the game mode gives the
        /// timing a consumer can expect.</summary>
        Instant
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
        private readonly NetKit kit;
        private readonly Action<KitLink> discard;
        private bool disconnected;
        internal KitLink(NetKit kit, Action<KitLink> discard, uint seed)
        {
            this.kit = kit;
            this.discard = discard;
            ackRandom = seed;
        }
        /// <summary>World-sync refill ceiling matching ZDOMan.SendZDOs (10,240 bytes).</summary>
        public const int SyncRefillTarget = 10240;
        /// <summary>World-sync refill threshold matching ZDOMan.SendZDOs (8,192 bytes).</summary>
        public const int SyncRefillThreshold = 8192;
        /// <summary>Least room under 10,240 bytes for which ZDOMan.SendZDOs sends (2,048 bytes).</summary>
        public const int SyncMinimumRoom = 2048;
        private int syncBacklogBytes, queuedBytes;
        private double drainBytesPerSecond, drainRemainder;
        /// <summary>Bytes queued on this outbound socket. In the game mode with a send rate these are bytes not yet
        /// acknowledged; setting it replaces the socket's contents with that many unsent bytes.</summary>
        public int QueuedBytes
        {
            get => queuedBytes;
            set
            {
                queuedBytes = value;
                if (Game) ResetSocket();
            }
        }
        /// <summary>World-sync checks of this link made while it had backlog (game mode).</summary>
        public long SyncChecks { get; private set; }
        /// <summary>World-sync packages sent on this link (game mode).</summary>
        public long SyncPackages { get; private set; }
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
        /// <summary>Outbound socket send rate in bytes per second when positive (0 keeps fixed <see cref="QueuedBytes"/>).
        /// In the game mode bytes leave the queue only when acknowledged, after they are sent at this rate.</summary>
        public double DrainBytesPerSecond
        {
            get => drainBytesPerSecond;
            set
            {
                if (!double.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                drainBytesPerSecond = value;
            }
        }
        /// <summary>Start simulated world sync on this link with the kit's <see cref="NetKitOptions.SyncRefill"/> mode. In
        /// the game mode the sync sends its first package at its next check of this peer; in the instant mode it
        /// refills <see cref="QueuedBytes"/> to 10,240 at once and whenever it is at or below 8,192.</summary>
        public void StartSyncRefill(int backlogBytes, double drainBytesPerSecond = 153600)
        {
            if (backlogBytes < 0) throw new ArgumentOutOfRangeException(nameof(backlogBytes));
            if (!double.IsFinite(drainBytesPerSecond) || drainBytesPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(drainBytesPerSecond));
            syncBacklogBytes = backlogBytes;
            this.drainBytesPerSecond = drainBytesPerSecond;
            drainRemainder = 0;
            if (!Game) RefillSync();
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

        // Game mode. Valheim 1.0.32; line numbers are client decompile / dedicated server decompile.
        // ZSteamSocket.GetSendQueueSize (342 / 346) adds m_cbSentUnackedReliable (357 / 361): a sent byte stays in the
        // queue until acknowledged. RegisterGlobalCallbacks (79, 82-83 / 79, 82-83) fixes SendRateMin and SendRateMax
        // at 153,600 B/s.
        private const int PacketBytes = 1200;
        private readonly Queue<(double At, int Bytes)> unsent = new Queue<(double, int)>();
        private readonly Queue<(double At, int Bytes)> unacked = new Queue<(double, int)>();
        private int unsentHeadSent;
        private long unsentBytes;
        private double wireFree, lastAck;
        private uint ackRandom;
        private bool Game => kit.SyncMode == SyncRefillMode.Game;

        private void ResetSocket()
        {
            unsent.Clear();
            unacked.Clear();
            unsentHeadSent = 0;
            unsentBytes = 0;
            wireFree = lastAck = kit.Elapsed;
            if (queuedBytes > 0) Enqueue(kit.Elapsed, queuedBytes, counted: true);
        }

        private void Enqueue(double at, int bytes, bool counted = false)
        {
            if (!counted) queuedBytes += bytes;
            unsent.Enqueue((at, bytes));
            unsentBytes += bytes;
        }

        // Adds bytes the server sent on this socket. Returns the earliest arrival time for a frame in the game mode.
        internal double AddSent(int bytes)
        {
            if (!Game)
            {
                QueuedBytes += bytes;
                return 0;
            }
            double now = kit.Elapsed;
            Enqueue(now, bytes);
            if (drainBytesPerSecond <= 0) return 0;
            return Math.Max(wireFree, now) + unsentBytes / drainBytesPerSecond + kit.RoundTrip / 2;
        }

        // Sends unsent bytes at the send rate in packets and removes acknowledged ones, up to the given kit time.
        internal void AdvanceSocket(double now)
        {
            if (!Game || drainBytesPerSecond <= 0) return;
            while (unsent.Count > 0)
            {
                var head = unsent.Peek();
                double start = Math.Max(wireFree, head.At);
                if (start > now) break;
                int part = Math.Min(PacketBytes, head.Bytes - unsentHeadSent);
                wireFree = start + part / drainBytesPerSecond;
                unsentHeadSent += part;
                unsentBytes -= part;
                if (unsentHeadSent >= head.Bytes) { unsent.Dequeue(); unsentHeadSent = 0; }
                ackRandom = unchecked(ackRandom * 1664525u + 1013904223u);
                lastAck = Math.Max(lastAck, wireFree + kit.RoundTrip + kit.RoundTripJitter * (ackRandom / 4294967296d));
                unacked.Enqueue((lastAck, part));
            }
            while (unacked.Count > 0 && unacked.Peek().At <= now) queuedBytes -= unacked.Dequeue().Bytes;
        }

        // ZDOMan.SendZDOs (1060-1126 / 1043-1109), called with flush false.
        internal void SyncCheck(double at)
        {
            // CreateSyncList finds nothing to send once the backlog is gone (1073-1076 / 1056-1059).
            if (syncBacklogBytes <= 0) return;
            SyncChecks++;
            // No send above 10,240 bytes (1063 / 1046), nor with less than 2,048 bytes of room (1067-1068 / 1050-1051):
            // so a send only at or below 8,192.
            if (queuedBytes > SyncRefillTarget) return;
            int room = SyncRefillTarget - queuedBytes;
            if (room < SyncMinimumRoom) return;
            // The package starts with the invalid-sector count (4 bytes) and writes objects while its size is at most
            // the room, testing before each object (1099 / 1082): it can pass the room by one whole object. Then the
            // terminating ZDOID (12 bytes) and the RPC's method hash and package length (8 bytes, ZRpc.Invoke).
            int size = 4, taken = 0;
            while (size <= room && taken < syncBacklogBytes)
            {
                int item = Math.Min(kit.SyncObjectBytes, syncBacklogBytes - taken);
                size += item;
                taken += item;
            }
            syncBacklogBytes -= taken;
            SyncPackages++;
            // m_rpc.Invoke("ZDOData") (1123 / 1106) queues the package on the socket.
            Enqueue(at, size + 12 + 8);
        }

        internal void RefillSync()
        {
            if (syncBacklogBytes <= 0 || QueuedBytes > SyncRefillThreshold) return;
            int add = Math.Min(syncBacklogBytes, SyncRefillTarget - QueuedBytes);
            QueuedBytes += add;
            syncBacklogBytes -= add;
        }
        // The instant mode: refills the moment the queue reaches 8,192 and drains with no acknowledgement delay.
        internal void AdvanceQueue(float seconds)
        {
            if (Game || drainBytesPerSecond <= 0 && syncBacklogBytes <= 0) return;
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
        private sealed class Adapter : IPeerTransport, IPeerIdentities
        {
            public bool Identify(long peer, out PeerIdentity who) => machine.TryIdentify(peer, out who);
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
            playerId = 1000 + peer;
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
            HoldsStopped = RequestsStopped = false;
            RecordsStopped = false;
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
        /// <summary>On the server, as <c>Peers.IdentityChanged</c>: a ready client's <see cref="TryIdentify(PeerConnection, out PeerIdentity)"/>
        /// read once a second and raised on this machine's update when it differs from the last one raised, nothing for a
        /// connection until its player ID has been non-zero once. Here the player ID changes as the client's character
        /// arrives, respawns (<see cref="NetKit.Respawn"/>) or relogs.</summary>
        public event Action<PeerConnection, PeerIdentity> IdentityChanged
        {
            add => Protocol.ListenIdentity(value, true);
            remove => Protocol.ListenIdentity(value, false);
        }
        /// <summary>Excess relays dropped for their destinations.</summary>
        public long RelayDrops => Protocol.RelayDrops;
        /// <summary>Direct server-to-client sends refused for outbound socket queue room or kept bounds.</summary>
        public long QueueRefusals => Protocol.QueueRefusals;
        /// <summary>Kept server-to-client frames dropped before transmission. A frame replaced by its replace key is
        /// not counted.</summary>
        public long KeptDrops => Protocol.KeptDrops;
        /// <summary>Kept server-to-client frames later handed to the transport. A frame sent at once is not counted.</summary>
        public long KeptSent => Protocol.KeptSent;
        /// <summary>This machine's counters as <c>Peers.Counters</c> reports them in the game.</summary>
        public PeerChannelCounters Counters => Protocol.Counters;
        /// <summary>The part of <see cref="KeptDrops"/> that was the library's own replies (record, latch and hold answers).</summary>
        public long LibraryKeptDrops => Protocol.LibraryKeptDrops;
        /// <summary>The part of <see cref="KeptSent"/> that was the library's own replies.</summary>
        public long LibraryKeptSent => Protocol.LibraryKeptSent;
        /// <summary>Consumer warnings withheld by the log limit.</summary>
        public long SuppressedWarnings => Protocol.SuppressedWarnings;
        /// <summary>Current connection ID.</summary>
        public long Peer { get; internal set; }
        /// <summary>The player ID this client's character carries: the game writes it from the character file onto the
        /// character (Player.SetPlayerID). The server reads it from that character once it arrives, after
        /// <see cref="NetKit.CharacterDelay"/>; before then it identifies this client with player ID 0. Setting it while
        /// connected is a new character, as <see cref="NetKit.Respawn"/> is.</summary>
        public long ReportedPlayerId
        {
            get => playerId;
            set
            {
                playerId = value;
                if (Connected && this != kit.Server) kit.Respawn(this);
            }
        }
        private long playerId;
        /// <summary>The player ID on this client's character as the server has it: 0 while it has none.</summary>
        public long ServerCharacterPlayerId { get; internal set; }
        internal double CharacterDue = double.PositiveInfinity;
        internal bool CharacterGone;
        internal long PlayerIdCall;
        /// <summary>Send the game's "PlayerID" call on this connection, which no 1.0.32 client sends. The server keeps the
        /// value until this connection ends and never reads it: the identity is unchanged.</summary>
        public void SendPlayerIdCall(long id)
        {
            if (!Connected || this == kit.Server) throw new InvalidOperationException("Only a connected client sends PlayerID.");
            PlayerIdCall = id;
        }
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
        /// <summary>Direct peers that announced a matching version. On a client this is the server alone.</summary>
        public IReadOnlyList<long> Ready => Protocol.Ready;
        /// <summary>True when this machine may send to <paramref name="peer"/> now: itself; a direct peer that announced a
        /// matching version; on a client, another client only once the server has told it that client joined, which takes
        /// a round trip after both are ready on the server. A client-to-client send before then returns
        /// <see cref="SendResult.NoPeerSupport"/>, as in a game.</summary>
        public bool Knows(long peer) => Protocol.TryConnection(peer, out _);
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
            var onSent = options?.OnSent;
            ChannelOptions guarded = options == null ? null : new ChannelOptions
            {
                KeepSeconds = options.KeepSeconds,
                OnDropped = onDropped == null ? null : drop =>
                {
                    kit.CheckGuard(guard);
                    onDropped(drop);
                },
                OnSent = onSent == null ? null : done =>
                {
                    kit.CheckGuard(guard);
                    onSent(done);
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
            // PeerNetwork.Identify: the player ID on the character this connection owns, else 0.
            identity = new PeerIdentity(peer, other.PlatformUser, other.ReportedPlatformUser,
                other.Backend, other.ServerCharacterPlayerId, other.ReportedCharacter);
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
        private readonly int joinSyncBytes, joinRoutedBytes;
        private readonly double queueDrainBytesPerSecond;
        internal SyncRefillMode SyncMode { get; }
        internal double RoundTrip { get; }
        internal double RoundTripJitter { get; }
        internal int SyncObjectBytes { get; }
        private readonly double syncFrameSeconds;
        private readonly int syncPeers;
        private readonly bool libraryFirst;
        private double syncCarry, deferredFrame = -1;
        // The server's hook before the object sync's per-peer check (PeerNetwork.BeforeObjectSync in the game).
        private readonly ObjectSyncFlush syncFlush = new ObjectSyncFlush(null);
        private static readonly Func<KitMachine, long> SyncPeerOf = client => client.Peer;
        // Tests switch the hook off to show the lock-out it prevents.
        internal bool SyncFlushOff { get; set; }
        private float syncTimer;
        private int nextSyncPeer = -1;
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
            // The process ends: kept frames go with the session, as PeerNetwork.Stop -> PeerProtocol.Shutdown -> Reset
            // drops them in the game, before the clients' connections are seen to close.
            Server.Protocol.DropAllKept(KeptDropReason.SessionEnded);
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
            if (options.JoinRoutedBytes < 0) throw new ArgumentOutOfRangeException(nameof(options), "JoinRoutedBytes cannot be negative.");
            if ((options.JoinSyncBytes > 0 || options.JoinRoutedBytes > 0) &&
                (!double.IsFinite(options.QueueDrainBytesPerSecond) || options.QueueDrainBytesPerSecond <= 0))
                throw new ArgumentOutOfRangeException(nameof(options), "QueueDrainBytesPerSecond must be finite and positive.");
            if (options.SyncRefill != SyncRefillMode.Game && options.SyncRefill != SyncRefillMode.Instant)
                throw new ArgumentOutOfRangeException(nameof(options), "SyncRefill is not a defined mode.");
            if (!double.IsFinite(options.SyncFrameSeconds) || options.SyncFrameSeconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "SyncFrameSeconds must be finite and positive.");
            if (options.SyncPeers < 0) throw new ArgumentOutOfRangeException(nameof(options), "SyncPeers cannot be negative.");
            if (options.SyncObjectBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), "SyncObjectBytes must be positive.");
            if (!double.IsFinite(options.RoundTripSeconds) || options.RoundTripSeconds < 0)
                throw new ArgumentOutOfRangeException(nameof(options), "RoundTripSeconds must be finite and not negative.");
            if (!double.IsFinite(options.RoundTripJitterSeconds) || options.RoundTripJitterSeconds < 0)
                throw new ArgumentOutOfRangeException(nameof(options), "RoundTripJitterSeconds must be finite and not negative.");
            joinSyncBytes = options.JoinSyncBytes;
            joinRoutedBytes = options.JoinRoutedBytes;
            queueDrainBytesPerSecond = options.QueueDrainBytesPerSecond;
            SyncMode = options.SyncRefill;
            syncFrameSeconds = options.SyncFrameSeconds;
            syncPeers = options.SyncPeers;
            libraryFirst = options.LibraryUpdatesFirst;
            SyncObjectBytes = options.SyncObjectBytes;
            RoundTrip = options.RoundTripSeconds;
            RoundTripJitter = options.RoundTripJitterSeconds;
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
                links.Add((Server, client), new KitLink(this, Discard, unchecked((uint)seed * 2654435761u + (uint)i * 2u + 1u)));
                links.Add((client, Server), new KitLink(this, Discard, unchecked((uint)seed * 2654435761u + (uint)i * 2u + 2u)));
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
            client.ServerCharacterPlayerId = client.PlayerIdCall = 0;
            client.CharacterDue = double.PositiveInfinity;
            client.CharacterGone = false;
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
            if (joinSyncBytes > 0 || joinRoutedBytes > 0)
            {
                down.QueuedBytes = 0;
                down.StartSyncRefill(joinSyncBytes, queueDrainBytesPerSecond);
                // ZRoutedRpc.RouteRPC and ZRpc.Invoke queue on the socket with no size check.
                if (joinRoutedBytes > 0) down.AddSent(joinRoutedBytes);
            }
            foreach (var record in objects.Values) QueueOwner(record, Server, client);
            client.Login++;
            client.JoinOrder = ++joinOrder;
            client.Connected = true;
            client.CharacterDue = Elapsed + CharacterDelay;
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

        /// <summary>Seconds from a client joining, or respawning, until its character reaches the server (default 0.1). The
        /// game spawns the character once the client has loaded its area, seconds after joining, and the server receives
        /// it in a later world sync (Game.SpawnPlayer, ZDOMan.SendZDOs). Until then the server identifies the connection
        /// with player ID 0. It arrives only while the client-to-server link is neither held nor disconnected. May be
        /// infinite.</summary>
        public double CharacterDelay
        {
            get => characterDelay;
            set
            {
                if (double.IsNaN(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                characterDelay = value;
            }
        }
        private double characterDelay = .1;

        /// <summary>The client destroys its character and spawns a new one (Game._RequestRespawn): the server has no
        /// character for it, so player ID 0, until the new one arrives after <see cref="CharacterDelay"/>. Both travel on
        /// the client-to-server link: while it is held the server keeps the old character.</summary>
        public void Respawn(KitMachine client)
        {
            if (client == null || !Clients.Contains(client)) throw new ArgumentException("Expected a client of this world.", nameof(client));
            if (!client.Connected) return;
            if (Link(client, Server).Held) client.CharacterGone = true;
            else client.ServerCharacterPlayerId = 0;
            client.CharacterDue = Elapsed + CharacterDelay;
        }

        /// <summary>Step until the server has this client's character (at most <paramref name="timeoutSeconds"/>).</summary>
        public bool RunUntilServerHasCharacter(KitMachine client, float timeoutSeconds = 2)
        {
            if (client == null || !Clients.Contains(client)) throw new ArgumentException("Expected a client of this world.", nameof(client));
            return RunUntil(() => HasCharacter(client), timeoutSeconds);
        }

        /// <summary>Step until the server has every connected client's character (at most <paramref name="timeoutSeconds"/>).</summary>
        public bool RunUntilServerHasCharacters(float timeoutSeconds = 2) =>
            RunUntil(() => Clients.All(c => !c.Connected || HasCharacter(c)), timeoutSeconds);

        private static bool HasCharacter(KitMachine client) => client.Connected && !client.CharacterGone &&
            client.CharacterDue == double.PositiveInfinity && client.ServerCharacterPlayerId == client.ReportedPlayerId;

        private void ArriveCharacters()
        {
            foreach (var client in Clients)
            {
                if (!client.Connected || !client.CharacterGone && client.CharacterDue > Elapsed) continue;
                var up = Link(client, Server);
                if (up.Held || up.Disconnected) continue;
                if (client.CharacterGone) client.ServerCharacterPlayerId = 0;
                client.CharacterGone = false;
                if (client.CharacterDue > Elapsed) continue;
                client.ServerCharacterPlayerId = client.ReportedPlayerId;
                client.CharacterDue = double.PositiveInfinity;
            }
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
            double wire = 0;
            if (!link.Disconnected && from == Server && link.DrainBytesPerSecond > 0)
                wire = link.AddSent(frame.Length + PeerProtocol.SocketOverhead);
            if (link.Disconnected || Draw() < link.Loss) { trace.Add(new KitTrace(Elapsed, "drop", from.Peer, peer, data)); return; }
            trace.Add(new KitTrace(Elapsed, "send", from.Peer, peer, data));
            int copies = Draw() < link.Duplicate ? 2 : 1;
            for (int i = 0; i < copies; i++)
            {
                link.LastArrival = Math.Max(Math.Max(link.LastArrival, wire), Elapsed + link.Delay + link.Jitter * Draw());
                pending.Add(new Packet { At = link.LastArrival + link.Reorder * Draw(), Order = order++,
                    Link = link, From = from, To = to, Frame = frame });
            }
        }

        /// <summary>Advance transport time, deliver due frames, then run one update per machine.</summary>
        public void Step(float seconds = .02f)
        {
            Server.RejectedBeforeStep = Server.Rejected.Count;
            foreach (var client in Clients) client.RejectedBeforeStep = client.Rejected.Count;
            StepTransport(seconds);
            Server.TickRecords();
            foreach (var client in Clients) client.TickRecords();
            Server.Kills.Delivery.Update();
            foreach (var client in Clients) client.Kills.Delivery.Update();
            if (!Server.RequestsStopped) Server.Requests.Router.Update();
            foreach (var client in Clients) if (!client.RequestsStopped) client.Requests.Router.Update();
            Server.AnswerRejected();
            foreach (var client in Clients) client.AnswerRejected();
            ObserveClocks();
            Server.Clock.Update();
            foreach (var c in Clients) c.Clock.Update();
            if (!Server.HoldsStopped) Server.Holds.Service.Update();
            foreach (var client in Clients) if (!client.HoldsStopped) client.Holds.Service.Update();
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
            if (SyncMode == SyncRefillMode.Game) AdvanceWorldSync(seconds);
            StepObjects(seconds);
            ArriveCharacters();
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
            if (deferredFrame >= 0)
            {
                SyncFrame(deferredFrame);
                deferredFrame = -1;
            }
        }

        // Runs the server frames that fall in this step, each after the sockets have advanced to its time. The library
        // updates at the end of the step: by default after the frame that ends there, so a check in that frame goes
        // first; with LibraryUpdatesFirst that frame's check runs after the library's update.
        private void AdvanceWorldSync(float seconds)
        {
            syncCarry += seconds;
            while (syncCarry >= syncFrameSeconds * (1 - 1e-3))
            {
                syncCarry -= syncFrameSeconds;
                double at = Elapsed - Math.Max(0, syncCarry);
                foreach (var client in Clients)
                    if (client.Connected) Link(Server, client).AdvanceSocket(at);
                if (libraryFirst && syncCarry < syncFrameSeconds * 1e-3) deferredFrame = at;
                else SyncFrame(at);
            }
            foreach (var client in Clients)
                if (client.Connected) Link(Server, client).AdvanceSocket(Elapsed);
        }

        // ZNet.Update (1248 / 1199) calls ZDOMan.Update (1260 / 1211) every frame, which calls SendZDOToPeers2 (871 / 854).
        // SendZDOToPeers2 (889-914 / 872-897): the timer counts every frame; while no peer is due it waits for the timer to
        // pass 0.05 s (898 / 881, strictly greater), resets it and returns; then it checks one peer per frame in list
        // order. A cycle is the N check frames plus the frames until the timer, counted from its reset, passes 0.05 s:
        // max(3, N + 1) frames at 50 fps.
        private void SyncFrame(double at)
        {
            int real = 0;
            foreach (var client in Clients) if (client.Connected) real++;
            int extra = Math.Max(0, syncPeers - real), count = real + extra;
            if (count == 0) return;
            syncTimer += (float)syncFrameSeconds;
            if (nextSyncPeer < 0)
            {
                if (syncTimer > 0.05f)
                {
                    nextSyncPeer = 0;
                    syncTimer = 0f;
                }
                return;
            }
            // ZDOMan.AddPeer appends, so peers without a kit machine (joined earlier) come first, then clients by join.
            if (nextSyncPeer >= extra && nextSyncPeer < count)
            {
                var client = Clients.Where(c => c.Connected).OrderBy(c => c.JoinOrder).ElementAt(nextSyncPeer - extra);
                // The server's prefix on SendZDOs offers this peer's kept frames first, so they take queue room ahead of
                // the check in the same frame. Only where the kit models the socket (a send rate): a fixed queue does not
                // count sent bytes, so a second flush in the same step would see room the game's queue no longer has.
                var down = Link(Server, client);
                if (!SyncFlushOff && down.DrainBytesPerSecond > 0) syncFlush.Before(Server.Protocol, SyncPeerOf, client);
                down.SyncCheck(at);
            }
            nextSyncPeer++;
            if (nextSyncPeer >= count) nextSyncPeer = -1;
        }

        /// <summary>Advance until <paramref name="from"/> may send to <paramref name="to"/> (<see cref="KitMachine.Knows"/>),
        /// or the deadline passes. Use it before a client-to-client send instead of waiting for <c>Ready</c> on the server.</summary>
        public bool RunUntilKnown(KitMachine from, KitMachine to, float timeoutSeconds = 2)
        {
            if (from == null) throw new ArgumentNullException(nameof(from));
            if (to == null) throw new ArgumentNullException(nameof(to));
            return RunUntil(() => from.Knows(to.Peer), timeoutSeconds);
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

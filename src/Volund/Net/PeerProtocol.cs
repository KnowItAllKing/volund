using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Volund.Control;

namespace Volund.Net
{
    internal interface IPeerTransport
    {
        double Now { get; }
        bool Available { get; }
        bool Transmit(long peer, byte[] frame);
        // A remote connection's admin answer; never the local machine's.
        bool Admin(long peer);
        // Whether this machine, as the world's server, answers for itself.
        bool HostAdmin();
        int QueuedBytes(long peer);
        void Warn(string error);
    }

    // Optional on a transport: the server's view of a ready remote connection, as Peers.TryIdentify gives it.
    internal interface IPeerIdentities
    {
        bool Identify(long peer, out PeerIdentity who);
    }

    internal static class AdminAnswers
    {
        // A remote connection counts as an admin only while the admin-list guard is usable: an unguarded server may hold
        // a list a client sent it. The host's own answer does not depend on the list.
        internal static bool Decide(bool hostItself, bool guarded, bool listed) => hostItself || (guarded && listed);
    }

    internal sealed class PeerProtocol
    {
        internal const int Version = 2, MaxPayload = 8192;
        private const int Header = 11, MaxKey = 512;
        private const int ReplyReserveFrames = 16, ReplyReserveBytes = 8192;
        // Before the object sync's check of a peer, consumer frames may take at most this many bytes per second of that
        // peer's queue room (with this burst, and one frame of debt); library replies are bounded by their reserve. The
        // per-frame flush from the library's update is not limited by it. In the kit's model a consumer flooding a kept
        // channel lengthens a join's sync by 3 to 7% with it, 19 to 28% without (SyncFlushTests).
        internal const int SyncFlushBytesPerSecond = 2048, SyncFlushBurst = 4096;
        // The game sends world sync to a peer only while its socket queue is below 10,240 bytes. A library frame waits
        // when the queue plus the frame would pass 8,128 bytes (64 reserved for the direct RPC envelope), so library
        // traffic never leaves world sync less than 2,112 bytes per send round, and while it holds the queue there world
        // sync gets no more than that. The library yields: it returns RateLimited rather than queue further.
        internal const int SocketOverhead = 64;
        internal const int QueueLimit = 8192 - SocketOverhead;
        internal const int MaxFrame = Header + MaxKey + MaxPayload + 8;
        private enum Kind : byte { Hello, Ack, Data, Relay, Delivered, Ask, Answer, Joined, Left }
        private sealed class KeptFrame
        {
            internal Channel Channel;
            internal PeerConnection Connection;
            internal byte[] Payload;
            internal int Size;
            internal double KeptAt, Deadline;
            internal bool LibraryReply;
            internal string ReplaceKey;
            internal object Tag;
        }
        private sealed class Link
        {
            internal int? Version;
            internal long Generation;
            internal List<KeptFrame> Kept;
            internal int KeptBytes;
            internal int ReplyFrames, ReplyBytes;
            internal double SyncAllowance = SyncFlushBurst, SyncAllowanceAt = double.NaN;

            internal void RefillSyncAllowance(double now)
            {
                if (!double.IsNaN(SyncAllowanceAt) && now > SyncAllowanceAt)
                    SyncAllowance = Math.Min(SyncFlushBurst, SyncAllowance + (now - SyncAllowanceAt) * SyncFlushBytesPerSecond);
                SyncAllowanceAt = now;
            }
            // Room to keep one more frame, counting a frame it would replace as gone. Library replies use their own
            // reserve; a consumer frame needs room in the connection's budget and in its channel's share of it.
            internal bool HasKeepRoom(int size, bool libraryReply, Channel channel = null, KeptFrame replacing = null)
            {
                if (libraryReply) return ReplyFrames < ReplyReserveFrames && ReplyBytes + size <= ReplyReserveBytes;
                int freed = replacing?.Size ?? 0, freedFrames = replacing == null ? 0 : 1;
                if ((Kept?.Count ?? 0) - ReplyFrames - freedFrames >= ChannelOptions.MaxKeptFramesPerConnection ||
                    KeptBytes - freed + size > ChannelOptions.MaxKeptBytesPerConnection) return false;
                if (channel == null || Kept == null) return true;
                int frames = 0, bytes = 0;
                for (int i = 0; i < Kept.Count; i++)
                {
                    var item = Kept[i];
                    if (item.LibraryReply || !ReferenceEquals(item.Channel, channel) || ReferenceEquals(item, replacing)) continue;
                    frames++;
                    bytes += item.Size;
                }
                return frames < ChannelOptions.MaxKeptFramesPerChannel && bytes + size <= ChannelOptions.MaxKeptBytesPerChannel;
            }

            internal KeptFrame FindKept(Channel channel, string replaceKey)
            {
                if (Kept == null || replaceKey == null) return null;
                for (int i = 0; i < Kept.Count; i++)
                {
                    var item = Kept[i];
                    if (ReferenceEquals(item.Channel, channel) && item.ReplaceKey == replaceKey) return item;
                }
                return null;
            }

            internal void AddKept(KeptFrame item)
            {
                Kept ??= new List<KeptFrame>();
                Kept.Add(item);
                item.Channel.KeptNow++;
                if (item.LibraryReply)
                {
                    ReplyFrames++;
                    ReplyBytes += item.Size;
                }
                else KeptBytes += item.Size;
            }

            internal void RemoveKept(int index)
            {
                var item = Kept[index];
                Kept.RemoveAt(index);
                item.Channel.KeptNow--;
                if (item.LibraryReply)
                {
                    ReplyFrames--;
                    ReplyBytes -= item.Size;
                }
                else KeptBytes -= item.Size;
            }

            internal bool HasKeptFor(Channel channel, KeptFrame except = null)
            {
                if (Kept == null) return false;
                for (int i = 0; i < Kept.Count; i++)
                    if (ReferenceEquals(Kept[i].Channel, channel) && !ReferenceEquals(Kept[i], except)) return true;
                return false;
            }
            private const int RelayFrameLimit = 100, RelayByteLimit = 16384;
            private readonly Queue<(double Time, int Size, long Sender)> Relays = new Queue<(double, int, long)>();
            private int relayBytes;
            // A sender's first relay to this destination in a trailing second passes both the destination's totals and
            // its own share, so a frame the queue limit admits is never refused by the share alone, however many
            // clients are ready. Later frames in that second need room in both. A destination can therefore receive
            // one frame per ready sender beyond its totals each second.
            internal bool Relay(double now, int size, long senderGeneration, int readySenders)
            {
                while (Relays.Count > 0 && Relays.Peek().Time <= now - 1) relayBytes -= Relays.Dequeue().Size;
                int frames = 0, bytes = 0;
                foreach (var entry in Relays)
                {
                    if (entry.Sender != senderGeneration) continue;
                    frames++;
                    bytes += entry.Size;
                }
                if (frames != 0 && (Relays.Count >= RelayFrameLimit || size > RelayByteLimit - relayBytes ||
                    frames >= RelayFrameLimit / readySenders || bytes + size > RelayByteLimit / readySenders)) return false;
                Relays.Enqueue((now, size, senderGeneration));
                relayBytes += size;
                return true;
            }
            internal readonly Queue<(double Time, int Size)> Recent = new Queue<(double, int)>();
            internal int Bytes;

            internal bool Admit(double now, int size)
            {
                while (Recent.Count > 0 && Recent.Peek().Time <= now - 1)
                    Bytes -= Recent.Dequeue().Size;
                if (Recent.Count >= 200 || size > 65536 - Bytes) return false;
                Recent.Enqueue((now, size));
                Bytes += size;
                return true;
            }
        }

        private Link loopback = new Link();
        private long nextDelivery, session;
        private static readonly Encoding KeyEncoding = new UTF8Encoding(false, true);
        private readonly IPeerTransport transport;
        private readonly CallbackGuard guard;
        private readonly int version;
        private readonly Dictionary<long, Link> links = new Dictionary<long, Link>();
        private readonly Dictionary<long, long> members = new Dictionary<long, long>();
        // A callback may close and reopen a source before deferred changes are applied.
        private readonly Dictionary<string, Channel> registrations = new Dictionary<string, Channel>();
        private readonly Dictionary<string, Channel> channels = new Dictionary<string, Channel>();
        private readonly Dictionary<long, (double Deadline, long Session, ConsumerAction<bool?> Callback)> queries =
            new Dictionary<long, (double, long, ConsumerAction<bool?>)>();
        private readonly Queue<(long Order, Channel Channel, long Hop, ChannelMessage Message)> inbox =
            new Queue<(long, Channel, long, ChannelMessage)>();
        // Drop and sent notices for kept frames, in the order they happened, raised on the next update.
        private readonly Queue<(Channel Channel, bool Sent, KeptSendDrop Drop, KeptSendSent Done)> notices =
            new Queue<(Channel, bool, KeptSendDrop, KeptSendSent)>();
        private readonly HashSet<Channel> blockedChannels = new HashSet<Channel>();
        private int keptTotal;
        internal int KeptCount => keptTotal;
        internal int ChannelCount => registrations.Count;
        private long nextQuery, generation;
        private readonly object scope = new object();
        private readonly Dictionary<long, PeerConnection> indirect = new Dictionary<long, PeerConnection>();
        private PeerConnection Handle(long peer, long serial) => new PeerConnection(peer, serial, scope);
        internal bool IsLocalHandle(PeerConnection connection) => ReferenceEquals(connection.Scope, scope) &&
            Local != 0 && Server != 0 && connection.Peer == Local && connection.Generation == LocalGeneration;
        internal bool IsCurrent(PeerConnection connection) => ReferenceEquals(connection.Scope, scope) &&
            ((Local != 0 && Server != 0 && connection.Peer == Local && connection.Generation == LocalGeneration) ||
             (links.TryGetValue(connection.Peer, out var link) && link.Version == version && link.Generation == connection.Generation) ||
             (indirect.TryGetValue(connection.Peer, out var remote) && remote.Generation == connection.Generation));

        internal bool TryDirectConnection(long peer, out PeerConnection connection)
        {
            connection = default;
            if (!links.TryGetValue(peer, out var link) || link.Version != version) return false;
            connection = Handle(peer, link.Generation);
            return true;
        }

        private long nextRecordQuery;
        internal long NextRecordQuery() => ++nextRecordQuery;

        internal bool MatchesMembership(long peer, long serverGeneration) =>
            members.TryGetValue(peer, out long stamp) && stamp == serverGeneration;
        internal bool HasLink(long peer) => links.ContainsKey(peer);
        internal long Session => session;
        // May this machine send to the peer now: itself, an announced direct link, or on a client a member the server has
        // announced. The same condition the send path checks before returning NoPeerSupport.
        internal bool TryConnection(long peer, out PeerConnection connection)
        {
            connection = default;
            if (!transport.Available || peer == 0 || Local == 0 || Server == 0) return false;
            // Step for step as Send: the server reaches itself by loopback; everything else goes over the hop's link,
            // which must have announced the matching version. A client's own frames also travel through the server.
            if (!(IsServer && peer == Local))
            {
                long hop = IsServer ? peer : Server;
                if (!links.TryGetValue(hop, out var link) || link.Version != version) return false;
                if (!IsServer && peer != Local && peer != Server && !members.ContainsKey(peer)) return false;
            }
            connection = Connection(peer);
            if (connection.Peer == peer) return true;
            connection = default;
            return false;
        }
        internal PeerConnection Connection(long peer)
        {
            if (peer != 0 && peer == Local && Server != 0) return Handle(Local, LocalGeneration);
            if (links.TryGetValue(peer, out var link) && link.Version == version) return Handle(peer, link.Generation);
            return indirect.TryGetValue(peer, out var remote) ? remote : default;
        }

        private void ForgetMembership()
        {
            foreach (var member in indirect.Values) changes.Enqueue((false, member));
            indirect.Clear();
            members.Clear();
        }
        private readonly Dictionary<long, bool?> answers = new Dictionary<long, bool?>();
        private readonly Queue<(bool Join, PeerConnection Connection)> changes = new Queue<(bool, PeerConnection)>();
        private readonly List<ConsumerAction<PeerConnection>> joined = new List<ConsumerAction<PeerConnection>>();
        private readonly List<ConsumerAction<PeerConnection>> left = new List<ConsumerAction<PeerConnection>>();
        internal void Listen(bool join, Action<PeerConnection> callback, bool add)
        {
            if (callback == null) return;
            var list = join ? joined : left;
            if (add) list.Add(new ConsumerAction<PeerConnection>(callback));
            else
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (!list[i].Wraps(callback)) continue;
                    list.RemoveAt(i);
                    break;
                }
            }
        }
        private readonly List<ConsumerAction<PeerConnection, PeerIdentity>> identityListeners = new();
        internal void ListenIdentity(Action<PeerConnection, PeerIdentity> callback, bool add)
        {
            if (callback == null) return;
            if (add) identityListeners.Add(new ConsumerAction<PeerConnection, PeerIdentity>(callback));
            else
            {
                for (int i = identityListeners.Count - 1; i >= 0; i--)
                {
                    if (!identityListeners[i].Wraps(callback)) continue;
                    identityListeners.RemoveAt(i);
                    break;
                }
            }
        }
        // Peers.IdentityChanged: the last identity raised per connection (Armed false until a reading's player ID has been
        // non-zero), and when to sample it next. Once a second, the cadence OwnerRouter.PublishIdentities uses for the same
        // reads.
        private readonly Dictionary<PeerConnection, (PeerIdentity Who, bool Armed, double Next)> identities = new();
        internal int IdentityEntries => identities.Count;
        private readonly List<long> identityPeers = new();
        private readonly List<PeerConnection> identityGone = new();
        private bool SampleIdentities()
        {
            if (identities.Count != 0)
            {
                identityGone.Clear();
                foreach (var c in identities.Keys) if (!IsServer || !IsCurrent(c)) identityGone.Add(c);
                foreach (var c in identityGone) identities.Remove(c);
            }
            if (!IsServer || !(transport is IPeerIdentities source) || !transport.Available) return true;
            FillReady(identityPeers);
            foreach (long peer in identityPeers)
            {
                var c = Connection(peer);
                if (!IsCurrent(c)) continue;
                identities.TryGetValue(c, out var last);
                double now = transport.Now;
                if (now < last.Next) continue;
                if (!source.Identify(peer, out var who) || who.Peer != peer)
                {
                    identities[c] = (last.Who, last.Armed, now + 1);
                    continue;
                }
                // Nothing is raised until the player ID has been non-zero once, so a first event carries a real ID; from
                // then on every change is raised, the ID going to 0 and back included. The character key can arrive
                // before the player ID (ZNetPeer.m_characterID): a change before the first real ID raises nothing, and
                // after it a key change while the ID is 0 raises another 0 event.
                bool armed = last.Armed || who.ReportedPlayerId != 0;
                bool raise = armed && (!last.Armed || !who.Equals(last.Who));
                identities[c] = (armed ? who : default, armed, now + 1);
                if (!raise) continue;
                foreach (var listener in identityListeners.ToArray())
                {
                    if (!listener.Call(guard, c, who, out string error)) return false;
                    if (error != null) Warn(error);
                }
            }
            return true;
        }
        private double nextWarning;
        internal long SuppressedWarnings { get; private set; }
        internal long RelayDrops { get; private set; }
        internal long QueueRefusals { get; private set; }
        internal long KeptDrops { get; private set; }
        internal long KeptSent { get; private set; }
        // The library's own kept replies, a part of the two totals above; the rest are consumer channels' frames.
        internal long LibraryKeptDrops { get; private set; }
        internal long LibraryKeptSent { get; private set; }
        internal PeerChannelCounters Counters => new PeerChannelCounters(RateDrops, RelayDrops, SuppressedWarnings, QueueRefusals,
            LibraryKeptSent, LibraryKeptDrops, KeptSent - LibraryKeptSent, KeptDrops - LibraryKeptDrops);
        internal long Local, Server;
        private long LocalGeneration => -1 - session;
        internal bool HasQueries => queries.Count != 0;
        internal long RateDrops { get; private set; }
        internal bool IsServer => Local != 0 && Server == Local;
        internal long[] Ready => links.Where(p => p.Value.Version == version).Select(p => p.Key).OrderBy(p => p).ToArray();
        /// <summary><see cref="Ready"/> into a caller's list, without allocating (for per-frame use).</summary>
        internal void FillReady(List<long> into)
        {
            into.Clear();
            foreach (var pair in links) if (pair.Value.Version == version) into.Add(pair.Key);
            into.Sort();
        }

        internal PeerProtocol(IPeerTransport transport, CallbackGuard guard, int version = Version)
        { this.transport = transport; this.guard = guard; this.version = version; }

        internal Channel Open(Source source, int maximum, Action<ChannelMessage> handler, ChannelOptions options = null)
        {
            if (!source.IsValid) throw new ArgumentException("A channel needs a valid source.", nameof(source));
            if (maximum < 0 || maximum > MaxPayload) throw new ArgumentOutOfRangeException(nameof(maximum));
            double keepSeconds = options?.KeepSeconds ?? 0;
            if (double.IsNaN(keepSeconds) || keepSeconds < 0 || keepSeconds > ChannelOptions.MaxKeepSeconds)
                throw new ArgumentOutOfRangeException(nameof(options), "KeepSeconds must be between 0 and 30.");
            string key = source.PluginGuid.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + source.PluginGuid + source.Name;
            if (KeyEncoding.GetByteCount(key) > MaxKey) throw new ArgumentException("Channel key exceeds 512 bytes.", nameof(source));
            var channel = new Channel(this, key, maximum, handler, keepSeconds, options?.Dropped, options?.Sent);
            if (registrations.ContainsKey(key)) throw new ArgumentException("This source already has an open channel.", nameof(source));
            registrations.Add(key, channel);
            guard.DeferRegistration(() => channels.Add(key, channel), () => registrations.Remove(key));
            return channel;
        }

        internal void Close(Channel channel)
        {
            if (!registrations.TryGetValue(channel.Key, out var registered) || registered != channel) return;
            registrations.Remove(channel.Key);
            guard.Defer(() =>
            {
                channels.Remove(channel.Key);
                DropChannelKept(channel);
            });
        }

        private void DropKept(KeptFrame item, KeptDropReason reason)
        {
            // A replaced frame is the caller's own choice, not a loss: it is reported but not counted as a drop.
            if (reason == KeptDropReason.Replaced) item.Channel.KeptReplacedCount++;
            else
            {
                KeptDrops++;
                item.Channel.KeptDropCount++;
                if (item.LibraryReply) LibraryKeptDrops++;
            }
            if (item.Channel.OnDropped != null)
                notices.Enqueue((item.Channel, false, new KeptSendDrop(item.Connection, item.Payload, reason, item.Tag), default));
        }

        private void SentKept(KeptFrame item)
        {
            KeptSent++;
            item.Channel.KeptSentCount++;
            if (item.LibraryReply) LibraryKeptSent++;
            if (item.Channel.OnSent != null)
                notices.Enqueue((item.Channel, true, default, new KeptSendSent(item.Connection, item.Tag, transport.Now - item.KeptAt)));
        }

        // The service cannot run (a fault or a test outage): every kept frame is dropped and reported now, so none is
        // sent later, and a channel reopened for the same source starts empty.
        internal void DropKeptWhileUnavailable()
        {
            if (guard.InCallback) return;
            DropAllKept(KeptDropReason.Unavailable);
            if (notices.Count != 0) NotifyKept(shutdown: false);
        }

        /// <summary>Drops every kept frame with this reason; notices follow on the next update.</summary>
        internal void DropAllKept(KeptDropReason reason)
        {
            if (keptTotal == 0) return;
            foreach (var link in links.Values) DropLinkKept(link, reason);
        }

        private void DropLinkKept(Link link, KeptDropReason reason)
        {
            if (link.Kept == null || link.Kept.Count == 0) return;
            for (int i = 0; i < link.Kept.Count; i++)
            {
                link.Kept[i].Channel.KeptNow--;
                DropKept(link.Kept[i], reason);
            }
            keptTotal -= link.Kept.Count;
            link.Kept.Clear();
            link.KeptBytes = 0;
            link.ReplyFrames = link.ReplyBytes = 0;
        }

        private void DropChannelKept(Channel channel)
        {
            if (keptTotal == 0) return;
            foreach (var link in links.Values)
            {
                if (link.Kept == null || link.Kept.Count == 0) continue;
                for (int i = 0; i < link.Kept.Count;)
                {
                    var item = link.Kept[i];
                    if (!ReferenceEquals(item.Channel, channel)) { i++; continue; }
                    link.RemoveKept(i);
                    keptTotal--;
                    DropKept(item, KeptDropReason.ChannelClosed);
                }
            }
        }

        private bool Current(Channel channel) => channels.TryGetValue(channel.Key, out var c) && c == channel;

        internal void Connect(long peer)
        {
            links.Add(peer, new Link { Generation = ++generation });
            Control(peer, Kind.Hello, version);
        }

        internal void Disconnect(long peer)
        {
            if (!links.TryGetValue(peer, out var previous)) return;
            DropLinkKept(previous, KeptDropReason.Disconnected);
            links.Remove(peer);
            if (previous.Version == version) changes.Enqueue((false, Handle(peer, previous.Generation)));
            if (IsServer)
                foreach (long other in Ready) Membership(other, Kind.Left, peer, previous.Generation);
            else { ForgetMembership(); session++; }
            // Pending deliveries belong to this incarnation of the connection.
            for (int i = inbox.Count; i > 0; i--)
            {
                var item = inbox.Dequeue();
                if (item.Hop != peer) inbox.Enqueue(item);
            }
        }

        internal void Reset()
        {
            foreach (var pair in links.Where(p => p.Value.Version == version))
                changes.Enqueue((false, Handle(pair.Key, pair.Value.Generation)));
            foreach (var link in links.Values) DropLinkKept(link, KeptDropReason.SessionEnded);
            links.Clear(); ForgetMembership(); inbox.Clear();
            loopback = new Link();
            Local = Server = 0;
            session++;
        }

        private void Control(long peer, Kind kind, long value)
        {
            var frame = new byte[9];
            frame[0] = (byte)kind;
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(1), value);
            transport.Transmit(peer, frame);
        }

        private void Membership(long target, Kind kind, long peer, long token)
        {
            var frame = new byte[17];
            frame[0] = (byte)kind;
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(1), peer);
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(9), token);
            transport.Transmit(target, frame);
        }

        private void Announced(long peer, Link link, long announced)
        {
            if (link.Version.HasValue) return;
            link.Version = announced == version ? version : -1;
            if (announced != version) { transport.Warn($"Peer {peer} announced protocol {announced}, expected {version}."); return; }
            changes.Enqueue((true, Handle(peer, link.Generation)));
            if (!IsServer) return;
            foreach (long other in Ready)
            {
                if (other == peer) continue;
                Membership(other, Kind.Joined, peer, link.Generation);
                Membership(peer, Kind.Joined, other, links[other].Generation);
            }
        }

        internal SendResult Broadcast(Channel channel, byte[] bytes, IDictionary<long, SendResult> results = null)
        {
            if (!IsServer || !transport.Available || !Current(channel)) return SendResult.Unavailable;
            if (bytes == null || bytes.Length > channel.Maximum) return SendResult.TooLarge;
            SendResult failure = SendResult.Sent;
            bool sentAny = false, queuedAny = false;
            foreach (long peer in Ready)
            {
                var result = Send(channel, peer, bytes);
                if (results != null) results.Add(peer, result);
                if (result == SendResult.Sent) sentAny = true;
                else if (result == SendResult.Queued) queuedAny = true;
                else if (failure == SendResult.Sent) failure = result;
            }
            if (failure != SendResult.Sent) return (sentAny || queuedAny) ? SendResult.Partial : failure;
            return queuedAny ? SendResult.Queued : SendResult.Sent;
        }

        internal int OutboundSpace(long dest) => IsServer && dest != Local
            ? Math.Max(0, QueueLimit - transport.QueuedBytes(dest)) : int.MaxValue;

        internal int FrameSize(Channel channel, int payload) => Header + KeyEncoding.GetByteCount(channel.Key) + payload;

        internal SendResult Send(Channel channel, long dest, byte[] bytes, bool queueChecked = false, double keepSeconds = 0) =>
            Send(channel, dest, bytes, queueChecked, keepSeconds, keepSeconds > 0, false, null, null);

        // A server-to-client send on a kept channel with its own keep time, replace key and tag.
        internal SendResult SendKept(Channel channel, PeerConnection connection, byte[] bytes, double keepSeconds, string replaceKey, object tag)
        {
            if (channel.KeepSeconds <= 0)
                throw new InvalidOperationException("This channel was opened without ChannelOptions.KeepSeconds.");
            if (double.IsNaN(keepSeconds) || keepSeconds <= 0 || keepSeconds > channel.KeepSeconds)
                throw new ArgumentOutOfRangeException(nameof(keepSeconds), "The keep time must be above 0 and at most the channel's KeepSeconds.");
            // Server-to-client only; on a client or outside a world nothing is kept.
            if (!IsServer) return SendResult.Unavailable;
            if (!IsCurrent(connection)) return SendResult.NotConnected;
            return Send(channel, connection.Peer, bytes, false, keepSeconds, false, true, replaceKey, tag);
        }

        private SendResult Send(Channel channel, long dest, byte[] bytes, bool queueChecked, double keepSeconds, bool libraryReply,
            bool perSend, string replaceKey, object tag)
        {
            if (!transport.Available || !Current(channel)) return SendResult.Unavailable;
            if (bytes == null || bytes.Length > channel.Maximum) return SendResult.TooLarge;
            if (Local == 0 || Server == 0 || dest == 0) return SendResult.NotConnected;
            if (IsServer && dest == Local)
            {
                int size = FrameSize(channel, bytes.Length);
                if (!loopback.Admit(transport.Now, size)) { RateDrops++; return SendResult.RateLimited; }
                inbox.Enqueue((++nextDelivery, channel, Local, new ChannelMessage(Handle(Local, LocalGeneration), true, (byte[])bytes.Clone())));
                return SendResult.Queued;
            }
            long hop = IsServer ? dest : Server;
            if (!links.TryGetValue(hop, out var link)) return SendResult.NotConnected;
            if (link.Version != version) return SendResult.NoPeerSupport;
            if (!IsServer && dest != Local && dest != Server && !members.ContainsKey(dest)) return SendResult.NoPeerSupport;
            if (IsServer)
            {
                int size = FrameSize(channel, bytes.Length);
                if (size > QueueLimit) { QueueRefusals++; return SendResult.RateLimited; }
                double keep = libraryReply || perSend ? keepSeconds : channel.KeepSeconds;
                var replacing = link.FindKept(channel, replaceKey);
                bool behindKept = link.HasKeptFor(channel, replacing);
                bool noRoom = !queueChecked && OutboundSpace(hop) < size;
                if (behindKept || noRoom)
                {
                    if (keep <= 0) { QueueRefusals++; return SendResult.RateLimited; }
                    if (!link.HasKeepRoom(size, libraryReply, libraryReply ? null : channel, replacing))
                    {
                        QueueRefusals++;
                        return perSend ? SendResult.KeptFull : SendResult.RateLimited;
                    }
                    if (replacing != null) Replace(link, replacing);
                    double now = transport.Now;
                    link.AddKept(new KeptFrame
                    {
                        Channel = channel,
                        Connection = Handle(hop, link.Generation),
                        Payload = (byte[])bytes.Clone(),
                        Size = size,
                        KeptAt = now,
                        Deadline = now + Math.Min(keep, ChannelOptions.MaxKeepSeconds),
                        LibraryReply = libraryReply,
                        ReplaceKey = replaceKey,
                        Tag = tag
                    });
                    keptTotal++;
                    return SendResult.Queued;
                }
                if (replacing != null)
                {
                    // Room now and nothing else of this channel waits: the newer frame goes at once and the older one,
                    // still unsent, is replaced by it.
                    if (!Data(hop, Kind.Data, dest, channel.Key, bytes))
                        return transport.Available ? SendResult.NotConnected : SendResult.Unavailable;
                    Replace(link, replacing);
                    return SendResult.Sent;
                }
            }
            Kind route = !IsServer && dest != Server ? Kind.Relay : Kind.Data;
            // The server forwards a relay only while the destination's queue has room for it, so a larger one could
            // never arrive.
            if (route == Kind.Relay && FrameSize(channel, bytes.Length) + 8 > QueueLimit) return SendResult.TooLarge;
            if (Data(hop, route, dest, channel.Key, bytes)) return SendResult.Sent;
            return transport.Available ? SendResult.NotConnected : SendResult.Unavailable;
        }

        private void Replace(Link link, KeptFrame older)
        {
            link.RemoveKept(link.Kept.IndexOf(older));
            keptTotal--;
            DropKept(older, KeptDropReason.Replaced);
        }

        private bool Data(long hop, Kind kind, long id, string key, byte[] payload)
        {
            byte[] name = KeyEncoding.GetBytes(key);
            bool stamped = kind == Kind.Relay || kind == Kind.Delivered;
            byte[] frame = new byte[Header + name.Length + payload.Length + (stamped ? 8 : 0)];
            if (stamped)
            {
                long token = kind == Kind.Delivered ? links[id].Generation : id == Local ? 0 : members[id];
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(frame.Length - 8), token);
            }
            frame[0] = (byte)kind;
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(1), id);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(9), (ushort)name.Length);
            name.CopyTo(frame, Header);
            payload.CopyTo(frame, Header + name.Length);
            return transport.Transmit(hop, frame);
        }

        internal bool Admit(long peer, int size)
        {
            if (!transport.Available || !links.TryGetValue(peer, out var link)) return false;
            if (IsServer && !link.Admit(transport.Now, size)) { RateDrops++; return false; }
            return size >= 9 && size <= MaxFrame;
        }

        // The adapter charges the actual received size before it copies the frame.
        internal void Receive(long peer, byte[] frame)
        {
            if (!links.TryGetValue(peer, out var link) || frame.Length < 9 || frame.Length > MaxFrame) return;
            Kind kind = (Kind)frame[0];
            long value = BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(1));
            if (frame.Length == 9 && (kind == Kind.Hello || kind == Kind.Ack))
            {
                if (kind == Kind.Hello) Control(peer, Kind.Ack, version);
                Announced(peer, link, value);
                return;
            }
            if (link.Version != version || (!IsServer && peer != Server)) return;
            if (!IsServer && frame.Length == 17 && (kind == Kind.Joined || kind == Kind.Left))
            {
                long memberToken = BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(9));
                if (kind == Kind.Joined)
                {
                    if (members.TryGetValue(value, out long old))
                    {
                        if (memberToken <= old) return;
                        changes.Enqueue((false, indirect[value]));
                    }
                    members[value] = memberToken;
                    var handle = Handle(value, ++generation);
                    indirect[value] = handle;
                    changes.Enqueue((true, handle));
                }
                else if (members.TryGetValue(value, out long current) && current == memberToken)
                {
                    members.Remove(value);
                    changes.Enqueue((false, indirect[value]));
                    indirect.Remove(value);
                    for (int i = inbox.Count; i > 0; i--)
                    {
                        var item = inbox.Dequeue();
                        if (item.Message.Sender != value) inbox.Enqueue(item);
                    }
                }
                return;
            }
            if (frame.Length == 9)
            {
                switch (kind)
                {
                    case Kind.Ask when IsServer && value > 0:
                        Control(peer, Kind.Answer, transport.Admin(peer) ? value : -value); break;
                    case Kind.Answer when !IsServer && value != long.MinValue:
                        Finish(Math.Abs(value), value > 0); break;

                }
                return;
            }
            if (kind != Kind.Data && !(kind == Kind.Relay && IsServer) && !(kind == Kind.Delivered && !IsServer)) return;
            if (frame.Length < Header) return;
            int keyLength = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9));
            int start = Header + keyLength;
            if (keyLength > MaxKey || start > frame.Length) return;
            string key;
            try { key = KeyEncoding.GetString(frame, Header, keyLength); }
            catch (DecoderFallbackException) { return; }
            bool stamped = kind != Kind.Data;
            int length = frame.Length - start - (stamped ? 8 : 0);
            if (length < 0 || !channels.TryGetValue(key, out var channel) || length > channel.Maximum) return;
            long token = stamped ? BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(frame.Length - 8)) : 0;
            if (kind == Kind.Delivered && value != Local && (!members.TryGetValue(value, out var source) || source != token)) return;
            byte[] payload = frame.AsSpan(start, length).ToArray();
            if (kind == Kind.Relay && value != Local)
            {
                if (links.TryGetValue(value, out var target) && target.Version == version)
                {
                    if (value != peer && target.Generation != token) return;
                    int readySenders = links.Values.Count(l => l.Version == version);
                    if (transport.QueuedBytes(value) <= QueueLimit - frame.Length &&
                        target.Relay(transport.Now, frame.Length, link.Generation, readySenders))
                        Data(value, Kind.Delivered, peer, key, payload);
                    else RelayDrops++;
                }
                return;
            }
            long sender = kind == Kind.Delivered ? value : peer;
            var connection = kind != Kind.Delivered ? Handle(peer, link.Generation) :
                sender == Local ? Handle(Local, LocalGeneration) : indirect[sender];
            inbox.Enqueue((++nextDelivery, channel, peer, new ChannelMessage(connection, !IsServer && kind == Kind.Data, payload)));
        }

        internal void Shutdown(bool notifyDrops = false)
        {
            Reset();
            foreach (long id in queries.Keys.ToArray()) Finish(id, null);
            channels.Clear();
            registrations.Clear();
            if (notifyDrops) NotifyKept(shutdown: true);
        }

        internal void AskAdmin(Action<bool?> callback)
        {
            var action = new ConsumerAction<bool?>(callback);
            long id = ++nextQuery;
            bool canAsk = links.TryGetValue(Server, out var link) && link.Version == version;
            queries.Add(id, (transport.Now + 5, IsServer || canAsk ? session : -1, action));
            if (IsServer) Finish(id, transport.HostAdmin());
            else if (canAsk) Control(Server, Kind.Ask, id);
        }

        private void Finish(long id, bool? answer)
        {
            if (!queries.TryGetValue(id, out var query)) return;
            if (answer.HasValue && query.Session != session) return;
            if (!answers.ContainsKey(id)) answers.Add(id, transport.Now >= query.Deadline ? null : answer);
        }

        private void FlushKept()
        {
            if (keptTotal == 0) return;
            if (!IsServer)
            {
                foreach (var link in links.Values) DropLinkKept(link, KeptDropReason.SessionEnded);
                return;
            }
            if (!transport.Available)
            {
                DropAllKept(KeptDropReason.Unavailable);
                return;
            }
            foreach (var pair in links)
            {
                var link = pair.Value;
                if (link.Kept == null || link.Kept.Count == 0) continue;
                if (link.Version != version) { DropLinkKept(link, KeptDropReason.Disconnected); continue; }
                FlushLink(pair.Key, link);
            }
        }

        /// <summary>Called by the game's object sync immediately before it checks one peer's socket queue, so kept
        /// frames take the room the sync would otherwise fill in that frame. Sends only what fits under the queue limit
        /// for that peer, in order per channel, so the sync still finds at least 2,112 bytes of room and sends; consumer
        /// frames only within <see cref="SyncFlushBytesPerSecond"/>. Never on a client, and never for the host's own
        /// connection. Notices wait for the next update. With nothing kept it reads one counter and returns.</summary>
        internal void FlushBeforeSync(long peer)
        {
            if (keptTotal == 0 || guard.InCallback || !IsServer || peer == Local || !transport.Available) return;
            if (!links.TryGetValue(peer, out var link) || link.Version != version || link.Kept == null || link.Kept.Count == 0) return;
            link.RefillSyncAllowance(transport.Now);
            FlushLink(peer, link, beforeSync: true);
        }

        // Sends a link's kept frames that fit under the queue limit, in order per channel; a channel whose head does not
        // fit waits without holding back other channels. Expired frames and those of closed channels are dropped.
        private void FlushLink(long peer, Link link, bool beforeSync = false)
        {
            blockedChannels.Clear();
            int initialRoom = OutboundSpace(peer);
            int room = initialRoom;
            int flushed = 0;
            for (int i = 0; i < link.Kept.Count;)
            {
                var item = link.Kept[i];
                if (!Current(item.Channel))
                {
                    link.RemoveKept(i);
                    keptTotal--;
                    DropKept(item, KeptDropReason.ChannelClosed);
                    continue;
                }
                if (item.Deadline <= transport.Now)
                {
                    link.RemoveKept(i);
                    keptTotal--;
                    DropKept(item, KeptDropReason.Expired);
                    continue;
                }
                if (blockedChannels.Contains(item.Channel)) { i++; continue; }
                if (item.Size > room || (beforeSync && !item.LibraryReply && link.SyncAllowance <= 0))
                {
                    blockedChannels.Add(item.Channel);
                    i++;
                    continue;
                }
                link.RemoveKept(i);
                keptTotal--;
                if (Data(peer, Kind.Data, peer, item.Channel.Key, item.Payload))
                {
                    if (beforeSync && !item.LibraryReply) link.SyncAllowance -= item.Size + SocketOverhead;
                    SentKept(item);
                    flushed += item.Size + SocketOverhead;
                    room = Math.Min(OutboundSpace(peer), Math.Max(0, initialRoom - flushed));
                }
                else if (transport.Available)
                    DropKept(item, KeptDropReason.Disconnected);
                else
                {
                    DropKept(item, KeptDropReason.Unavailable);
                    DropAllKept(KeptDropReason.Unavailable);
                    break;
                }
            }
            blockedChannels.Clear();
        }

        internal void Update()
        {
            if (guard.InCallback) return;
            long through = nextDelivery;
            ExpireQueries();
            FlushKept();
            for (int i = changes.Count; i > 0 && changes.Count > 0; i--)
            {
                var change = changes.Dequeue();
                foreach (var listener in (change.Join ? joined : left).ToArray())
                {
                    if (!listener.Call<object>(guard, change.Connection, null, null, out string error)) return;
                    if (error != null) Warn(error);
                }
            }
            if (!SampleIdentities()) return;
            NotifyKept(shutdown: false);
            while (inbox.Count > 0 && inbox.Peek().Order <= through && !guard.ShutdownPending)
            {
                var item = inbox.Dequeue();
                if (!Current(item.Channel)) continue;
                bool go = item.Channel.Handler.Call<object>(guard, item.Message, null, null, out string error);
                if (error != null) Warn(error, ref item.Channel.NextWarning);
                if (!go) return;
            }
        }

        private void NotifyKept(bool shutdown)
        {
            // A normal update stops when a callback requests shutdown. Teardown drains terminal notices before reporting.
            for (int i = notices.Count; i > 0 && notices.Count > 0 && (shutdown || !guard.ShutdownPending); i--)
            {
                var item = notices.Dequeue();
                string error;
                if (item.Sent) item.Channel.OnSent.Notify(guard, item.Done, out error);
                else item.Channel.OnDropped.Notify(guard, item.Drop, out error);
                if (error != null) Warn(error, ref item.Channel.NextWarning);
            }
        }

        private void Warn(string error) => Warn(error, ref nextWarning);

        private void Warn(string error, ref double nextWarning)
        {
            if (transport.Now < nextWarning) { SuppressedWarnings++; return; }
            nextWarning = transport.Now + 1;
            transport.Warn(error);
        }

        internal void ExpireQueries()
        {
            if (guard.InCallback || queries.Count == 0) return;
            foreach (long id in queries.Where(q => q.Value.Deadline <= transport.Now).Select(q => q.Key).ToArray())
                Finish(id, null);
            foreach (var pair in answers.ToArray())
            {
                if (!queries.TryGetValue(pair.Key, out var query)) continue;
                answers.Remove(pair.Key);
                queries.Remove(pair.Key);
                query.Callback.Notify(guard, query.Session == session ? pair.Value : null, out string error);
                if (error != null) Warn(error);
            }
        }
    }
}

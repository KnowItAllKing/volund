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
            internal double Deadline;
            internal bool LibraryReply;
        }
        private sealed class Link
        {
            internal int? Version;
            internal long Generation;
            internal List<KeptFrame> Kept;
            internal int KeptBytes;
            internal int ReplyFrames, ReplyBytes;
            internal bool HasKeepRoom(int size, bool libraryReply) => libraryReply
                ? ReplyFrames < ReplyReserveFrames && ReplyBytes + size <= ReplyReserveBytes
                : (Kept?.Count ?? 0) - ReplyFrames < ChannelOptions.MaxKeptFramesPerConnection &&
                    KeptBytes + size <= ChannelOptions.MaxKeptBytesPerConnection;

            internal void AddKept(KeptFrame item)
            {
                Kept ??= new List<KeptFrame>();
                Kept.Add(item);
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
                if (item.LibraryReply)
                {
                    ReplyFrames--;
                    ReplyBytes -= item.Size;
                }
                else KeptBytes -= item.Size;
            }

            internal bool HasKeptFor(Channel channel)
            {
                if (Kept == null) return false;
                for (int i = 0; i < Kept.Count; i++)
                    if (ReferenceEquals(Kept[i].Channel, channel)) return true;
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
        private readonly Queue<(Channel Channel, KeptSendDrop Drop)> dropped = new Queue<(Channel, KeptSendDrop)>();
        private readonly HashSet<Channel> blockedChannels = new HashSet<Channel>();
        private int keptTotal;
        internal int KeptCount => keptTotal;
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
        private double nextWarning;
        internal long SuppressedWarnings { get; private set; }
        internal long RelayDrops { get; private set; }
        internal long QueueRefusals { get; private set; }
        internal long KeptDrops { get; private set; }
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
            var channel = new Channel(this, key, maximum, handler, keepSeconds, options?.Dropped);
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
            KeptDrops++;
            if (item.Channel.OnDropped != null)
                dropped.Enqueue((item.Channel, new KeptSendDrop(item.Connection, item.Payload, reason)));
        }

        private void DropLinkKept(Link link, KeptDropReason reason)
        {
            if (link.Kept == null || link.Kept.Count == 0) return;
            for (int i = 0; i < link.Kept.Count; i++) DropKept(link.Kept[i], reason);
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

        internal SendResult Send(Channel channel, long dest, byte[] bytes, bool queueChecked = false, double keepSeconds = 0)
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
                bool libraryReply = keepSeconds > 0;
                double keep = libraryReply ? keepSeconds : channel.KeepSeconds;
                bool behindKept = link.HasKeptFor(channel);
                bool noRoom = !queueChecked && OutboundSpace(hop) < size;
                if (behindKept || noRoom)
                {
                    if (keep <= 0 || !link.HasKeepRoom(size, libraryReply))
                    {
                        QueueRefusals++;
                        return SendResult.RateLimited;
                    }
                    link.AddKept(new KeptFrame
                    {
                        Channel = channel,
                        Connection = Handle(hop, link.Generation),
                        Payload = (byte[])bytes.Clone(),
                        Size = size,
                        Deadline = transport.Now + Math.Min(keep, ChannelOptions.MaxKeepSeconds),
                        LibraryReply = libraryReply
                    });
                    keptTotal++;
                    return SendResult.Queued;
                }
            }
            Kind route = !IsServer && dest != Server ? Kind.Relay : Kind.Data;
            // The server forwards a relay only while the destination's queue has room for it, so a larger one could
            // never arrive.
            if (route == Kind.Relay && FrameSize(channel, bytes.Length) + 8 > QueueLimit) return SendResult.TooLarge;
            if (Data(hop, route, dest, channel.Key, bytes)) return SendResult.Sent;
            return transport.Available ? SendResult.NotConnected : SendResult.Unavailable;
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
            if (notifyDrops) NotifyDrops(shutdown: true);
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
            if (!transport.Available || !IsServer)
            {
                foreach (var link in links.Values) DropLinkKept(link, KeptDropReason.SessionEnded);
                return;
            }
            foreach (var pair in links)
            {
                var link = pair.Value;
                if (link.Kept == null || link.Kept.Count == 0) continue;
                if (link.Version != version) { DropLinkKept(link, KeptDropReason.Disconnected); continue; }
                long peer = pair.Key;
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
                    if (item.Size > room)
                    {
                        blockedChannels.Add(item.Channel);
                        i++;
                        continue;
                    }
                    link.RemoveKept(i);
                    keptTotal--;
                    if (Data(peer, Kind.Data, peer, item.Channel.Key, item.Payload))
                    {
                        flushed += item.Size + SocketOverhead;
                        room = Math.Min(OutboundSpace(peer), Math.Max(0, initialRoom - flushed));
                    }
                    else
                        DropKept(item, transport.Available ? KeptDropReason.Disconnected : KeptDropReason.SessionEnded);
                }
                blockedChannels.Clear();
            }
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
            NotifyDrops(shutdown: false);
            while (inbox.Count > 0 && inbox.Peek().Order <= through && !guard.ShutdownPending)
            {
                var item = inbox.Dequeue();
                if (!Current(item.Channel)) continue;
                bool go = item.Channel.Handler.Call<object>(guard, item.Message, null, null, out string error);
                if (error != null) Warn(error, ref item.Channel.NextWarning);
                if (!go) return;
            }
        }

        private void NotifyDrops(bool shutdown)
        {
            // A normal update stops when a callback requests shutdown. Teardown drains terminal drops before reporting.
            for (int i = dropped.Count; i > 0 && dropped.Count > 0 && (shutdown || !guard.ShutdownPending); i--)
            {
                var item = dropped.Dequeue();
                item.Channel.OnDropped.Notify(guard, item.Drop, out string error);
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

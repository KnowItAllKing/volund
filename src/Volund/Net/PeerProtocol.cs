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
        bool Admin(long peer);
        void Warn(string error);
    }

    internal sealed class PeerProtocol
    {
        internal const int Version = 1, MaxPayload = 8192;
        private const int Header = 11, MaxKey = 512;
        internal const int MaxFrame = Header + MaxKey + MaxPayload;
        private enum Kind : byte { Hello, Ack, Data, Relay, Delivered, Ask, Answer, Joined, Left }
        private sealed class Link
        {
            internal int? Version;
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
        private readonly HashSet<long> members = new HashSet<long>();
        // A callback may close and reopen a source before deferred changes are applied.
        private readonly Dictionary<string, Channel> registrations = new Dictionary<string, Channel>();
        private readonly Dictionary<string, Channel> channels = new Dictionary<string, Channel>();
        private readonly Dictionary<long, (double Deadline, long Session, ConsumerAction<bool?> Callback)> queries =
            new Dictionary<long, (double, long, ConsumerAction<bool?>)>();
        private readonly Queue<(long Order, Channel Channel, long Hop, ChannelMessage Message)> inbox =
            new Queue<(long, Channel, long, ChannelMessage)>();
        private long nextQuery;
        internal long Local, Server;
        internal long RateDrops { get; private set; }
        internal bool IsServer => Local != 0 && Server == Local;
        internal bool Supports(long peer) => links.TryGetValue(peer, out var link) && link.Version == version;
        internal long[] Ready => links.Where(p => p.Value.Version == version).Select(p => p.Key).OrderBy(p => p).ToArray();

        internal PeerProtocol(IPeerTransport transport, CallbackGuard guard, int version = Version)
        { this.transport = transport; this.guard = guard; this.version = version; }

        internal Channel Open(Source source, int maximum, Action<ChannelMessage> handler)
        {
            if (!source.IsValid) throw new ArgumentException("A channel needs a valid source.", nameof(source));
            if (maximum < 0 || maximum > MaxPayload) throw new ArgumentOutOfRangeException(nameof(maximum));
            string key = source.PluginGuid.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + source.PluginGuid + source.Name;
            if (KeyEncoding.GetByteCount(key) > MaxKey) throw new ArgumentException("Channel key exceeds 512 bytes.", nameof(source));
            var channel = new Channel(this, key, maximum, handler);
            if (registrations.ContainsKey(key)) throw new ArgumentException("This source already has an open channel.", nameof(source));
            registrations.Add(key, channel);
            guard.DeferRegistration(() => channels.Add(key, channel), () => registrations.Remove(key));
            return channel;
        }

        internal void Close(Channel channel)
        {
            if (!registrations.TryGetValue(channel.Key, out var registered) || registered != channel) return;
            registrations.Remove(channel.Key);
            guard.Defer(() => channels.Remove(channel.Key));
        }

        private bool Current(Channel channel) => channels.TryGetValue(channel.Key, out var c) && c == channel;

        internal void Connect(long peer)
        {
            links.Add(peer, new Link());
            Control(peer, Kind.Hello, version);
        }

        internal void Disconnect(long peer)
        {
            if (!links.Remove(peer)) return;
            if (IsServer)
                foreach (long other in Ready) Control(other, Kind.Left, peer);
            else { members.Clear(); session++; }
            // Pending deliveries belong to this incarnation of the connection.
            for (int i = inbox.Count; i > 0; i--)
            {
                var item = inbox.Dequeue();
                if (item.Hop != peer) inbox.Enqueue(item);
            }
        }

        internal void Reset()
        {
            links.Clear(); members.Clear(); inbox.Clear();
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

        private void Announced(long peer, Link link, long announced)
        {
            if (link.Version.HasValue) return;
            link.Version = announced == version ? version : -1;
            if (!IsServer || announced != version) return;
            foreach (long other in Ready)
            {
                if (other == peer) continue;
                Control(other, Kind.Joined, peer);
                Control(peer, Kind.Joined, other);
            }
        }

        internal SendResult Broadcast(Channel channel, byte[] bytes)
        {
            if (!IsServer || !transport.Available || !Current(channel)) return SendResult.Unavailable;
            if (bytes == null || bytes.Length > channel.Maximum) return SendResult.TooLarge;
            foreach (long peer in Ready)
            {
                var result = Send(channel, peer, bytes);
                if (result != SendResult.Sent) return result;
            }
            return SendResult.Sent;
        }

        internal SendResult Send(Channel channel, long dest, byte[] bytes)
        {
            if (!transport.Available || !Current(channel)) return SendResult.Unavailable;
            if (bytes == null || bytes.Length > channel.Maximum) return SendResult.TooLarge;
            if (Local == 0 || Server == 0 || dest == 0) return SendResult.NotConnected;
            if (IsServer && dest == Local)
            {
                int size = Header + KeyEncoding.GetByteCount(channel.Key) + bytes.Length;
                if (!loopback.Admit(transport.Now, size)) { RateDrops++; return SendResult.RateLimited; }
                inbox.Enqueue((++nextDelivery, channel, Local, new ChannelMessage(Local, true, (byte[])bytes.Clone())));
                return SendResult.Queued;
            }
            long hop = IsServer ? dest : Server;
            if (!links.TryGetValue(hop, out var link)) return SendResult.NotConnected;
            if (link.Version != version) return SendResult.NoPeerSupport;
            if (!IsServer && dest != Local && dest != Server && !members.Contains(dest)) return SendResult.NoPeerSupport;
            Kind route = !IsServer && dest != Server ? Kind.Relay : Kind.Data;
            if (Data(hop, route, dest, channel.Key, bytes)) return SendResult.Sent;
            return transport.Available ? SendResult.NotConnected : SendResult.Unavailable;
        }

        private bool Data(long hop, Kind kind, long id, string key, byte[] payload)
        {
            byte[] name = KeyEncoding.GetBytes(key);
            byte[] frame = new byte[Header + name.Length + payload.Length];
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
            if (frame.Length == 9)
            {
                switch (kind)
                {
                    case Kind.Ask when IsServer && value > 0:
                        Control(peer, Kind.Answer, transport.Admin(peer) ? value : -value); break;
                    case Kind.Answer when !IsServer && value != long.MinValue:
                        Finish(Math.Abs(value), value > 0); break;
                    case Kind.Joined when !IsServer: members.Add(value); break;
                    case Kind.Left when !IsServer: members.Remove(value); break;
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
            if (!channels.TryGetValue(key, out var channel) || frame.Length - start > channel.Maximum) return;
            byte[] payload = frame.AsSpan(start).ToArray();
            if (kind == Kind.Relay && value != Local)
            {
                if (links.TryGetValue(value, out var target) && target.Version == version)
                    Data(value, Kind.Delivered, peer, key, payload);
                return;
            }
            long sender = kind == Kind.Delivered ? value : peer;
            inbox.Enqueue((++nextDelivery, channel, peer, new ChannelMessage(sender, !IsServer && kind == Kind.Data, payload)));
        }

        internal void Shutdown()
        {
            Reset();
            foreach (long id in queries.Keys.ToArray()) Finish(id, null);
            channels.Clear();
            registrations.Clear();
        }

        internal void AskAdmin(Action<bool?> callback)
        {
            var action = new ConsumerAction<bool?>(callback);
            long id = ++nextQuery;
            queries.Add(id, (transport.Now + 5, session, action));
            if (IsServer) Finish(id, transport.Admin(Local));
            else if (links.TryGetValue(Server, out var link) && link.Version == version) Control(Server, Kind.Ask, id);
        }

        private void Finish(long id, bool? answer)
        {
            if (!queries.TryGetValue(id, out var query)) return;
            if (answer.HasValue && query.Session != session) return;
            queries.Remove(id);
            query.Callback.Notify(guard, transport.Now >= query.Deadline ? null : answer, out string error);
            if (error != null) transport.Warn(error);
        }

        internal void Update()
        {
            long through = nextDelivery;
            while (inbox.Count > 0 && inbox.Peek().Order <= through && !guard.ShutdownPending)
            {
                var item = inbox.Dequeue();
                if (!Current(item.Channel)) continue;
                bool go = item.Channel.Handler.Call<object>(guard, item.Message, null, null, out string error);
                if (error != null) transport.Warn(error);
                if (!go) return;
            }
            ExpireQueries();
        }

        internal void ExpireQueries()
        {
            if (queries.Count == 0) return;
            foreach (long id in queries.Where(q => q.Value.Deadline <= transport.Now).Select(q => q.Key).ToArray())
                Finish(id, null);
        }
    }
}

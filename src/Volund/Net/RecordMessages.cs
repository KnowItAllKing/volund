using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Volund.Control;
using Volund.Net;

namespace Volund
{
    public sealed partial class RecordScope
    {
        private enum Op : byte { Own, World, Claim, Commit, Release, Take, Missing, Data, Answer, Removed }
        private const int Chunk = 6000;
        private long seenSession, seenWorld;
        private readonly List<ConsumerAction<RecordView>> listeners = new List<ConsumerAction<RecordView>>();
        private sealed class LatchReplies
        {
            internal long Highest;
            internal readonly Dictionary<long, LatchAnswer> Recent = new Dictionary<long, LatchAnswer>();
        }
        private readonly Dictionary<long, LatchReplies> replies = new Dictionary<long, LatchReplies>();
        private readonly Dictionary<string, long> tokens = new Dictionary<string, long>();
        private readonly Dictionary<long, Query> queries = new Dictionary<long, Query>();
        private readonly Dictionary<long, Query> pushes = new Dictionary<long, Query>();
        private readonly Dictionary<long, long> lastPush = new Dictionary<long, long>();
        private sealed class Query
        {
            internal long Player, Token, Revision, Push;
            internal Op Op;
            internal string Key;
            internal double Deadline;
            internal ConsumerAction<RecordView?> Read;
            internal ConsumerAction<LatchAnswer> Latch;
            internal byte[] Bytes;
            internal int Parts;
        }

        /// <summary>Receives a snapshot after changes to your own record, coalesced per server update. After the server removes
        /// the record, a delivered snapshot has <see cref="RecordView.Exists"/> false, revision zero and empty bytes. Snapshots go
        /// only to a current connection that reports the character with the account the record is bound to, and one can be
        /// lost: call <see cref="RequestOwn"/> to recover.</summary>
        public event Action<RecordView> OwnChanged
        {
            add { if (value != null) listeners.Add(new ConsumerAction<RecordView>(value)); }
            remove
            {
                for (int i = listeners.Count - 1; i >= 0; i--)
                    if (listeners[i].Wraps(value)) { listeners.RemoveAt(i); break; }
            }
        }

        /// <summary>Ask for the connected character's record. Null means unavailable, refused or missing, and is never proof
        /// that the record is absent; a disposed scope answers null at once. Decide absence on the server, from a ready scope.
        /// The server must have registered the same scope. It answers with the record of the nonzero player ID this connection
        /// reports, only when that record is bound to this connection's account. <paramref name="answered"/> must not be null
        /// (<see cref="ArgumentNullException"/>). It can run before this method returns, when the request cannot be sent or
        /// 128 requests are already pending, or on a later update; an unanswered request gets null after five seconds.</summary>
        public void RequestOwn(Action<RecordView?> answered) => AskRead(Op.Own, answered);
        /// <summary>Ask for the public world record. Null means unavailable, refused or missing, as for <see cref="RequestOwn"/>.
        /// Only a scope the server registered with <see cref="RecordOptions.WorldRecordPublic"/> answers, a listen host's own
        /// request included. <paramref name="answered"/> is called as for <see cref="RequestOwn"/>.</summary>
        public void RequestWorld(Action<RecordView?> answered) => AskRead(Op.World, answered);
        private void AskRead(Op op, Action<RecordView?> answered) =>
            Ask(new Query { Op = op, Read = new ConsumerAction<RecordView?>(answered) }, 0);

        /// <summary>Claim a latch for a finite duration in seconds. Zero requests an immediate permanent latch; a negative,
        /// infinite or NaN duration is refused. The server caps a claim at 60 seconds and allows a connection at most 16 live
        /// claims across all scopes. The key is well-formed text of 1 to 64 UTF-8 bytes, compared case-sensitively, and must
        /// be listed in or match the server registration's <see cref="RecordOptions.ClientLatchKeys"/> or
        /// <see cref="RecordOptions.ClientLatchPrefixes"/>.
        /// <paramref name="answered"/> must not be null (<see cref="ArgumentNullException"/>). It can run before this method
        /// returns, for an invalid key or a request that cannot be sent, or on a later update. Up to 128 requests can be
        /// pending; one with no answer gets <see cref="LatchState.NoAnswer"/> after five seconds and may still have taken
        /// effect.</summary>
        public void RequestLatch(string key, float ttlSeconds, Action<LatchAnswer> answered) =>
            AskLatch(ttlSeconds == 0 ? Op.Take : Op.Claim, key, ttlSeconds, answered);
        /// <summary>Make your current claim permanent. Use the scope and key that answered <see cref="LatchState.Claimed"/>,
        /// while this connection reports the same character and account and the claim has time left. Keys, callback and
        /// timing as for <see cref="RequestLatch"/>.</summary>
        public void CommitLatch(string key, Action<LatchAnswer> answered) => AskLatch(Op.Commit, key, 0, answered);
        /// <summary>Give up your current claim. Use the scope and key that answered <see cref="LatchState.Claimed"/>, while
        /// this connection reports the same character and account and the claim has time left. Keys, callback and timing as
        /// for <see cref="RequestLatch"/>.</summary>
        public void ReleaseLatch(string key, Action<LatchAnswer> answered) => AskLatch(Op.Release, key, 0, answered);
        private void AskLatch(Op op, string key, double ttl, Action<LatchAnswer> answered)
        {
            var query = new Query { Op = op, Key = key, Latch = new ConsumerAction<LatchAnswer>(answered) };
            if (!ValidKey(key)) { Notify(query.Latch, new LatchAnswer(LatchState.Refused)); return; }
            tokens.TryGetValue(key, out query.Token);
            Ask(query, ttl);
        }

        private static BinaryWriter Header(Op op, long id, long world, long session)
        {
            var writer = new BinaryWriter(new MemoryStream());
            writer.Write((byte)op);
            writer.Write(id);
            writer.Write(world);
            writer.Write(session);
            return writer;
        }
        private static byte[] Frame(BinaryWriter writer) => ((MemoryStream)writer.BaseStream).ToArray();

        private void Ask(Query query, double ttl)
        {
            long id = endpoint.Peers.NextRecordQuery();
            if (query.Op == Op.Claim) query.Token = id;
            query.Deadline = endpoint.Now + 5;
            if (closed || endpoint.Peers.Server == 0 || queries.Count >= 128) { Fail(query); return; }
            using var writer = Header(query.Op, id, endpoint.World, endpoint.Peers.Server);
            if (query.Latch != null)
            {
                writer.Write(query.Key);
                writer.Write(query.Token);
                writer.Write(ttl);
            }
            queries.Add(id, query);
            var sent = channel.ToServer(Frame(writer));
            if (sent != SendResult.Sent && sent != SendResult.Queued)
            {
                queries.Remove(id);
                Fail(query);
            }
        }

        private void Notify<T>(ConsumerAction<T> callback, T value)
        {
            callback.Notify(endpoint.Guard, value, out var error);
            if (error != null) endpoint.Warn(error);
        }
        private void Fail(Query query)
        {
            if (query.Read != null) Notify(query.Read, null);
            else Notify(query.Latch, new LatchAnswer(LatchState.NoAnswer));
        }

        internal void Receive(ChannelMessage message)
        {
            if (closed || !endpoint.Peers.IsCurrent(message.Connection) || message.Payload.Length < 25) return;
            using var reader = new BinaryReader(new MemoryStream(message.Payload, false));
            var op = (Op)reader.ReadByte();
            var id = reader.ReadInt64();
            if (id == 0 || reader.ReadInt64() != endpoint.World || reader.ReadInt64() != endpoint.Peers.Server) return;
            try
            {
                if (op <= Op.Take && Ready && id > 0) Serve(message.Connection, op, id, reader);
                else if (message.FromServer && op > Op.Take) Reply(op, id, reader);
            }
            catch (EndOfStreamException) { }
            catch (FormatException) { }
        }

        private bool Allowed(PeerIdentity identity, long player, RecordBook.Row row) =>
            player == 0 ? publicWorld : identity.ReportedPlayerId == player && Bound(row.Platform, Platform(identity));

        private void Serve(PeerConnection connection, Op op, long id, BinaryReader reader)
        {
            long peer = connection.Peer;
            if (!endpoint.Identify(peer, out var identity)) return;
            if (op == Op.Own || op == Op.World)
            {
                if (reader.BaseStream.Position != reader.BaseStream.Length) return;
                long player = op == Op.Own ? identity.ReportedPlayerId : 0;
                if ((op == Op.World || player != 0) && Ledger.Rows.TryGetValue(player, out var row) && Allowed(identity, player, row))
                    SendRecord(peer, id, player, row);
                else
                {
                    using var writer = Header(Op.Missing, id, Book.World, Book.Session);
                    channel.ToPeerKept(connection, Frame(writer), 5);
                }
                return;
            }
            string key = reader.ReadString();
            long token = reader.ReadInt64();
            double ttl = reader.ReadDouble();
            if (reader.BaseStream.Position != reader.BaseStream.Length || (op == Op.Claim && token != id)) return;
            if (!replies.TryGetValue(peer, out var cache)) replies.Add(peer, cache = new LatchReplies());
            if (!cache.Recent.TryGetValue(id, out var result))
            {
                result = new LatchAnswer(LatchState.Refused);
                if (id > cache.Highest - 128)
                {
                    if (!string.IsNullOrEmpty(Platform(identity)) && (!Ledger.Rows.TryGetValue(identity.ReportedPlayerId, out var bound) || Bound(bound.Platform, Platform(identity))))
                        result = Latch(op, key, identity.ReportedPlayerId, peer, Platform(identity), token, ttl);
                    cache.Highest = Math.Max(cache.Highest, id);
                    foreach (long old in cache.Recent.Keys.Where(q => q <= cache.Highest - 128).ToArray()) cache.Recent.Remove(old);
                    cache.Recent.Add(id, result);
                }
            }
            using var answer = Header(Op.Answer, id, Book.World, Book.Session);
            answer.Write((byte)result.State);
            answer.Write(result.Holder);
            double remaining = result.RemainingAt(endpoint.Now);
            answer.Write(remaining);
            channel.ToPeerKept(connection, Frame(answer), result.State == LatchState.Claimed ? Math.Min(5, remaining) : 5);
        }

        private void SendRecord(long peer, long id, long player, RecordBook.Row row)
        {
            bool local = peer == endpoint.Peers.Local;
            if (!endpoint.Peers.TryDirectConnection(peer, out var connection) && !local) return;
            var key = (peer, id);
            if (outbox.ContainsKey(key) && id != 0) return;
            if (id != 0 && outbox.Keys.Count(k => k.Peer == peer) >= 128) return;
            outbox[key] = new Delivery { Connection = connection, Local = local, Player = player, Bytes = row.Bytes, Row = row,
                Revision = row.Revision, Deadline = id == 0 ? double.PositiveInfinity : endpoint.Now + 5,
                Id = id == 0 ? -endpoint.Peers.NextRecordQuery() : id };
        }

        private void QueueRemoval(long player, string binding)
        {
            long id = -endpoint.Peers.NextRecordQuery();
            foreach (long peer in endpoint.Peers.Ready.Append(endpoint.Peers.Local))
            {
                var connection = endpoint.Peers.Connection(peer);
                if (!endpoint.Peers.IsCurrent(connection) || !endpoint.Identify(peer, out var who) ||
                    who.ReportedPlayerId != player || Platform(who) != binding) continue;
                if (!removals.TryGetValue(peer, out var queue)) removals.Add(peer, queue = new Queue<Removal>());
                queue.Enqueue(new Removal(connection, id, player, binding));
            }
        }

        private readonly struct Removal
        {
            internal readonly PeerConnection Connection;
            internal readonly long Id, Player;
            internal readonly string Binding;
            internal Removal(PeerConnection connection, long id, long player, string binding)
            { Connection = connection; Id = id; Player = player; Binding = binding; }
        }

        private sealed class Delivery
        {
            internal PeerConnection Connection;
            internal bool Local;
            internal long Player, Revision, Id;
            internal RecordBook.Row Row;
            internal byte[] Bytes;
            internal int Offset;
            internal double Deadline;
        }

        private readonly Dictionary<(long Peer, long Id), Delivery> outbox = new Dictionary<(long, long), Delivery>();
        private readonly Dictionary<long, Queue<Removal>> removals = new Dictionary<long, Queue<Removal>>();

        private void Flush()
        {
            if (removals.Count != 0) FlushRemovals();
            if (outbox.Count != 0) FlushRecords();
        }

        private void FlushRemovals()
        {
            foreach (var pair in removals.ToArray())
            {
                var queue = pair.Value;
                while (queue.Count != 0)
                {
                    var removal = queue.Peek();
                    if (endpoint.Peers.IsCurrent(removal.Connection) && endpoint.Identify(pair.Key, out var who) &&
                        who.ReportedPlayerId == removal.Player && Platform(who) == removal.Binding)
                    {
                        using var writer = Header(Op.Removed, removal.Id, Book.World, Book.Session);
                        writer.Write(removal.Player);
                        if (channel.ToPeer(removal.Connection, Frame(writer)) == SendResult.RateLimited) break;
                    }
                    queue.Dequeue();
                }
                if (queue.Count == 0) removals.Remove(pair.Key);
            }
        }

        private void FlushRecords()
        {
            foreach (var pair in outbox.ToArray())
            {
                var d = pair.Value;
                var (peer, id) = pair.Key;
                if ((!d.Local && !endpoint.Peers.IsCurrent(d.Connection)) || endpoint.Now >= d.Deadline ||
                    !endpoint.Identify(peer, out var who) || !Ledger.Rows.TryGetValue(d.Player, out var row) ||
                    row != d.Row || !Allowed(who, d.Player, row))
                {
                    outbox.Remove(pair.Key);
                    continue;
                }
                if (id == 0 && removals.ContainsKey(peer)) continue;
                do
                {
                    using var writer = Header(Op.Data, d.Id, Book.World, Book.Session);
                    writer.Write(d.Player);
                    writer.Write(d.Revision);
                    writer.Write(d.Bytes.Length);
                    writer.Write(d.Offset);
                    int count = Math.Min(Chunk, d.Bytes.Length - d.Offset);
                    writer.Write(d.Bytes, d.Offset, count);
                    var sent = d.Local ? channel.ToServer(Frame(writer)) : channel.ToPeer(d.Connection, Frame(writer));
                    if (sent == SendResult.RateLimited) break;
                    if (sent != SendResult.Sent && sent != SendResult.Queued) { outbox.Remove(pair.Key); break; }
                    d.Offset += count;
                    if (d.Offset == d.Bytes.Length) outbox.Remove(pair.Key);
                } while (d.Offset < d.Bytes.Length);
            }
        }

        private void Reply(Op op, long id, BinaryReader reader)
        {
            if (id < 0)
            {
                if (op == Op.Data) ReceivePart(id, null, reader);
                else if (op == Op.Removed)
                {
                    long player = reader.ReadInt64();
                    if (reader.BaseStream.Position == reader.BaseStream.Length && NewPush(player, id))
                        PublishPush(id, new RecordView(player, 0, Array.Empty<byte>(), endpoint.World, endpoint.Peers.Server));
                }
                return;
            }
            queries.TryGetValue(id, out var query);
            if (query == null) return;
            if (op == Op.Answer && query?.Latch != null)
            {
                var state = (LatchState)reader.ReadByte();
                var answer = new LatchAnswer(state, reader.ReadInt64(), remaining: reader.ReadDouble());
                queries.Remove(id);
                if (state == LatchState.Claimed) tokens[query.Key] = query.Token;
                if ((state == LatchState.Released || state == LatchState.Latched) && tokens.TryGetValue(query.Key, out long current) && current == query.Token) tokens.Remove(query.Key);
                Notify(query.Latch, answer);
            }
            else if (op == Op.Missing && query?.Read != null)
            {
                queries.Remove(id);
                Notify(query.Read, null);
            }
            else if (op == Op.Data && query.Read != null)
                ReceivePart(id, query, reader);
        }

        private bool NewPush(long player, long id) => player != 0 && id != long.MinValue &&
            (!lastPush.TryGetValue(player, out var last) || id < last) &&
            (!pushes.TryGetValue(player, out var partial) || id <= partial.Push);

        private void PublishPush(long id, RecordView view)
        {
            long player = view.Subject.PlayerId;
            lastPush[player] = id;
            pushes.Remove(player);
            foreach (var listener in listeners.ToArray()) Notify(listener, CopyView(view));
        }

        private void ReceivePart(long id, Query query, BinaryReader reader)
        {
            long player = reader.ReadInt64(), revision = reader.ReadInt64();
            int length = reader.ReadInt32(), offset = reader.ReadInt32();
            int count = (int)(reader.BaseStream.Length - reader.BaseStream.Position);
            if (revision <= 0 || length < 0 || length > 16384 || offset < 0 || offset % Chunk != 0 ||
                (offset >= length && !(offset == 0 && length == 0)) || Math.Min(Chunk, length - offset) != count) return;
            if (id < 0)
            {
                if (!NewPush(player, id)) return;
                pushes.TryGetValue(player, out query);
                if (query == null || id < query.Push) pushes[player] = query = new Query { Push = id };
            }
            else if ((query.Op == Op.World) != (player == 0)) return;
            if (query.Bytes == null)
            {
                query.Revision = revision;
                query.Player = player;
                query.Bytes = new byte[length];
            }
            if (query.Revision != revision || query.Player != player || query.Bytes.Length != length) return;
            reader.Read(query.Bytes, offset, count);
            query.Parts |= 1 << (offset / Chunk);
            int parts = Math.Max(1, (length + Chunk - 1) / Chunk);
            if (query.Parts != (1 << parts) - 1) return;
            var view = new RecordView(player, revision, query.Bytes, endpoint.World, endpoint.Peers.Server);
            if (id < 0) PublishPush(id, view);
            else
            {
                queries.Remove(id);
                Notify(query.Read, (RecordView?)view);
            }
        }
        private static RecordView CopyView(RecordView view) =>
            new RecordView(view.Subject.PlayerId, view.Revision, view.Bytes, view.WorldUid, view.Session);

        internal void Reset()
        {
            seenSession = seenWorld = 0;
            replies.Clear();
            outbox.Clear();
            removals.Clear();
            claims.Clear();
            serverWaiting.Clear();
            dirty.Clear();
            tokens.Clear();
            pushes.Clear();
            lastPush.Clear();
            var pending = queries.Values.ToArray();
            queries.Clear();
            foreach (var query in pending) Fail(query);
        }

        private double nextSweep;
        internal void Tick()
        {
            if (closed) return;
            if (seenSession != endpoint.Peers.Server || seenWorld != endpoint.World)
            {
                if (seenSession != 0) Reset();
                seenSession = endpoint.Peers.Server;
                seenWorld = endpoint.World;
            }
            if (queries.Count != 0) foreach (var pair in queries.Where(q => endpoint.Now >= q.Value.Deadline).ToArray())
                if (queries.Remove(pair.Key)) Fail(pair.Value);
            if (!Ready) return;
            if ((claims.Count != 0 || serverWaiting.Count != 0) && endpoint.Now >= nextSweep)
            {
                foreach (var claim in claims.Where(c => endpoint.Now >= c.Value.Until).ToArray()) claims.Remove(claim.Key);
                foreach (var wait in serverWaiting.Where(w => endpoint.Now >= w.Value).ToArray()) serverWaiting.Remove(wait.Key);
                nextSweep = endpoint.Now + 1;
            }
            if (dirty.Count == 0) { Flush(); return; }
            var peers = endpoint.Peers.Ready.Append(endpoint.Peers.Local).ToArray();
            foreach (var player in dirty)
            {
                if (player == 0) continue;
                var row = Ledger.Rows[player];
                foreach (var peer in peers)
                    if (endpoint.Identify(peer, out var who) && Allowed(who, player, row)) SendRecord(peer, 0, player, row);
            }
            dirty.Clear();
            Flush();
        }
    }
}

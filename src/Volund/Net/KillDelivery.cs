using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Volund.Control;

namespace Volund.Net
{
    internal static class KillWire
    {
        internal const int Maximum = CreditLedger.MaxBytes + 330;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static byte[] Encode(KillReport report)
        {
            byte[] frozen = CreditLedger.EncodeFrozen(report);
            if (frozen.Length > CreditLedger.MaxBytes || !OwnerWire.Fits(report.Lethal.Kind, 32) || !OwnerWire.Fits(report.Lethal.AttackerId, 32))
                return null;
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream, Utf8);
            w.Write((byte)1);
            bool complete = report.LethalMarkerComplete && OwnerWire.Fits(report.Lethal.Marker, 256);
            w.Write(complete);
            w.Write((ushort)frozen.Length);
            w.Write(frozen);
            w.Write(report.Lethal.Kind);
            w.Write(report.Lethal.AttackerId);
            w.Write(report.Lethal.ToolTier);
            byte[] marker = complete ? Utf8.GetBytes(report.Lethal.Marker ?? "") : Array.Empty<byte>();
            w.Write((ushort)marker.Length);
            w.Write(marker);
            return stream.ToArray();
        }

        private static string Text(BinaryReader r, int bytes, int limit)
        {
            if (bytes > limit || bytes > r.BaseStream.Length - r.BaseStream.Position) throw new FormatException();
            return Utf8.GetString(r.ReadBytes(bytes));
        }

        internal static KillReport Decode(byte[] payload, PeerConnection reporter)
        {
            if (payload == null || payload.Length > Maximum) return null;
            try
            {
                using var r = new BinaryReader(new MemoryStream(payload, false), Utf8);
                if (r.ReadByte() != 1) return null;
                byte flag = r.ReadByte();
                int size = r.ReadUInt16();
                if (flag > 1 || size > CreditLedger.MaxBytes || size > payload.Length - 4) return null;
                var ledger = CreditLedger.Decode(r.ReadBytes(size));
                if (ledger.DeathId == Guid.Empty || !ledger.Victim.IsValid) return null;
                var kind = Text(r, r.ReadByte(), 32);
                var attacker = Text(r, r.ReadByte(), 32);
                short tier = r.ReadInt16();
                var marker = Text(r, r.ReadUInt16(), 256);
                if (r.BaseStream.Position != r.BaseStream.Length || (flag == 0 && marker.Length != 0)) return null;
                var report = ledger.Report(new LethalHit(ledger.DeathId, kind, attacker, tier, marker), flag == 1, reporter);
                if (!Finite(report.At) || !Finite(report.Position.X) || !Finite(report.Position.Y) || !Finite(report.Position.Z) ||
                    report.Contributions.Any(c => !Finite(c.FirstAt) || !Finite(c.LastAt) || !Finite(c.Damage))) return null;
                return report;
            }
            catch (IOException) { return null; }
            catch (ArgumentException) { return null; }
            catch (FormatException) { return null; }
        }
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }

    internal interface IKillWorld
    {
        long Player(PeerConnection connection);
        double Now { get; }
        void Warn(string error);
    }

    internal sealed class KillDelivery : IDisposable
    {
        private sealed class Recent
        {
            private readonly HashSet<Guid> seen = new HashSet<Guid>();
            private readonly Queue<Guid> order = new Queue<Guid>();
            internal bool First(Guid id)
            {
                if (!seen.Add(id)) return false;
                order.Enqueue(id);
                if (order.Count > 2048) seen.Remove(order.Dequeue());
                return true;
            }
            internal void Clear() { seen.Clear(); order.Clear(); }
        }

        private const int PerPeer = 20;
        private readonly Recent submitted = new Recent(), credited = new Recent();
        internal readonly ReportWindow Reports = new ReportWindow();
        private readonly Queue<double> sends = new Queue<double>();
        // The connection generations a kill's notice was handed to, shared by that kill's sends, held entries and retries,
        // so one connection generation gets one frame per kill whichever contributor ID it reports. A connection is added
        // only when the notice entry of one distinct contributor ID is handed over, and that entry then ends, so the set
        // holds at most one connection per distinct non-zero contributor ID in the report. Only the kill's held and retry
        // entries refer to it, so it is released with the kill's last entry.
        private sealed class KillSends
        {
            internal readonly HashSet<PeerConnection> Sent = new();
        }
        // Until is the 5 s retry deadline; HoldUntil, the contributor's hold window, 60 s from forwarding.
        private readonly Queue<(PeerConnection Peer, long Player, byte[] Bytes, double Until, double HoldUntil, KillSends Kill)> retries = new();
        // On the server, notices for contributors no single connection reported when the kill was forwarded, oldest first.
        private const double HoldSeconds = 60;
        private const int HoldCapacity = 256;
        private readonly List<(long Player, byte[] Bytes, double Until, KillSends Kill)> held = new();
        private double nextHeld;
        internal int HeldNotices => held.Count;

        private static void ExpireRate(Queue<double> times, double now)
        {
            while (times.Count > 0 && times.Peek() <= now - 1) times.Dequeue();
        }
        // Both the sliding rate and the lifetime apply to distinct accepted IDs. Replays
        // do not move a kill's expiry or consume another slot in the global rate.
        internal sealed class ReportWindow
        {
            private readonly HashSet<Guid> seen = new HashSet<Guid>();
            private readonly Queue<(Guid Id, double At)> history = new Queue<(Guid, double)>();
            private readonly Queue<double> accepted = new Queue<double>();
            private int peak;
            internal int Count => seen.Count;
            internal int Capacity => seen.EnsureCapacity(0);
            internal bool Full => accepted.Count >= 64;
            internal void Expire(double now)
            {
                while (history.Count > 0 && history.Peek().At <= now - 1800)
                    seen.Remove(history.Dequeue().Id);
                if (peak > seen.Count * 2)
                {
                    history.TrimExcess();
                    seen.TrimExcess();
                    peak = seen.Count;
                }
                ExpireRate(accepted, now);
            }
            internal bool Admit(Guid id, double now)
            {
                Expire(now);
                if (accepted.Count >= 64 || !seen.Add(id)) return false;
                accepted.Enqueue(now);
                history.Enqueue((id, now));
                peak = Math.Max(peak, seen.Count);
                return true;
            }
            internal void Clear()
            {
                history.Clear(); seen.Clear(); accepted.Clear();
                Expire(0);
            }
        }
        private sealed class Reporter
        {
            internal readonly Queue<double> Arrivals = new();
            internal readonly Queue<double> Grants = new();
            internal int Pending;
        }
        private readonly Dictionary<PeerConnection,Reporter> rates = new();
        private readonly List<PeerConnection> departed = new List<PeerConnection>();
        private readonly List<ConsumerAction<KillReport>> serverListeners = new List<ConsumerAction<KillReport>>();
        private readonly List<ConsumerAction<KillReport>> clientListeners = new List<ConsumerAction<KillReport>>();
        private readonly List<(bool Notice, ChannelMessage Message, double Until)> incoming = new();
        internal int Staged => incoming.Count;
        internal int Reporters => rates.Count;
        internal int PendingSends => outgoing.Count;
        internal int PendingNotices => retries.Count;
        private readonly Queue<byte[]> outgoing = new Queue<byte[]>();
        private readonly PeerProtocol peers;
        private readonly IKillWorld world;
        private readonly CallbackGuard guard;
        internal readonly Channel Submission;
        private readonly Channel notice;
        private long session;
        private bool closed;

        internal KillDelivery(PeerProtocol peers, CallbackGuard guard, IKillWorld world)
        {
            this.peers = peers; this.world = world; this.guard = guard;
            session = peers.Session;
            Submission = peers.Open(new Source("volund", "kill-report.v1"), KillWire.Maximum, m => Receive(false, m));
            notice = peers.Open(new Source("volund", "kill-credit.v1"), KillWire.Maximum, m => Receive(true, m));
        }

        internal void Listen(bool server, Action<KillReport> listener, bool add)
        {
            if (listener == null) return;
            var list = server ? serverListeners : clientListeners;
            if (add) list.Add(new ConsumerAction<KillReport>(listener));
            else
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (!list[i].Wraps(listener)) continue;
                    list.RemoveAt(i);
                    break;
                }
            }
        }

        private void Session()
        {
            if (session == peers.Session) return;
            session = peers.Session;
            ClearSession();
        }
        private void ClearSession()
        {
            incoming.Clear(); outgoing.Clear(); rates.Clear();
            submitted.Clear(); credited.Clear(); Reports.Clear(); sends.Clear(); retries.Clear(); held.Clear();
        }
        internal void Submit(KillReport report)
        {
            Session();
            if (closed || report == null || !report.Victim.IsValid || peers.Local == 0 || outgoing.Count >= 64 || !submitted.First(report.KillId)) return;
            var wire = KillWire.Encode(report);
            if (wire != null) outgoing.Enqueue(wire);
        }

        internal void Receive(bool isNotice, ChannelMessage message)
        {
            Session();
            if (closed || !peers.IsCurrent(message.Connection)) return;
            if (isNotice)
            {
                if (!message.FromServer || message.Connection != peers.Connection(peers.Server)) return;
                if (incoming.Count >= 256) return;
            }
            else
            {
                if (!peers.IsServer) return;
                if (!rates.TryGetValue(message.Connection, out var reporter)) rates.Add(message.Connection, reporter = new Reporter());
                var hits = reporter.Arrivals;
                ExpireRate(hits, world.Now);
                if (hits.Count >= PerPeer || reporter.Pending >= 32) return;
                if (incoming.Count >= 256 && !MakeRoom(reporter)) return;
                reporter.Pending++;
                hits.Enqueue(world.Now);
            }
            incoming.Add((isNotice, message, world.Now + 5));
        }

        // At capacity a newcomer can displace the newest report from the largest backlog.
        // Keep the older reports' place and never evict a notice already addressed to the host.
        private bool MakeRoom(Reporter newcomer)
        {
            var largest = default(PeerConnection);
            int count = newcomer.Pending + 1;
            foreach (var pair in rates)
            {
                if (pair.Value.Pending <= count) continue;
                largest = pair.Key;
                count = pair.Value.Pending;
            }
            if (largest == default) return false;
            int index = incoming.FindLastIndex(item => !item.Notice && item.Message.Connection == largest);
            if (index < 0) return false;
            incoming.RemoveAt(index);
            rates[largest].Pending--;
            return true;
        }

        internal void Update()
        {
            Session();
            if (closed || guard.InCallback || guard.ShutdownPending || peers.Local == 0) return;
            Reports.Expire(world.Now);
            ExpireRate(sends, world.Now);
            if (retries.Count != 0) Retry();
            if (held.Count != 0) Redeliver();
            Sweep.Departed(rates, peers, departed);
            while (outgoing.Count > 0 && sends.Count < PerPeer && peers.IsCurrent(peers.Connection(peers.Server)))
            {
                var result = Submission.ToServer(outgoing.Peek());
                if (result == SendResult.RateLimited) break;
                if (result == SendResult.Sent || result == SendResult.Queued) sends.Enqueue(world.Now);
                outgoing.Dequeue();
            }
            if (incoming.Count == 0) return;
            foreach (var reporter in rates.Values) ExpireRate(reporter.Grants, world.Now);
            for (int n = incoming.Count; n > 0 && incoming.Count > 0; n--)
            {
                int index = NextMessage();
                if (index < 0) break;
                var (isNotice, msg, until) = incoming[index];
                incoming.RemoveAt(index);
                if (!peers.IsCurrent(msg.Connection)) continue;
                if (!isNotice && rates.TryGetValue(msg.Connection,out var senderBudget)) senderBudget.Pending--;
                if (!isNotice && world.Now >= until) continue;
                var report = KillWire.Decode(msg.Payload, isNotice ? default : msg.Connection);
                if (report == null || !(isNotice ? credited.First(report.KillId) : Reports.Admit(report.KillId, world.Now))) continue;
                if (!isNotice) rates[msg.Connection].Grants.Enqueue(world.Now);
                long receivedSession = session;
                foreach (var listener in (isNotice ? clientListeners : serverListeners).ToArray())
                {
                    if (closed || receivedSession != peers.Session) return;
                    if (!listener.Call<object>(guard, report, null, null, out string error)) return;
                    if (error != null) world.Warn(error);
                }
                if (!isNotice && !closed && receivedSession == peers.Session) Forward(report, msg.Payload);
            }
        }

        // Ties are FIFO. Leave valid reports staged when the sliding global window is full.
        private int NextMessage()
        {
            int best = -1, fewest = int.MaxValue;
            for (int i = 0; i < incoming.Count; i++)
            {
                var item = incoming[i];
                if (item.Notice || world.Now >= item.Until || !rates.TryGetValue(item.Message.Connection, out var reporter)) return i;
                if (Reports.Full || reporter.Grants.Count >= PerPeer || reporter.Grants.Count >= fewest) continue;
                fewest = reporter.Grants.Count;
                best = i;
                if (fewest == 0) break;
            }
            return best;
        }
        private void Forward(KillReport report, byte[] payload)
        {
            var recipients = report.Contributions.Where(c => c.PlayerId != 0).Select(c => c.PlayerId).ToHashSet();
            var destinations = Destinations(recipients);
            var kill = new KillSends();
            double holdUntil = world.Now + HoldSeconds;
            foreach (long player in recipients)
            {
                if (destinations.TryGetValue(player, out var connection) && connection != default) Send(connection, player, payload, holdUntil, kill);
                // No one connection reports this contributor now: hold the notice for when one does.
                else Hold((player, payload, holdUntil, kill));
            }
        }
        // Kept in deadline order, ties first come first; at the cap the earliest deadline leaves.
        private void Hold((long Player, byte[] Bytes, double Until, KillSends Kill) entry)
        {
            if (held.Count == 0) nextHeld = world.Now + 1;
            int at = held.Count;
            while (at > 0 && held[at - 1].Until > entry.Until) at--;
            held.Insert(at, entry);
            if (held.Count > HoldCapacity) held.RemoveAt(0);
        }
        // Exactly one ready connection (or this machine) whose current character reports the ID. Conflicting identity
        // reports do not identify one destination: the ID maps to the default connection.
        private Dictionary<long, PeerConnection> Destinations(HashSet<long> recipients)
        {
            var destinations = new Dictionary<long,PeerConnection>();
            foreach (long peer in peers.Ready.Prepend(peers.Local))
            {
                var connection = peers.Connection(peer);
                long player = world.Player(connection);
                if (!recipients.Contains(player)) continue;
                if (!destinations.TryAdd(player, connection)) destinations[player] = default;
            }
            return destinations;
        }
        // A connection generation the kill already reached is skipped: the entry is done.
        private void Send(PeerConnection connection, long player, byte[] payload, double holdUntil, KillSends kill)
        {
            if (!peers.IsCurrent(connection) || kill.Sent.Contains(connection)) return;
            var result = notice.ToPeer(connection, payload);
            if (result == SendResult.Sent || result == SendResult.Queued) kill.Sent.Add(connection);
            else if (result == SendResult.RateLimited && retries.Count < 1024)
                retries.Enqueue((connection, player, payload, world.Now + 5, holdUntil, kill));
        }
        // Each retry still needs its connection generation to be the one connection reporting the contributor. If it is
        // not, nothing is sent and the notice goes back to the hold while the contributor's 60 s last, else it is dropped.
        private void Retry()
        {
            var destinations = Destinations(retries.Select(r => r.Player).ToHashSet());
            for (int i = retries.Count; i > 0; i--)
            {
                var r = retries.Dequeue();
                if (r.Until <= world.Now || r.Kill.Sent.Contains(r.Peer)) continue;
                if (!peers.IsCurrent(r.Peer) || !destinations.TryGetValue(r.Player, out var only) || only != r.Peer)
                {
                    if (r.HoldUntil > world.Now) Hold((r.Player, r.Bytes, r.HoldUntil, r.Kill));
                    continue;
                }
                var result = notice.ToPeer(r.Peer, r.Bytes);
                if (result == SendResult.RateLimited) retries.Enqueue(r);
                else if (result == SendResult.Sent || result == SendResult.Queued) r.Kill.Sent.Add(r.Peer);
            }
        }
        // Held notices leave at their deadline, sending nothing; once a second the rest are resolved again.
        private void Redeliver()
        {
            while (held.Count > 0 && held[0].Until <= world.Now) held.RemoveAt(0);
            if (held.Count == 0 || world.Now < nextHeld) return;
            nextHeld = world.Now + 1;
            var destinations = Destinations(held.Select(h => h.Player).ToHashSet());
            int kept = 0;
            for (int i = 0; i < held.Count; i++)
            {
                var h = held[i];
                if (destinations.TryGetValue(h.Player, out var connection) && connection != default) Send(connection, h.Player, h.Bytes, h.Until, h.Kill);
                else held[kept++] = h;
            }
            held.RemoveRange(kept, held.Count - kept);
        }

        public void Dispose()
        {
            closed = true;
            Submission.Dispose(); notice.Dispose();
            ClearSession();
            serverListeners.Clear(); clientListeners.Clear();
        }
    }
}

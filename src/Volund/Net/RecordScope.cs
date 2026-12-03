using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Linq;
using System.Text;
using Volund.Control;
using Volund.Net;

namespace Volund.Net
{
    internal interface IRecordEndpoint
    {
        PeerProtocol Peers { get; }
        RecordBook Book { get; }
        // Every scope registered on this machine. Claims count against one shared limit per connection.
        IEnumerable<RecordScope> Scopes { get; }
        CallbackGuard Guard { get; }
        long World { get; }
        double Now { get; }
        IEnumerable<PeerIdentity> ConnectedCharacters { get; }
        bool Identify(long peer, out PeerIdentity identity);
        void Warn(string message);
    }
}

namespace Volund
{
    /// <summary>Game-thread access to one mod's progress in the current world.</summary>
    public sealed partial class RecordScope : IDisposable
    {
        private readonly IRecordEndpoint endpoint;
        private readonly Channel channel;
        private readonly string scope;
        private readonly bool publicWorld;
        private readonly int maxBytes;
        private bool closed, changing;
        internal bool Closed => closed;
        private readonly HashSet<long> dirty = new HashSet<long>();
        private readonly Dictionary<string, Claim> claims = new Dictionary<string, Claim>();
        private readonly HashSet<string> clientLatchKeys;
        private readonly string[] clientLatchPrefixes;
        // Keys the server's TryLatch met as claimed, and when each reservation lapses: the blocking claim's end plus
        // MaxClaimSeconds. While reserved, a client gets Busy and the server's next TryLatch takes the key.
        private readonly Dictionary<string, double> serverWaiting = new Dictionary<string, double>();
        internal int ServerWaits => serverWaiting.Count;
        private double nextBindingWarning;
        private sealed class Claim
        {
            internal long Peer, Player, Token;
            internal string Platform;
            internal double Until;
        }

        internal RecordScope(IRecordEndpoint endpoint, Source source, RecordOptions options)
        {
            if (!source.IsValid) throw new ArgumentException("Expected a valid record scope.", nameof(source));
            options ??= new RecordOptions();
            if (options.MaxBytes < 0 || options.MaxBytes > 16384) throw new ArgumentOutOfRangeException(nameof(options));
            clientLatchKeys = new HashSet<string>(options.ClientLatchKeys ?? Array.Empty<string>(), StringComparer.Ordinal);
            clientLatchPrefixes = (options.ClientLatchPrefixes ?? Array.Empty<string>()).ToArray();
            if (clientLatchKeys.Concat(clientLatchPrefixes).Any(key => !ValidKey(key)))
                throw new ArgumentException("Expected client latch keys and prefixes of 1 to 64 UTF-8 bytes.", nameof(options));
            this.endpoint = endpoint;
            publicWorld = options.WorldRecordPublic;
            maxBytes = options.MaxBytes;
            // Length-prefix the GUID so a slash in either source component stays unambiguous.
            scope = source.PluginGuid.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + source.PluginGuid + source.Name;
            using var hash = SHA256.Create();
            string channelName = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(scope)));
            channel = endpoint.Peers.Open(new Source("volund.records", channelName), PeerProtocol.MaxPayload, Receive);
            endpoint.Peers.Listen(false, Left, true);
        }

        private RecordBook Book => closed ? null : endpoint.Book;
        private RecordBook.Ledger Ledger => Book?.For(scope);
        /// <summary>True once this server has indexed the world's records. False before that, and for good once the scope
        /// is disposed, by the mod or by the library after a records outage; a disposed scope never becomes ready again.
        /// Read and write only while this is true: not ready is no answer about the data.</summary>
        public bool Ready => Book != null;
        /// <summary>A snapshot of the subjects with records on this server.</summary>
        public IEnumerable<RecordSubject> Subjects => Ledger?.Rows.Keys.Select(RecordSubject.From).ToArray() ?? Array.Empty<RecordSubject>();

        /// <summary>Read server memory. Each successful read owns its bytes. False means the record is absent only while
        /// <see cref="Ready"/> is true at the same moment; a scope that is not ready returns false for every subject.</summary>
        public bool TryRead(RecordSubject subject, out RecordView view)
        {
            var ledger = Ledger;
            view = default;
            if (ledger == null || !ledger.Rows.TryGetValue(subject.PlayerId, out var row)) return false;
            view = View(subject, row);
            return true;
        }

        private RecordView View(RecordSubject subject, RecordBook.Row row) =>
            new RecordView(subject.PlayerId, row.Revision, row.Bytes, Book.World, Book.Session);

        private static string Platform(PeerIdentity who) => string.IsNullOrEmpty(who.PlatformUser) ? who.ReportedPlatformUser : who.PlatformUser;
        private bool Bound(string bound, string platform)
        {
            if (!string.IsNullOrEmpty(platform) && (bound == "" || platform == bound)) return true;
            if (endpoint.Now >= nextBindingWarning)
            {
                nextBindingWarning = endpoint.Now + 10;
                endpoint.Warn("server-records: refused character access because the platform binding differs or is unavailable.");
            }
            return false;
        }

        /// <summary>Apply a grant. A first character write needs a connected account. A bound record also accepts grants while offline.</summary>
        public RecordWrite TryApply(RecordSubject subject, Guid grantId, Func<RecordView, byte[]> change) =>
            Apply(subject, null, null, grantId, change);

        private bool TryPlatform(RecordSubject subject, string bound, out string platform)
        {
            platform = bound;
            if (subject.IsWorld) return true;
            var connected = endpoint.ConnectedCharacters;
            if (connected == null) return false;
            foreach (var who in connected)
            {
                if (who.ReportedPlayerId != subject.PlayerId) continue;
                if (!Bound(platform, Platform(who))) return false;
                platform = Platform(who);
            }
            return platform != "";
        }

        private bool StillBound(RecordSubject subject, string bound, string platform, PeerConnection? connection)
        {
            if (!connection.HasValue) return TryPlatform(subject, bound, out var current) && current == platform;
            var observed = connection.Value;
            return endpoint.Peers.IsCurrent(observed) && endpoint.Identify(observed.Peer, out var who) &&
                who.ReportedPlayerId == subject.PlayerId && Platform(who) == platform;
        }

        /// <summary>Apply to the character reported by this particular live connection.</summary>
        public RecordWrite TryApply(PeerConnection connection, Guid grantId, Func<RecordView, byte[]> change)
        {
            if (!endpoint.Peers.IsCurrent(connection) || !endpoint.Identify(connection.Peer, out var who) || who.ReportedPlayerId == 0)
                return RecordWrite.Refused;
            return Apply(RecordSubject.Character(who.ReportedPlayerId), Platform(who), connection, grantId, change);
        }

        private RecordWrite Apply(RecordSubject subject, string platform, PeerConnection? connection, Guid grantId, Func<RecordView, byte[]> change)
        {
            var ledger = Ledger;
            if (ledger == null || change == null || changing) return RecordWrite.Refused;
            if (!ledger.Rows.TryGetValue(subject.PlayerId, out var row))
            {
                if (ledger.Rows.Count >= 4096) return RecordWrite.Refused;
                row = new RecordBook.Row();
            }
            if (connection.HasValue)
            {
                if (!Bound(row.Platform, platform)) return RecordWrite.Refused;
            }
            else if (!TryPlatform(subject, row.Platform, out platform)) return RecordWrite.Refused;
            if (row.Grants.Contains(grantId)) return RecordWrite.AlreadyApplied;
            if (row.Revision == long.MaxValue) return RecordWrite.Refused;
            changing = true;
            try
            {
                var callback = ConsumerFunc<RecordView, object, byte[]>.Narrowed(change);
                if (!callback.Call(endpoint.Guard, View(subject, row), null, null, 0, out var bytes, out var error) ||
                    error != null || bytes == null || bytes.Length > maxBytes || Ledger != ledger ||
                    !StillBound(subject, row.Platform, platform, connection))
                {
                    if (error != null) endpoint.Warn(error);
                    return RecordWrite.Refused;
                }
                row.Bytes = (byte[])bytes.Clone();
                row.Platform = platform;
                row.Revision++;
                if (row.Grants.Count == 1024) row.Grants.Dequeue();
                row.Grants.Enqueue(grantId);
                ledger.Rows[subject.PlayerId] = row;
                dirty.Add(subject.PlayerId);
                return RecordWrite.Applied;
            }
            finally { changing = false; }
        }

        /// <summary>Server administrator operation. Future reads and writes require the new platform ID.</summary>
        public bool Rebind(long playerId, string platformUser)
        {
            if (changing || playerId == 0 || string.IsNullOrEmpty(platformUser) || Ledger == null || !Ledger.Rows.TryGetValue(playerId, out var row)) return false;
            row.Platform = platformUser;
            dirty.Add(playerId);
            return true;
        }

        /// <summary>On the server, remove a record, its account binding and grant history. The next world save persists the removal.</summary>
        public bool Remove(RecordSubject subject)
        {
            long player = subject.PlayerId;
            if (changing || Book == null || !Book.Remove(scope, player, out var row)) return false;
            dirty.Remove(player);
            if (!subject.IsWorld) QueueRemoval(player, row.Platform);
            return true;
        }

        internal const int MaxLatches = 4096, MaxClaimsPerConnection = 16, MaxClaimSeconds = 60;
        private int LiveClaims(long peer, double now) => claims.Values.Count(c => c.Peer == peer && now < c.Until);
        private bool ClientMayLatch(string key) =>
            clientLatchKeys.Contains(key) || clientLatchPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal));
        internal static bool ValidKey(string key) => !string.IsNullOrEmpty(key) && key.Length <= 64 && Encoding.UTF8.GetByteCount(key) <= 64;
        /// <summary>Commit a world latch unless another caller already holds or has claimed it.</summary>
        public LatchAnswer TryLatch(string key, long holderPlayerId) => Latch(Op.Take, key, holderPlayerId, 0, "", 0, 0);

        private LatchAnswer Latch(Op op, string key, long player, long peer, string platform, long token, double ttl)
        {
            var ledger = Ledger;
            if (ledger == null || player == 0 || !ValidKey(key)) return new LatchAnswer(LatchState.Refused);
            if (peer != 0 && !ClientMayLatch(key)) return new LatchAnswer(LatchState.Refused);
            if (ledger.Latches.TryGetValue(key, out var latched)) return new LatchAnswer(LatchState.AlreadyLatched, latched.Holder);
            if (ledger.Latches.Count >= MaxLatches) return new LatchAnswer(LatchState.Refused);
            if (claims.TryGetValue(key, out var claim) && endpoint.Now >= claim.Until)
            {
                claims.Remove(key);
                claim = null;
            }
            if (serverWaiting.TryGetValue(key, out var reservedUntil) && endpoint.Now >= reservedUntil)
            {
                serverWaiting.Remove(key);
                reservedUntil = 0;
            }
            // A live claim gives every other caller Busy. When the server meets one, the key is reserved for the server
            // until that claim ends plus MaxClaimSeconds: no client is told Claimed for it meanwhile, so the server's next
            // TryLatch never ends a claim it granted, and a client re-claiming cannot hold the server off.
            if (claim != null && (op == Op.Take || claim.Peer != peer || claim.Player != player || claim.Platform != platform))
            {
                if (peer == 0 && reservedUntil == 0) serverWaiting[key] = claim.Until + MaxClaimSeconds;
                return Answer(LatchState.Busy, claim.Player, claim);
            }
            if (claim == null && peer != 0 && reservedUntil != 0)
                return new LatchAnswer(LatchState.Busy, 0, reservedUntil - endpoint.Now, reservedUntil);
            if (peer == 0) serverWaiting.Remove(key);
            if (op == Op.Claim)
            {
                if (!(ttl > 0) || double.IsInfinity(ttl)) return new LatchAnswer(LatchState.Refused);
                if (claim == null)
                {
                    // Expired claims stop counting at once, before any scope removes them.
                    if (endpoint.Scopes.Sum(scope => scope.LiveClaims(peer, endpoint.Now)) >= MaxClaimsPerConnection)
                        return new LatchAnswer(LatchState.Refused);
                    claims.Add(key, claim = new Claim { Peer = peer, Player = player, Platform = platform, Token = token, Until = endpoint.Now + Math.Min(ttl, MaxClaimSeconds) });
                }
                if (claim.Token != token) return Answer(LatchState.Busy, player, claim);
                return Answer(LatchState.Claimed, player, claim);
            }
            if (op != Op.Take && (claim == null || claim.Token != token)) return new LatchAnswer(LatchState.Refused);
            if (op == Op.Release)
            {
                EndClaimEarly(key);
                return new LatchAnswer(LatchState.Released, player);
            }
            claims.Remove(key);
            ledger.Latches.Add(key, (player, null));
            serverWaiting.Remove(key);
            return new LatchAnswer(LatchState.Latched, player);
        }

        private LatchAnswer Answer(LatchState state, long holder, Claim claim) =>
            new LatchAnswer(state, holder, claim.Until - endpoint.Now, claim.Until);

        private void EndClaimEarly(string key)
        {
            if (claims.Remove(key) && serverWaiting.TryGetValue(key, out double until))
                serverWaiting[key] = Math.Min(until, endpoint.Now + MaxClaimSeconds);
        }

        private void Left(PeerConnection connection)
        {
            replies.Remove(connection.Peer);
            foreach (var key in claims.Where(c => c.Value.Peer == connection.Peer).Select(c => c.Key).ToArray()) EndClaimEarly(key);
            if (!endpoint.Peers.IsServer && (endpoint.Peers.Server == 0 || connection.Peer == endpoint.Peers.Server)) Reset();
        }

        /// <summary>Stop serving requests. Stored records remain part of the world.</summary>
        public void Dispose()
        {
            if (closed) return;
            closed = true;
            channel.Dispose();
            endpoint.Peers.Listen(false, Left, false);
            Reset();
        }
    }
}

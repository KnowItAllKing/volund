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
        private readonly Source source;
        private readonly string scope;
        private readonly bool publicWorld;
        private readonly int maxBytes;
        private bool closed, changing, fullRecordsWarned, fullLatchesWarned;
        internal bool Closed => closed;
        private readonly HashSet<long> dirty = new HashSet<long>();
        private readonly Dictionary<string, Claim> claims = new Dictionary<string, Claim>();
        private readonly HashSet<string> clientLatchKeys;
        private readonly string[] clientLatchPrefixes;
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
            if (!source.IsValid || !WellFormed.Text(source.PluginGuid) || !WellFormed.Text(source.Name))
                throw new ArgumentException("Expected a valid record scope of well-formed text.", nameof(source));
            options ??= new RecordOptions();
            if (options.MaxBytes < 0 || options.MaxBytes > 16384) throw new ArgumentOutOfRangeException(nameof(options));
            clientLatchKeys = new HashSet<string>(options.ClientLatchKeys ?? Array.Empty<string>(), StringComparer.Ordinal);
            clientLatchPrefixes = (options.ClientLatchPrefixes ?? Array.Empty<string>()).ToArray();
            if (clientLatchKeys.Concat(clientLatchPrefixes).Any(key => !ValidKey(key)))
                throw new ArgumentException("Expected client latch keys and prefixes of well-formed text, 1 to 64 UTF-8 bytes.", nameof(options));
            this.endpoint = endpoint;
            this.source = source;
            publicWorld = options.WorldRecordPublic;
            maxBytes = options.MaxBytes;
            scope = source.PluginGuid.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + source.PluginGuid + source.Name;
            using var hash = SHA256.Create();
            string channelName = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(scope)));
            channel = endpoint.Peers.Open(new Source("volund.records", channelName), PeerProtocol.MaxPayload, Receive);
            endpoint.Peers.Listen(false, Left, true);
        }

        private RecordBook Book => closed ? null : endpoint.Book;
        private RecordBook.Ledger Ledger => Book?.For(scope);
        /// <summary>True once this server has indexed the world's records. False before that, always on a client, and for good
        /// once the scope is disposed, by the mod or by the library after a records outage; a disposed scope never becomes ready
        /// again. Check it before deciding from a server read or changing server memory: not ready is no answer about the data.
        /// Client requests go to the server and do not depend on it.</summary>
        public bool Ready => Book != null;
        /// <summary>A snapshot of the subjects with records on this server. Empty while the scope is not ready: check
        /// <see cref="Ready"/> before taking an empty snapshot as no records.</summary>
        public IEnumerable<RecordSubject> Subjects => Ledger?.Rows.Keys.Select(RecordSubject.From).ToArray() ?? Array.Empty<RecordSubject>();

        /// <summary>Read server memory. Each successful read owns its bytes. False means the record is absent only while
        /// <see cref="Ready"/> is true at the same moment; a scope that is not ready returns false for every subject. On false,
        /// <paramref name="view"/> is default and its bytes are null.
        /// This read finds a character's record by player ID alone and does not check the account it is bound to; to check
        /// a connection against that account, the account check the connection write makes, use
        /// <see cref="TryRead(PeerConnection, out RecordView)"/>.</summary>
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
        private static bool Admits(string bound, string platform) => !string.IsNullOrEmpty(platform) && (bound == "" || platform == bound);
        private bool Bound(string bound, string platform)
        {
            if (Admits(bound, platform)) return true;
            if (endpoint.Now >= nextBindingWarning)
            {
                nextBindingWarning = endpoint.Now + 10;
                endpoint.Warn("server-records: refused character access because the platform binding differs or is unavailable.");
            }
            return false;
        }

        /// <summary>Apply a grant. A first character write needs a connected account. A bound record also accepts grants while
        /// offline, but a connection of another account reporting the character makes the write return
        /// <see cref="RecordWrite.Refused"/>. A scope holds at most 4,096 records, its world record included,
        /// and logs one warning the first time it refuses a write for that reason.
        /// <para>Call on the ready server, outside a change callback of this scope, with a non-null
        /// <paramref name="change"/>; otherwise the call returns <see cref="RecordWrite.Refused"/>, even for a grant ID the
        /// record remembers. Once the binding and the grant ID have been checked, <paramref name="change"/> runs at once with
        /// the current record, or with revision zero and empty bytes for a first write, and returns the entire new payload. A
        /// null result, one longer than <see cref="RecordOptions.MaxBytes"/>, an exception, or a scope or binding that changed
        /// during the call gives <see cref="RecordWrite.Refused"/>. An applied write stores a copy of the bytes and remembers
        /// the grant ID among the record's last 1,024.</para></summary>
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

        private bool Reporting(PeerConnection connection, out PeerIdentity who)
        {
            who = default;
            return endpoint.Peers.IsCurrent(connection) && endpoint.Identify(connection.Peer, out who) && who.ReportedPlayerId != 0;
        }

        /// <summary>Apply to the character reported by this particular live connection.
        /// <para>The connection must be current and identified on the ready server and report a nonzero player ID, and its
        /// platform account must be the one the record is bound to (any account, for a character with no record). Otherwise
        /// the call returns <see cref="RecordWrite.Refused"/> before <paramref name="change"/> runs. The connection and its
        /// identity are checked again before the write is committed.</para>
        /// <para>Call outside a change callback of this scope, with a non-null <paramref name="change"/>; otherwise the call
        /// returns <see cref="RecordWrite.Refused"/>, even for a grant ID the record remembers. <paramref name="change"/> runs
        /// at once with the current record, or with revision zero and empty bytes for a first write, and returns the entire new
        /// payload. A null result, one longer than <see cref="RecordOptions.MaxBytes"/>, an exception, or a scope or binding
        /// that changed during the call gives <see cref="RecordWrite.Refused"/>. An applied write stores a copy of the bytes
        /// and remembers the grant ID among the record's last 1,024. A scope holds at most 4,096 records
        /// and logs one warning the first time it refuses a write for that reason.</para>
        /// <para>On a listen host, an exception from the game while reading the host's own player or account propagates to the
        /// caller. A remote connection's lookup is handled as any peer-channel call.</para></summary>
        public RecordWrite TryApply(PeerConnection connection, Guid grantId, Func<RecordView, byte[]> change)
        {
            if (!Reporting(connection, out var who)) return RecordWrite.Refused;
            return Apply(RecordSubject.Character(who.ReportedPlayerId), Platform(who), connection, grantId, change);
        }

        /// <summary>On the server, read the record of the character this live connection reports, only if that record is
        /// bound to this connection's account.
        /// <para>True, with the view <see cref="TryRead(RecordSubject, out RecordView)"/> gives for that character, exactly
        /// when <see cref="Ready"/> is true, the connection is current and identified, it reports a character, that character
        /// has a record in this scope, and the record's account is this connection's platform identity: the account check
        /// <see cref="TryApply(PeerConnection, Guid, Func{RecordView, byte[]})"/> makes. Otherwise false, with a default
        /// view.</para>
        /// <para>It writes nothing and emits no warning of its own; in particular, not the account-binding warning a refused
        /// write emits. A fault in the game's identity lookup is handled as it is for
        /// <see cref="TryApply(PeerConnection, Guid, Func{RecordView, byte[]})"/>: for a remote connection, as for any
        /// peer-channel call, which disables the peer channel and reports the fault once. On a listen host, an exception while
        /// reading the host's own player or account propagates to the caller.</para>
        /// <para>No record is false. Such a character is unbound, and the next write to it binds whichever account writes
        /// first.</para>
        /// <para>The account is the socket-bound <see cref="PeerIdentity.PlatformUser"/> where the backend has one, and
        /// otherwise the <see cref="PeerIdentity.ReportedPlatformUser"/> the client sent, so this answer is exactly as strong
        /// as the write's account check. For a remote connection, <c>Peers.TryIdentify(connection, out who)</c> gives the
        /// identity this read checks; a caller that needs a socket-bound account checks that its
        /// <see cref="PeerIdentity.PlatformUser"/> is not empty. <see cref="PeerIdentity.Backend"/> alone does not establish
        /// that Steam completed its ticket validation: the game can admit a Steam connection before Steam confirms the
        /// ticket. <c>Peers.TryIdentify</c> resolves remote connections only and returns false for a listen host's own
        /// connection. That connection reads a record bound to the host's local platform account, as the server resolves
        /// it from the local user.</para>
        /// <para>Two connections of different accounts may report the same character at once. Each is answered on its own:
        /// the one whose account the record is bound to reads true, the other false. The connection write applies the same
        /// account check to each, but a true read does not promise the write's outcome: the write can still refuse, for
        /// example on a record already at the highest revision.</para>
        /// <para>The answer is a snapshot. A <see cref="Rebind"/>, <see cref="Remove"/> or a first write can change it, so
        /// make the read in the same update as the write it guards; making it inside that write's change callback is
        /// allowed.</para></summary>
        public bool TryRead(PeerConnection connection, out RecordView view) => ReadBound(connection, out view, out _);

        /// <summary>On the server, read the record of the character this live connection reports, only if that record is
        /// bound to this connection's account, and say whether the record has already applied a grant.
        /// <para>True, with the view, under exactly the conditions of <see cref="TryRead(PeerConnection, out RecordView)"/>;
        /// otherwise false, with a default view and <paramref name="alreadyApplied"/> false. No record is false, and so is a
        /// connection of another account than the record's.</para>
        /// <para><paramref name="alreadyApplied"/> is true exactly when
        /// <see cref="TryApply(PeerConnection, Guid, Func{RecordView, byte[]})"/> with this connection, this grant ID and a
        /// non-null change, made in the same update, would answer <see cref="RecordWrite.AlreadyApplied"/> without running the
        /// change.
        /// The record remembers only its last 1,024 grants, so an evicted grant reads as not applied.</para>
        /// <para>It writes nothing and emits no warning of its own, as <see cref="TryRead(PeerConnection, out RecordView)"/>.
        /// <see cref="Remove"/> discards the record's grant history, and a record written again afterwards reports only the
        /// grants applied to it since. <see cref="Rebind"/> keeps the history: the new account reads the same answers,
        /// and the old account reads false.</para>
        /// <para>The answer is a snapshot. A write that applies, a <see cref="Rebind"/>, a <see cref="Remove"/> or a first
        /// write can change it, so make the read in the same update as the write it decides. Inside a change callback of this
        /// same scope <see cref="TryApply(PeerConnection, Guid, Func{RecordView, byte[]})"/> on this scope returns
        /// <see cref="RecordWrite.Refused"/>, so there <paramref name="alreadyApplied"/> still reports the record's grant
        /// history but not that write's answer: make the read outside this scope's change callbacks when it decides a grant
        /// on this scope.</para></summary>
        public bool TryRead(PeerConnection connection, Guid grantId, out RecordView view, out bool alreadyApplied)
        {
            bool read = ReadBound(connection, out view, out var row);
            alreadyApplied = read && row.Grants.Contains(grantId);
            return read;
        }

        private bool ReadBound(PeerConnection connection, out RecordView view, out RecordBook.Row row)
        {
            view = default;
            row = null;
            var ledger = Book?.Find(scope);
            if (ledger == null || !Reporting(connection, out var who) || !ledger.Rows.TryGetValue(who.ReportedPlayerId, out var found) ||
                found.Platform == "" || !Admits(found.Platform, Platform(who)))
                return false;
            row = found;
            view = View(RecordSubject.Character(who.ReportedPlayerId), row);
            return true;
        }

        private RecordWrite Apply(RecordSubject subject, string platform, PeerConnection? connection, Guid grantId, Func<RecordView, byte[]> change)
        {
            var ledger = Ledger;
            if (ledger == null || change == null || changing) return RecordWrite.Refused;
            if (!ledger.Rows.TryGetValue(subject.PlayerId, out var row))
            {
                if (ledger.Rows.Count >= MaxRecords)
                {
                    WarnFull(ref fullRecordsWarned, $"{MaxRecords} records, so a character without one gets none. Removing records makes room.");
                    return RecordWrite.Refused;
                }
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

        private void WarnFull(ref bool warned, string held)
        {
            if (warned) return;
            warned = true;
            endpoint.Warn($"server-records: scope {RecordBook.Quote(source.Name)} of {RecordBook.Quote(source.PluginGuid)} holds its {held}");
        }

        /// <summary>Server administrator operation: replace the platform ID a character record is bound to. Connection reads
        /// and writes, and the character's own client requests, then require the new platform ID.
        /// <see cref="TryRead(RecordSubject, out RecordView)"/> does not check it, and
        /// <see cref="TryApply(RecordSubject, Guid, Func{RecordView, byte[]})"/> still applies while no connection reports the
        /// character. Returns false and changes nothing when the scope is not ready, the record does not exist, the player ID is
        /// zero, the platform ID is null, empty or not well-formed text, or a change callback of this scope is running. The
        /// revision and grant history stay the same. With the next Volund update, or later while the connection's queue is
        /// full, every connected client that reports the character with the new account gets the record through
        /// <see cref="OwnChanged"/>, with its revision unchanged. The old account gets nothing, and nothing is kept for a
        /// client that joins later: it calls <see cref="RequestOwn"/>. No permission is checked and any other string is
        /// accepted: check the caller before exposing this in a command, and pass the platform ID in the form the server
        /// uses for that connection.</summary>
        public bool Rebind(long playerId, string platformUser)
        {
            if (changing || playerId == 0 || string.IsNullOrEmpty(platformUser) || !WellFormed.Text(platformUser) || Ledger == null ||
                !Ledger.Rows.TryGetValue(playerId, out var row)) return false;
            row.Platform = platformUser;
            dirty.Add(playerId);
            return true;
        }

        /// <summary>On the server, remove a record, its account binding and grant history. The next world save persists the
        /// removal. Returns false and changes nothing when the scope is not ready, the record is absent, or a change callback
        /// of this scope is running.</summary>
        public bool Remove(RecordSubject subject)
        {
            long player = subject.PlayerId;
            if (changing || Book == null || !Book.Remove(scope, player, out var row)) return false;
            dirty.Remove(player);
            if (!subject.IsWorld) QueueRemoval(player, row.Platform);
            return true;
        }

        internal const int MaxRecords = 4096, MaxLatches = 4096, MaxClaimsPerConnection = 16, MaxClaimSeconds = 60;
        private int LiveClaims(long peer, double now) => claims.Values.Count(c => c.Peer == peer && now < c.Until);
        private bool ClientMayLatch(string key) =>
            clientLatchKeys.Contains(key) || clientLatchPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal));
        internal static bool ValidKey(string key) =>
            !string.IsNullOrEmpty(key) && key.Length <= 64 && WellFormed.Text(key) && Encoding.UTF8.GetByteCount(key) <= 64;
        /// <summary>Commit a world latch unless another caller already holds or has claimed it. Call on the ready server with a
        /// nonzero holder ID and a key of well-formed text, 1 to 64 UTF-8 bytes, compared case-sensitively; otherwise
        /// <see cref="LatchState.Refused"/>. A new latch is refused once the scope holds 4,096, and the
        /// first refusal for that reason logs one warning. A
        /// <see cref="LatchState.Busy"/> answer reserves the key for the server until 60 seconds after the blocking claim ends
        /// (or is released, or its client leaves); the claim can still commit meanwhile if the scope holds fewer than 4,096
        /// latches (a commit to a full scope is refused and the claim stays live). A latch is kept in memory and written to the
        /// world at the next save.</summary>
        public LatchAnswer TryLatch(string key, long holderPlayerId) => Latch(Op.Take, key, holderPlayerId, 0, "", 0, 0);

        private LatchAnswer Latch(Op op, string key, long player, long peer, string platform, long token, double ttl)
        {
            var ledger = Ledger;
            if (ledger == null || player == 0 || !ValidKey(key)) return new LatchAnswer(LatchState.Refused);
            if (peer != 0 && !ClientMayLatch(key)) return new LatchAnswer(LatchState.Refused);
            if (ledger.Latches.TryGetValue(key, out var latched)) return new LatchAnswer(LatchState.AlreadyLatched, latched.Holder);
            if (op != Op.Release && ledger.Latches.Count >= MaxLatches)
            {
                WarnFull(ref fullLatchesWarned, $"{MaxLatches} latches, so a key without one gets none.");
                return new LatchAnswer(LatchState.Refused);
            }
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

        /// <summary>Stop serving requests. Stored records and latches remain part of the world. Before it returns, pending reads
        /// get null, pending latch requests get <see cref="LatchState.NoAnswer"/>, and on the server this scope's claims and
        /// reservations end.</summary>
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

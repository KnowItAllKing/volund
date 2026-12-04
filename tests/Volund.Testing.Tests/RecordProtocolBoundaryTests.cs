using System.Security.Cryptography;
using System.Text;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordProtocolBoundaryTests
{
    private static readonly Source Source = new("sample", "rows");
    private enum Operation : byte { Own, World, Claim, Commit, Release, Take, Missing, Data, Answer, Removed }

    private sealed class Session
    {
        internal readonly NetKit Kit = new(2);
        internal readonly RecordScope Server;
        internal readonly List<byte[]> Answers = new();
        internal KitMachine Client => Kit.Clients[0];
        internal Session(params string[] keys)
        {
            Server = Kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = keys });
            var name = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("6/samplerows")));
            foreach (var c in Kit.Clients)
                c.Open(new Source("volund.records", name), 8192, m => Answers.Add(m.Payload));
            for (int i = 0; i < 6; i++) Kit.Step();
            // A whole number keeps the server clock's sums exact, so a deadline rebuilt from a remaining time is exact.
            Kit.Elapsed = 100;
        }
        internal double AskedAt;
        internal static byte[] Message(NetKit kit, Operation op, long id, Action<BinaryWriter> append = null)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write((byte)op);
            writer.Write(id);
            writer.Write(kit.WorldUid);
            writer.Write(kit.Server.Peer);
            append?.Invoke(writer);
            return stream.ToArray();
        }
        internal void Deliver(Operation op, long id, Action<BinaryWriter> append = null, KitMachine from = null)
        {
            var handle = Kit.Server.Protocol.Connection((from ?? Client).Peer);
            Server.Receive(new ChannelMessage(handle, false, Message(Kit, op, id, append)));
        }
        internal void Request(Operation op, long id, string key, long token, double ttl = 0, KitMachine from = null)
        {
            AskedAt = Kit.Elapsed;
            Deliver(op, id, w => { w.Write(key); w.Write(token); w.Write(ttl); }, from);
        }
        // The wire carries the time remaining when the server answered; Until rebuilds the server's deadline for the test.
        internal (LatchState State, long Holder, double Until) Answer()
        {
            var (state, holder, remaining) = Raw();
            return (state, holder, remaining > 0 ? AskedAt + remaining : 0);
        }
        internal (LatchState State, long Holder, double Remaining) Raw()
        {
            Kit.Step();
            var bytes = Assert.Single(Answers);
            Answers.Clear();
            Assert.Equal((byte)Operation.Answer, bytes[0]);
            return ((LatchState)bytes[25], BitConverter.ToInt64(bytes, 26), BitConverter.ToDouble(bytes, 34));
        }
    }

    [Fact]
    public void OnePrivateCandidateIsFilteredAndPeerEnvelopesNeverConsultMembership()
    {
        var v = new VehicleVisibility<int,int>(i => i);
        v.Ids.Add(7);
        var candidates = new List<int> { 3, 7 };
        var invalid = new HashSet<int> { 7 };
        var forced = new HashSet<int> { 7 };
        v.Filter(candidates, invalid, forced);
        Assert.Equal(new[] { 3 }, candidates);
        Assert.Empty(invalid);
        Assert.Empty(forced);
        var context = new ProtectedKeys();
        var old = context.Enter(true);
        foreach (int id in new[] { 7, 9 }) Assert.True(context.AllowRoute<int>(id, _ => throw new Exception()));
        var incoming = context.Enter(false);
        Assert.False(context.AllowRoute(7, id => !v.Ids.Contains(id)));
        context.Restore(incoming);
        Assert.True(context.AllowRoute<int>(7, _ => throw new Exception()));
        context.Restore(old);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1025, 1025, 0)]
    [InlineData(1, 1, 16385)]
    public void RejectsInvalidDurableHistoryAndSize(long revision, int count, int length)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1); writer.Write(""); writer.Write(revision); writer.Write(count);
        for (int i = 0; i < count; i++) writer.Write(Guid.NewGuid().ToByteArray());
        writer.Write(new byte[length]);
        Assert.Throws<InvalidDataException>(() => RecordBook.Row.Decode(new object(), stream.ToArray()));
    }

    [Fact]
    public void WorldSwitchDuringGrantDiscardsTheCallbackResult()
    {
        var s = new Session();
        Assert.Equal(RecordWrite.Refused, s.Server.TryApply(RecordSubject.World, Guid.NewGuid(), _ =>
        {
            s.Kit.SwitchWorld(2);
            return new byte[] { 8 };
        }));
        Assert.Empty(s.Kit.Server.Records(Source).Subjects);
    }

    [Fact]
    public void ConnectionMustBeCurrentBeforeAndAfterACallbackEvenIfIdentityIsUnchanged()
    {
        var s = new Session();
        var old = s.Kit.Server.Protocol.Connection(s.Client.Peer);
        Assert.Equal(RecordWrite.Refused, s.Server.TryApply(old, Guid.NewGuid(), _ =>
        {
            s.Kit.Relog(s.Client, s.Client.Peer);
            for (int i = 0; i < 5; i++) s.Kit.Step();
            return new byte[] { 1 };
        }));
        int calls = 0;
        Assert.Equal(RecordWrite.Refused, s.Server.TryApply(old, Guid.NewGuid(), _ => { calls++; return new byte[] { 2 }; }));
        Assert.Equal(0, calls);
        var current = s.Kit.Server.Protocol.Connection(s.Client.Peer);
        Assert.True(s.Kit.RunUntilServerHasCharacter(s.Client));
        Assert.Equal(RecordWrite.Applied, s.Server.TryApply(current, Guid.NewGuid(), _ => new byte[1]));
        bool rebound = true;
        Assert.Equal(RecordWrite.Applied, s.Server.TryApply(current, Guid.NewGuid(), _ =>
        {
            rebound = s.Server.Rebind(s.Client.ReportedPlayerId, "new account");
            return Array.Empty<byte>();
        }));
        Assert.False(rebound);
    }

    [Fact]
    public void ExpiryTokenConnectionPlatformAndOperationMustAllMatch()
    {
        var s = new Session("k");
        var other = s.Kit.Clients[1];
        other.ReportedPlayerId = s.Client.ReportedPlayerId;
        other.PlatformUser = s.Client.PlatformUser;
        Assert.True(s.Kit.RunUntilServerHasCharacter(other));
        var now = s.Kit.Elapsed;
        s.Request(Operation.Claim, 1, "k", 1, 2);
        var claim = s.Answer();
        Assert.Equal(LatchState.Claimed, claim.State);
        Assert.Equal(now + 2, claim.Until);
        s.Request(Operation.Take, 2, "k", 1);
        Assert.Equal(LatchState.Busy, s.Answer().State);
        s.Request(Operation.Claim, 3, "k", 3, 30);
        Assert.Equal((LatchState.Busy, claim.Holder, claim.Until), s.Answer());
        s.Request(Operation.Commit, 4, "k", 1, from: other);
        Assert.Equal(LatchState.Busy, s.Answer().State);
        s.Client.PlatformUser += "-new";
        s.Request(Operation.Commit, 5, "k", 1);
        Assert.Equal(LatchState.Busy, s.Answer().State);
        s.Client.PlatformUser = other.PlatformUser;
        s.Request(Operation.Commit, 6, "k", 99);
        Assert.Equal(LatchState.Refused, s.Answer().State);
        s.Kit.Elapsed = claim.Until;
        s.Request(Operation.Commit, 7, "k", 1);
        Assert.Equal(LatchState.Refused, s.Answer().State);
    }

    [Fact]
    public void ARepeatedClaimAnswerIsMeasuredAgainWhenItIsSent()
    {
        var s = new Session("k");
        s.Request(Operation.Claim, 1, "k", 1, 30);
        double deadline = s.AskedAt + 30;
        Assert.Equal((LatchState.Claimed, s.Client.ReportedPlayerId, 30d), s.Raw());
        s.Kit.Elapsed = 112;
        s.Request(Operation.Claim, 1, "k", 1, 30);
        var again = s.Raw();
        Assert.Equal(LatchState.Claimed, again.State);
        Assert.Equal(deadline - 112, again.Remaining, 9);
        s.Kit.Elapsed = 112;
        s.Kit.JumpWorldTime(5000);
        s.Request(Operation.Claim, 1, "k", 1, 30);
        Assert.Equal(deadline - 112, s.Raw().Remaining, 9);
    }

    [Fact]
    public void DuplicatedCommitKeepsOriginalReplyUntilThe128IdWindowCloses()
    {
        var s = new Session("a", "b", "c", "d");
        s.Request(Operation.Claim, 1, "a", 2, 10);
        s.Kit.Step();
        Assert.Empty(s.Answers);
        s.Request(Operation.Claim, 1, "a", 1, 10);
        Assert.Equal(LatchState.Claimed, s.Answer().State);
        s.Request(Operation.Commit, 2, "a", 1);
        Assert.Equal(LatchState.Latched, s.Answer().State);
        s.Request(Operation.Commit, 2, "a", 1);
        Assert.Equal(LatchState.Latched, s.Answer().State);
        s.Request(Operation.Take, 129, "b", 0);
        Assert.Equal(LatchState.Latched, s.Answer().State);
        s.Request(Operation.Commit, 2, "a", 1);
        Assert.Equal(LatchState.Latched, s.Answer().State);
        s.Request(Operation.Take, 130, "c", 0);
        Assert.Equal(LatchState.Latched, s.Answer().State);
        s.Request(Operation.Commit, 2, "a", 1);
        Assert.Equal(LatchState.Refused, s.Answer().State);
        s.Kit.Relog(s.Client, s.Client.Peer);
        for (int i = 0; i < 6; i++) s.Kit.Step();
        s.Request(Operation.Take, 2, "d", 0);
        Assert.Equal(LatchState.Latched, s.Answer().State);
        Assert.Equal(s.Client.ReportedPlayerId, s.Server.TryLatch("d", 6).Holder);
    }

    [Fact]
    public void LatchAccessChecksTheCharacterBindingAndLimitsWarnings()
    {
        var s = new Session("k");
        var p = RecordSubject.Character(s.Client.ReportedPlayerId);
        Assert.Equal(RecordWrite.Applied, s.Server.TryApply(p, Guid.NewGuid(), _ => new byte[1]));
        s.Client.PlatformUser = "different";
        for (int i = 1; i <= 6; i++)
        {
            s.Request(Operation.Take, i, "k", 0);
            Assert.Equal(LatchState.Refused, s.Answer().State);
        }
        Assert.Single(s.Kit.Trace, t => t.Data.Contains("binding"));
        s.Kit.Step(11);
        s.Request(Operation.Take, 7, "k", 0);
        Assert.Equal(LatchState.Refused, s.Answer().State);
        Assert.Equal(2, s.Kit.Trace.Count(t => t.Data.Contains("binding")));
        Assert.Equal(LatchState.Latched, s.Server.TryLatch("k", 6).State);
    }

    [Fact]
    public void ClientLimitsDefaultToNoKeysAndMeasureUtf8Bytes()
    {
        var s = new Session();
        s.Request(Operation.Take, 1, "k", 0);
        Assert.Equal(LatchState.Refused, s.Answer().State);
        var key = new string('é', 32);
        var accepted = new Session(key);
        accepted.Request(Operation.Take, 1, key, 0);
        Assert.Equal(LatchState.Latched, accepted.Answer().State);
        Assert.Equal(LatchState.Refused, accepted.Server.TryLatch(key + "a", 1).State);
        Assert.Throws<ArgumentException>(() => accepted.Kit.Server.Records(new Source("other", "rows"),
            new RecordOptions { ClientLatchKeys = new[] { key + "a" } }));
        var client = s.Client.Records(new Source("other", "rows"));
        LatchAnswer? invalid = null;
        client.RequestLatch(key + "a", 0, a => invalid = a);
        Assert.Equal(LatchState.Refused, invalid!.Value.State);
        foreach (string prefix in new[] { "", " ", "   " })
            Assert.Throws<ArgumentException>(() => s.Kit.Server.ProtectWorldKeys(Source, prefix));
    }

    [Fact]
    public void ScopeCapAndSharedConnectionReservationsAreIndependent()
    {
        var keys = Enumerable.Range(0, 17).Select(i => "k" + i).ToArray();
        var s = new Session(keys);
        var cross = new Source("second", "scope");
        var other = s.Kit.Server.Records(cross, new RecordOptions { ClientLatchKeys = keys });
        var client = s.Client.Records(cross);
        for (int i = 0; i < 16; i++)
        {
            s.Request(Operation.Claim, i + 1, keys[i], i + 1, 1e30);
            var now = s.Kit.Elapsed;
            Assert.Equal((LatchState.Claimed, s.Client.ReportedPlayerId, now + 60), s.Answer());
        }
        LatchAnswer? answer = null;
        client.RequestLatch(keys[16], 60, a => answer = a);
        Assert.True(s.Kit.RunUntil(() => answer.HasValue, 1));
        Assert.Equal(LatchState.Refused, answer.Value.State);
        s.Kit.Disconnect(s.Client);
        s.Kit.Step();
        Assert.Equal(LatchState.Latched, s.Server.TryLatch(keys[0], 9).State);
        for (int i = 0; i < 4096; i++) Assert.Equal(LatchState.Latched, other.TryLatch("permanent" + i, i + 1).State);
        Assert.Equal(LatchState.Refused, other.TryLatch("full", 1).State);
        Assert.Equal(LatchState.AlreadyLatched, other.TryLatch("permanent0", 1).State);
    }

    [Fact]
    public void SenderOutboxHas128ReadSlotsAndDiscardsLateDeliveries()
    {
        var s = new Session();
        Assert.Equal(RecordWrite.Applied, s.Server.TryApply(RecordSubject.Character(s.Client.ReportedPlayerId),
            Guid.NewGuid(), _ => new byte[] { 7 }));
        for (int i = 0; i < 4; i++) s.Kit.Step();
        s.Answers.Clear();
        s.Deliver(Operation.Own, 300, w => w.Write((byte)1));
        for (int i = 1; i <= 129; i++) s.Deliver(Operation.Own, i);
        for (int i = 0; i < 4; i++) s.Kit.Step();
        Assert.Equal(Enumerable.Range(1, 128).Select(i => (long)i), s.Answers.Select(b => BitConverter.ToInt64(b, 1)));
        s.Answers.Clear();
        s.Deliver(Operation.Own, 301);
        s.Kit.Elapsed += 5;
        for (int i = 0; i < 4; i++) s.Kit.Step();
        Assert.Empty(s.Answers);
    }

    [Fact]
    public void ClientBoundsAndValidatesSnapshotPartsBeforeDelivering()
    {
        var kit = new NetKit(1);
        var c = kit.Clients[0];
        var scope = c.Records(Source);
        for (int i = 0; i < 6; i++) kit.Step();
        int calls = 0;
        RecordView? received = null;
        for (int i = 0; i < 128; i++) scope.RequestOwn(v => { calls++; received = v; });
        Assert.Equal(0, calls);
        scope.RequestOwn(_ => calls++);
        Assert.Equal(1, calls);
        void Part(long player, int length, int offset)
        {
            var data = Session.Message(kit, Operation.Data, 1, w =>
            {
                w.Write(player); w.Write(1L); w.Write(length); w.Write(offset);
                w.Write(new byte[Math.Min(6000, length - offset)]);
            });
            scope.Receive(new ChannelMessage(c.Protocol.Connection(kit.Server.Peer), true, data));
        }
        Part(0, 0, 0);
        Assert.Equal(1, calls);
        foreach (int offset in new[] { 0, 6000, 12000 }) Part(c.ReportedPlayerId, 16385, offset);
        Assert.Equal(1, calls);
        Part(c.ReportedPlayerId, 1, 0);
        Assert.Equal(2, calls);
        Assert.Single(received!.Value.Bytes);
    }

    private static RecordScope Second(Session s, params string[] keys) =>
        s.Kit.Server.Records(new Source("second", "rows"), new RecordOptions { ClientLatchKeys = keys });
    private static void Claim(Session s, RecordScope scope, long id, string key, double ttl) =>
        scope.Receive(new ChannelMessage(s.Kit.Server.Protocol.Connection(s.Client.Peer), false,
            Session.Message(s.Kit, Operation.Claim, id, w => { w.Write(key); w.Write(id); w.Write(ttl); })));

    [Fact]
    public void AnExpiredClaimStopsCountingBeforeAnyScopeRemovesIt()
    {
        var keys = Enumerable.Range(0, 17).Select(i => "k" + i).ToArray();
        var s = new Session(keys);
        var second = Second(s, keys);
        for (int i = 0; i < 16; i++) Claim(s, s.Server, i + 1, keys[i], 2);
        Claim(s, second, 17, keys[16], 2);
        Assert.Equal(LatchState.Latched, second.TryLatch(keys[16], 9).State);
        s.Kit.Elapsed += 2;
        Claim(s, second, 18, "k0", 2);
        Assert.Equal(LatchState.Busy, second.TryLatch("k0", 9).State);
    }

    [Fact]
    public void ADisposedScopesClaimsStopCountingAtOnce()
    {
        var keys = Enumerable.Range(0, 17).Select(i => "k" + i).ToArray();
        var s = new Session(keys);
        var second = Second(s, keys);
        for (int i = 0; i < 16; i++) Claim(s, s.Server, i + 1, keys[i], 30);
        s.Server.Dispose();
        Claim(s, second, 17, keys[16], 30);
        Assert.Equal(LatchState.Busy, second.TryLatch(keys[16], 9).State);
    }

    [Fact]
    public void ClaimsOfOtherConnectionsDoNotCount()
    {
        var keys = Enumerable.Range(0, 17).Select(i => "k" + i).ToArray();
        var s = new Session(keys);
        var other = s.Kit.Clients[1];
        for (int i = 0; i < 16; i++) s.Request(Operation.Claim, i + 1, keys[i], i + 1, 30, other);
        s.Kit.Step();
        Claim(s, s.Server, 17, keys[16], 30);
        Assert.Equal(LatchState.Busy, s.Server.TryLatch(keys[16], 9).State);
    }

    [Fact]
    public void ClientLatchListsAreCopiedAtRegistration()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 6; i++) kit.Step();
        string[] keys = { "door" }, prefixes = { "race." };
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = keys, ClientLatchPrefixes = prefixes });
        var client = kit.Clients[0].Records(Source);
        keys[0] = "gate";
        prefixes[0] = "other.";
        var answers = new List<LatchState>();
        foreach (var key in new[] { "door", "race.1", "gate", "other.1" }) client.RequestLatch(key, 0, a => answers.Add(a.State));
        Assert.True(kit.RunUntil(() => answers.Count == 4, 6));
        Assert.Equal(new[] { LatchState.Latched, LatchState.Latched, LatchState.Refused, LatchState.Refused }, answers);
        Assert.Equal(LatchState.Latched, server.TryLatch("gate", 2).State);
    }

    [Fact]
    public void AMessageFromAReplacedConnectionIsIgnored()
    {
        var s = new Session("k");
        var old = s.Kit.Server.Protocol.Connection(s.Client.Peer);
        s.Kit.Relog(s.Client, s.Client.Peer);
        for (int i = 0; i < 6; i++) s.Kit.Step();
        s.Answers.Clear();
        s.Server.Receive(new ChannelMessage(old, false, Session.Message(s.Kit, Operation.Take, 1, w => { w.Write("k"); w.Write(0L); w.Write(0.0); })));
        s.Kit.Step();
        Assert.Empty(s.Answers);
        Assert.Equal(LatchState.Latched, s.Server.TryLatch("k", 9).State);
    }

    [Fact]
    public void ARecordAtTheLastRevisionRefusesFurtherGrantsAndKeepsItsBytes()
    {
        var kit = new NetKit(0);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 1 }));
        kit.SaveWorld();
        var row = new RecordBook.Row { Revision = long.MaxValue, Bytes = new byte[] { 7 } };
        for (int i = 0; i < 1024; i++) row.Grants.Enqueue(Guid.NewGuid());
        kit.RecordProtectionAvailable = false;
        kit.CrashServer();
        kit.RecordVehicle(0).Data["payload"] = row.Encode();
        kit.SaveWorld();
        kit.RecordProtectionAvailable = true;
        kit.CrashServer();
        scope = kit.Server.Records(Source);
        int calls = 0;
        Assert.Equal(RecordWrite.Refused, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => { calls++; return new byte[] { 8 }; }));
        Assert.Equal(0, calls);
        Assert.True(scope.TryRead(RecordSubject.World, out var view));
        Assert.Equal((long.MaxValue, 7), (view.Revision, view.Bytes.Single()));
        kit.SaveWorld();
        kit.CrashServer();
        Assert.True(kit.Server.Records(Source).TryRead(RecordSubject.World, out view));
        Assert.Equal(long.MaxValue, view.Revision);
    }

    [Fact]
    public void AResetForgetsTheServersReservationTogetherWithTheClaims()
    {
        var s = new Session("a");
        s.Request(Operation.Claim, 1, "a", 1, 10);
        var first = s.Answer();
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);
        s.Server.Reset();
        s.Kit.Elapsed = first.Until;
        s.Request(Operation.Claim, 2, "a", 2, 10);
        Assert.Equal(LatchState.Claimed, s.Answer().State);
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);
    }

    [Fact]
    public void ChainedClaimsKeepAnotherClientBusyUntilCommitted()
    {
        var s = new Session("a");
        var other = s.Kit.Clients[1];
        s.Request(Operation.Claim, 1, "a", 1, 10);
        var first = s.Answer();
        s.Request(Operation.Take, 1, "a", 0, from: other);
        Assert.Equal(LatchState.Busy, s.Answer().State);
        s.Kit.Elapsed = first.Until;
        s.Request(Operation.Claim, 2, "a", 2, 10);
        Assert.Equal(LatchState.Claimed, s.Answer().State);
        s.Request(Operation.Take, 2, "a", 0, from: other);
        Assert.Equal(LatchState.Busy, s.Answer().State);
        s.Request(Operation.Commit, 3, "a", 2);
        Assert.Equal(LatchState.Latched, s.Answer().State);
    }

    // Once the server's TryLatch met a claim, the key is reserved for the server until that claim ends plus 60 seconds:
    // a new client claim gets Busy, never Claimed, and the server's next TryLatch wins. After that the reservation lapses.
    [Theory]
    [InlineData(0, true)]
    [InlineData(5, true)]
    [InlineData(59.9, true)]
    [InlineData(60, false)]
    [InlineData(3600, false)]
    public void TheServersReservationOutlivesTheClaimItMetByOneClaimLifetime(double after, bool reserved)
    {
        var s = new Session("a");
        s.Request(Operation.Claim, 1, "a", 1, 10);
        var first = s.Answer();
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);
        s.Kit.Elapsed = first.Until + after;
        s.Request(Operation.Claim, 2, "a", 2, 10);
        var second = s.Answer();
        if (reserved)
        {
            Assert.Equal((LatchState.Busy, 0L), (second.State, second.Holder));
            Assert.Equal((LatchState.Latched, 7L), (s.Server.TryLatch("a", 7).State, s.Server.TryLatch("a", 8).Holder));
            return;
        }
        Assert.Equal(LatchState.Claimed, second.State);
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);
        s.Request(Operation.Commit, 3, "a", 2);
        Assert.Equal((LatchState.Latched, s.Client.ReportedPlayerId), (s.Answer().State, s.Server.TryLatch("a", 7).Holder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleasingOrDisconnectingStartsTheSixtySecondReservationBound(bool disconnect)
    {
        var s = new Session("a");
        s.Request(Operation.Claim, 1, "a", 1, 60);
        Assert.Equal(LatchState.Claimed, s.Answer().State);
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);

        if (disconnect)
        {
            s.Kit.Elapsed = 109.875;
            s.Kit.Disconnect(s.Client);
            s.Kit.Step(.125f);
        }
        else
        {
            s.Kit.Elapsed = 110;
            s.Request(Operation.Release, 2, "a", 1);
            Assert.Equal(LatchState.Released, s.Answer().State);
        }

        var other = s.Kit.Clients[1];
        s.Kit.Elapsed = 169.875;
        s.Request(Operation.Claim, 1, "a", 1, 5, other);
        Assert.Equal((LatchState.Busy, 0L, 170d), s.Answer());
        s.Kit.Elapsed = 170;
        s.Request(Operation.Claim, 2, "a", 2, 5, other);
        Assert.Equal(LatchState.Claimed, s.Answer().State);
    }

    [Fact]
    public void TheServerTakesAKeyOnceTheClaimItMetHasExpired()
    {
        var s = new Session("a");
        s.Request(Operation.Claim, 1, "a", 1, 10);
        var first = s.Answer();
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);
        s.Kit.Elapsed = first.Until;
        Assert.Equal((LatchState.Latched, 7L), (s.Server.TryLatch("a", 7).State, s.Server.TryLatch("a", 8).Holder));
    }

    // The blocking claim itself can still commit during the server's wait.
    [Fact]
    public void TheClaimTheServerMetCanStillCommit()
    {
        var s = new Session("a");
        s.Request(Operation.Claim, 1, "a", 1, 10);
        Assert.Equal(LatchState.Claimed, s.Answer().State);
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);
        s.Request(Operation.Commit, 2, "a", 1);
        Assert.Equal(LatchState.Latched, s.Answer().State);
        Assert.Equal(LatchState.AlreadyLatched, s.Server.TryLatch("a", 7).State);
    }

    // A client re-claiming at each expiry cannot hold the server off: after the first claim it gets Busy.
    [Fact]
    public void AClientReclaimingAtEachExpiryCannotHoldTheServerOff()
    {
        var s = new Session("a");
        s.Request(Operation.Claim, 1, "a", 1, 10);
        var first = s.Answer();
        Assert.Equal(LatchState.Busy, s.Server.TryLatch("a", 7).State);
        for (int i = 0; i < 5; i++)
        {
            s.Kit.Elapsed = first.Until + 10 * i;
            s.Request(Operation.Claim, 2 + i, "a", 2 + i, 10);
            Assert.Equal(LatchState.Busy, s.Answer().State);
        }
        s.Kit.Elapsed = first.Until + 59;
        Assert.Equal(LatchState.Latched, s.Server.TryLatch("a", 7).State);
    }

    // The release-candidate review's probe: client A claims and the server meets it; A releases early; client B asks
    // after A's deadline. B is never told Claimed only to meet AlreadyLatched: it gets Busy and the server takes the key.
    [Fact]
    public void AClientIsNeverToldClaimedForAKeyTheServerIsWaitingToTake()
    {
        var kit = new NetKit(2);
        for (int i = 0; i < 8; i++) kit.Step();
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "k" } });
        var a = kit.Clients[0].Records(Source);
        var b = kit.Clients[1].Records(Source);
        LatchAnswer Ask(Action<Action<LatchAnswer>> send)
        {
            LatchAnswer? answer = null;
            send(v => answer = v);
            Assert.True(kit.RunUntil(() => answer.HasValue, 6));
            return answer.Value;
        }
        Assert.Equal(LatchState.Claimed, Ask(r => a.RequestLatch("k", 10, r)).State);
        Assert.Equal(LatchState.Busy, server.TryLatch("k", 1).State);
        Assert.Equal(LatchState.Released, Ask(r => a.ReleaseLatch("k", r)).State);
        kit.RunUntil(() => false, 12);
        Assert.Equal(LatchState.Busy, Ask(r => b.RequestLatch("k", 30, r)).State);
        Assert.Equal(LatchState.Latched, server.TryLatch("k", 1).State);
        Assert.Equal(LatchState.AlreadyLatched, Ask(r => b.RequestLatch("k", 30, r)).State);
    }

    // When the server stops trying, the reservation lapses and leaves nothing behind.
    [Fact]
    public void TheReservationLapsesWhenTheServerStopsTrying()
    {
        var kit = new NetKit(2);
        for (int i = 0; i < 8; i++) kit.Step();
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "gate" } });
        var a = kit.Clients[0].Records(Source);
        var b = kit.Clients[1].Records(Source);
        LatchAnswer? x = null, y = null;
        a.RequestLatch("gate", 5, v => x = v);
        Assert.True(kit.RunUntil(() => x.HasValue, 2));
        Assert.Equal(LatchState.Busy, server.TryLatch("gate", 1).State);
        Assert.Equal(1, server.ServerWaits);
        for (int i = 0; i < 70; i++) kit.Step(1);
        Assert.Equal(0, server.ServerWaits);
        b.RequestLatch("gate", 30, v => y = v);
        Assert.True(kit.RunUntil(() => y.HasValue, 2));
        Assert.Equal(LatchState.Claimed, y.Value.State);
        Assert.Equal(LatchState.Busy, server.TryLatch("gate", 1).State);
        y = null;
        b.CommitLatch("gate", v => y = v);
        Assert.True(kit.RunUntil(() => y.HasValue, 2));
        Assert.Equal(LatchState.Latched, y.Value.State);
        Assert.Equal(kit.Clients[1].ReportedPlayerId, server.TryLatch("gate", 1).Holder);
    }

    [Fact]
    public void AClientDeduplicatesPushesAndRejectsStaleDataAcrossRemoval()
    {
        var kit = new NetKit(1);
        var c = kit.Clients[0];
        var scope = c.Records(Source);
        for (int i = 0; i < 6; i++) kit.Step();
        var seen = new List<long>();
        scope.OwnChanged += v => seen.Add(v.Revision);
        void Push(long sequence, long revision, byte value)
        {
            var data = Session.Message(kit, Operation.Data, -sequence, w =>
            {
                w.Write(c.ReportedPlayerId); w.Write(revision); w.Write(1); w.Write(0); w.Write(value);
            });
            scope.Receive(new ChannelMessage(c.Protocol.Connection(kit.Server.Peer), true, data));
        }
        Push(2, 2, 20);
        Push(2, 2, 20);
        Push(1, 1, 10);
        Assert.Equal(new long[] { 2 }, seen);
        var removed = Session.Message(kit, Operation.Removed, -3, w => w.Write(c.ReportedPlayerId));
        void Remove() => scope.Receive(new ChannelMessage(c.Protocol.Connection(kit.Server.Peer), true, removed));
        Remove();
        Push(2, 2, 20);
        Push(4, 1, 30);
        Push(4, 1, 30);
        Remove();
        Assert.Equal(new long[] { 2, 0, 1 }, seen);
    }

    [Fact]
    public void AClientIgnoresRecordFramesRelayedByAnotherClient()
    {
        var kit = new NetKit(2);
        var receiver = kit.Clients[0];
        var scope = receiver.Records(Source);
        var name = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("6/samplerows")));
        using var relay = kit.Server.Open(new Source("volund.records", name), 8192, _ => { });
        using var sender = kit.Clients[1].Open(new Source("volund.records", name), 8192, _ => { });
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && kit.Clients.All(c => c.Ready.Count != 0), 2));
        var pushes = new List<RecordView>();
        scope.OwnChanged += pushes.Add;
        var message = Session.Message(kit, Operation.Data, -5, w =>
        {
            w.Write(receiver.ReportedPlayerId); w.Write(9L); w.Write(1); w.Write(0); w.Write((byte)66);
        });
        Assert.Equal(SendResult.Sent, sender.ToPeer(receiver.Peer, message));
        kit.RunUntil(() => false, 0.5f);
        Assert.Empty(pushes);

        Assert.Equal(SendResult.Sent, relay.ToPeer(receiver.Peer, message));
        Assert.True(kit.RunUntil(() => pushes.Count == 1, 1));
        Assert.Equal(9, Assert.Single(pushes).Revision);
    }
}

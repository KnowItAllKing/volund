using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordAccountReadTests
{
    private static readonly Source Bond = new("example", "bond");
    private static readonly Source Lance = new("example", "lance");

    // The server's current connection to each client, by peer ID.
    private sealed class World
    {
        internal readonly NetKit Kit;
        private readonly Dictionary<long, PeerConnection> joined = new();
        internal World(int clients)
        {
            Kit = new NetKit(clients);
            Kit.Server.Joined += connection => joined[connection.Peer] = connection;
            Steps(Kit);
            Assert.True(Kit.RunUntilServerHasCharacters());
        }
        internal KitMachine this[int client] => Kit.Clients[client];
        internal PeerConnection Of(KitMachine client) => joined[client.Peer];
        internal int Warnings => Kit.Trace.Count(e => e.Kind == "warning");
    }

    private static void Steps(NetKit kit, int n = 8) { for (int i = 0; i < n; i++) kit.Step(); }
    private static RecordSubject Subject(KitMachine c) => RecordSubject.Character(c.ReportedPlayerId);
    private static RecordWrite Put(RecordScope s, PeerConnection c, byte value) => s.TryApply(c, Guid.NewGuid(), _ => new[] { value });
    // A grant decided from one scope and written into another, as a consumer makes it.
    private static RecordWrite Guarded(RecordScope from, RecordScope into, PeerConnection c) =>
        from.TryRead(c, out _) ? into.TryApply(c, Guid.NewGuid(), _ => new byte[] { 1 }) : RecordWrite.Refused;
    private static void SameView(RecordView expected, RecordView actual)
    {
        Assert.Equal(expected.Subject, actual.Subject);
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(expected.Bytes, actual.Bytes);
        Assert.Equal(expected.WorldUid, actual.WorldUid);
        Assert.Equal(expected.Session, actual.Session);
    }
    private static void Unread(bool read, RecordView view)
    {
        Assert.False(read);
        Assert.Equal(default(RecordSubject), view.Subject);
        Assert.Equal(0, view.Revision);
        Assert.Null(view.Bytes);
        Assert.Equal(0, view.WorldUid);
        Assert.Equal(0, view.Session);
    }
    // A record's bound account and two of the connections reporting its character.
    private static (World W, RecordScope Scope, KitMachine A, KitMachine B) TwoAccountsOnOneCharacter()
    {
        var w = new World(2);
        var a = w[0];
        var b = w[1];
        var scope = w.Kit.Server.Records(Bond);
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 4));
        b.ReportedPlayerId = a.ReportedPlayerId;
        Assert.True(w.Kit.RunUntilServerHasCharacter(b));
        Assert.NotEqual(a.PlatformUser, b.PlatformUser);
        return (w, scope, a, b);
    }

    [Fact]
    public void TheBoundAccountReadsTheViewTheSubjectReadGives()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        var other = w.Kit.Server.Records(Lance);
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 7));
        Assert.True(scope.TryRead(Subject(a), out var bySubject));
        Assert.True(scope.TryRead(w.Of(a), out var byConnection));
        SameView(bySubject, byConnection);
        Assert.Equal(new byte[] { 7 }, byConnection.Bytes);
        byConnection.Bytes[0] = 9;
        Assert.True(scope.TryRead(w.Of(a), out var again));
        Assert.Equal(new byte[] { 7 }, again.Bytes);
        // Inside another scope's change callback, as the guarded write it serves.
        Assert.Equal(RecordWrite.Applied, other.TryApply(w.Of(a), Guid.NewGuid(), _ =>
        {
            Assert.True(scope.TryRead(w.Of(a), out var inside));
            SameView(bySubject, inside);
            return inside.Bytes;
        }));
    }

    [Fact]
    public void AnotherAccountUnderADepartedCharacterIdReadsFalseSoItsGuardedWriteIsNotMadeUntilTheOwnerReturns()
    {
        var w = new World(2);
        var a = w[0];
        var b = w[1];
        var bond = w.Kit.Server.Records(Bond);
        var lance = w.Kit.Server.Records(Lance);
        Assert.Equal(RecordWrite.Applied, Put(bond, w.Of(a), 5));
        var character = Subject(a);
        w.Kit.Disconnect(a);
        b.ReportedPlayerId = a.ReportedPlayerId;
        Assert.True(w.Kit.RunUntilServerHasCharacter(b));
        // The subject read finds the bond whoever presents the character.
        Assert.True(bond.TryRead(character, out _));
        Unread(bond.TryRead(w.Of(b), out var view), view);
        Assert.Equal(RecordWrite.Refused, Guarded(bond, lance, w.Of(b)));
        Assert.False(lance.TryRead(character, out _));
        Assert.Empty(lance.Subjects);
        w.Kit.Disconnect(b);
        w.Kit.Connect(a);
        Assert.True(w.Kit.RunUntilServerHasCharacter(a));
        Assert.True(bond.TryRead(w.Of(a), out var returned));
        Assert.Equal(new byte[] { 5 }, returned.Bytes);
        Assert.Equal(RecordWrite.Applied, Guarded(bond, lance, w.Of(a)));
        Assert.True(lance.TryRead(w.Of(a), out _));
    }

    [Fact]
    public void NoRecordReadsFalseAndLeavesTheScopeUnchanged()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        var mirror = a.Records(Bond);
        var pushes = new List<RecordView>();
        mirror.OwnChanged += pushes.Add;
        Steps(w.Kit);
        int warnings = w.Warnings;
        Unread(scope.TryRead(w.Of(a), out var view), view);
        Steps(w.Kit);
        Assert.Empty(scope.Subjects);
        Assert.False(scope.TryRead(Subject(a), out _));
        Assert.Empty(pushes);
        Assert.Equal(warnings, w.Warnings);
        w.Kit.SaveWorld();
        Assert.Equal(0, w.Kit.RecordVehicleCount);
        // Unbound: the next write binds whoever writes it.
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 1));
        Assert.True(scope.TryRead(w.Of(a), out var bound));
        Assert.Equal(1, bound.Revision);
    }

    [Fact]
    public void ReadingAFreshEmptyScopeAddsNoLedgerToTheBook()
    {
        // The book's key for each scope: the GUID's length, a slash, the GUID and the name.
        const string BondKey = "7/examplebond", LanceKey = "7/examplelance";
        var w = new World(1);
        var a = w[0];
        var other = w.Kit.Server.Records(Lance);
        var scope = w.Kit.Server.Records(Bond);
        var book = w.Kit.Book;
        Assert.Null(book.Find(BondKey));
        Unread(scope.TryRead(default(PeerConnection), out var view), view);
        Assert.Null(book.Find(BondKey));
        Unread(scope.TryRead(w.Of(a), out view), view);
        Assert.Null(book.Find(BondKey));
        Assert.Equal(RecordWrite.Applied, other.TryApply(w.Of(a), Guid.NewGuid(), _ =>
        {
            Unread(scope.TryRead(w.Of(a), out var inside), inside);
            return new byte[] { 1 };
        }));
        Assert.Null(book.Find(BondKey));
        // The write made the other scope's ledger under the same spelling, so the key above is the right one.
        Assert.NotNull(book.Find(LanceKey));
        Assert.Same(book, w.Kit.Book);
    }

    [Fact]
    public void AScopeThatIsNotReadyOrIsDisposedReadsFalse()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 3));
        PeerConnection server = default;
        a.Joined += joined => { if (joined.Peer == w.Kit.Server.Peer) server = joined; };
        var client = a.Records(Bond);
        w.Kit.Relog(a);
        Assert.True(w.Kit.RunUntilServerHasCharacter(a));
        Assert.Equal(w.Kit.Server.Peer, server.Peer);
        Assert.False(client.Ready);
        Unread(client.TryRead(server, out var view), view);
        Unread(client.TryRead(w.Of(a), out view), view);
        Assert.True(scope.TryRead(w.Of(a), out _));
        scope.Dispose();
        Assert.False(scope.Ready);
        Unread(scope.TryRead(w.Of(a), out view), view);
        var reopened = w.Kit.Server.Records(Bond);
        Assert.True(reopened.TryRead(w.Of(a), out _));
        w.Kit.Server.StopRecords();
        Unread(reopened.TryRead(w.Of(a), out view), view);
        w.Kit.Server.StartRecords();
        Assert.True(w.Kit.Server.Records(Bond).TryRead(w.Of(a), out _));
    }

    [Fact]
    public void ADepartedOrReplacedConnectionAndOneReportingNoCharacterReadFalse()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 2));
        var first = w.Of(a);
        w.Kit.Disconnect(a);
        Steps(w.Kit);
        Unread(scope.TryRead(first, out var view), view);
        w.Kit.Connect(a);
        Assert.True(w.Kit.RunUntilServerHasCharacter(a));
        var second = w.Of(a);
        Assert.True(scope.TryRead(second, out _));
        // The same peer ID on a new connection generation.
        w.Kit.Relog(a, a.Peer);
        Assert.True(w.Kit.RunUntilServerHasCharacter(a));
        var third = w.Of(a);
        Assert.Equal(second.Peer, third.Peer);
        Assert.NotEqual(second, third);
        Unread(scope.TryRead(second, out view), view);
        Assert.Equal(RecordWrite.Refused, Put(scope, second, 9));
        Assert.True(scope.TryRead(third, out _));
        w.Kit.CharacterDelay = 100;
        w.Kit.Respawn(a);
        Assert.True(w.Kit.Server.TryIdentify(third, out var who));
        Assert.Equal(0, who.ReportedPlayerId);
        Unread(scope.TryRead(third, out view), view);
        Assert.Equal(RecordWrite.Refused, Put(scope, third, 9));
        Assert.True(scope.TryRead(Subject(a), out var kept));
        Assert.Equal(new byte[] { 2 }, kept.Bytes);
    }

    [Fact]
    public void AReportedOnlyIdentityReadsTrueExactlyWhenTheConnectionWriteWouldPass()
    {
        var w = new World(1);
        var a = w[0];
        a.PlatformUser = "";
        a.ReportedPlatformUser = "reported-A";
        a.Backend = PeerBackend.PlayFab;
        var scope = w.Kit.Server.Records(Bond);
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 1));
        Assert.True(scope.TryRead(w.Of(a), out _));
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 2));
        // A socket-bound ID, where the backend has one, is the account instead of the reported one.
        a.PlatformUser = "reported-A";
        a.ReportedPlatformUser = "reported-other";
        Assert.True(scope.TryRead(w.Of(a), out _));
        Assert.Equal(RecordWrite.Applied, Put(scope, w.Of(a), 3));
        a.PlatformUser = "";
        Unread(scope.TryRead(w.Of(a), out var view), view);
        Assert.Equal(RecordWrite.Refused, Put(scope, w.Of(a), 4));
        a.ReportedPlatformUser = "";
        Unread(scope.TryRead(w.Of(a), out view), view);
        Assert.Equal(RecordWrite.Refused, Put(scope, w.Of(a), 4));
        a.ReportedPlatformUser = "reported-A";
        Assert.True(scope.TryRead(w.Of(a), out var back));
        Assert.Equal(3, back.Revision);
    }

    [Fact]
    public void AfterARebindTheNewAccountReadsTrueAndTheOldOneFalse()
    {
        var (w, scope, a, b) = TwoAccountsOnOneCharacter();
        Assert.True(scope.TryRead(w.Of(a), out _));
        Assert.False(scope.TryRead(w.Of(b), out _));
        Assert.True(scope.Rebind(a.ReportedPlayerId, b.PlatformUser));
        Assert.True(scope.TryRead(w.Of(b), out var view));
        Assert.Equal(new byte[] { 4 }, view.Bytes);
        Unread(scope.TryRead(w.Of(a), out view), view);
        w.Kit.Disconnect(b);
        Steps(w.Kit);
        Unread(scope.TryRead(w.Of(a), out view), view);
    }

    [Fact]
    public void ReadingWritesNothingAndWarnsNothingOnATrueOrAFalseAnswer()
    {
        var (w, scope, a, b) = TwoAccountsOnOneCharacter();
        var mirror = a.Records(Bond);
        var pushes = new List<RecordView>();
        mirror.OwnChanged += pushes.Add;
        var grant = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, scope.TryApply(w.Of(a), grant, v => new byte[] { 6 }));
        Assert.True(w.Kit.RunUntil(() => pushes.Count == 1, 2));
        w.Kit.SaveWorld();
        int warnings = w.Warnings;
        for (int i = 0; i < 3; i++)
        {
            Assert.True(scope.TryRead(w.Of(a), out _));
            Assert.False(scope.TryRead(w.Of(b), out _));
            w.Kit.Step(11);
        }
        Steps(w.Kit);
        Assert.Equal(warnings, w.Warnings);
        Assert.Single(pushes);
        w.Kit.SaveWorld();
        Assert.False(w.Kit.StorageChunkWritten);
        Assert.True(scope.TryRead(Subject(a), out var view));
        Assert.Equal(2, view.Revision);
        Assert.Equal(new byte[] { 6 }, view.Bytes);
        Assert.Equal(RecordWrite.AlreadyApplied, scope.TryApply(w.Of(a), grant, _ => throw new Exception("unexpected callback")));
        // The same refusal made as a write does warn, so the count above can see one.
        Assert.Equal(RecordWrite.Refused, Put(scope, w.Of(b), 8));
        Assert.Equal(warnings + 1, w.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoAccountsReportingOneCharacterAtOnceAreEachAnsweredByTheirOwnAccountAsTheConnectionWriteIs(bool otherWrites)
    {
        var (w, scope, a, b) = TwoAccountsOnOneCharacter();
        var writer = otherWrites ? b : a;
        // Read and write in the same update.
        bool read = scope.TryRead(w.Of(writer), out _);
        var write = Put(scope, w.Of(writer), 5);
        Assert.Equal(!otherWrites, read);
        Assert.Equal(otherWrites ? RecordWrite.Refused : RecordWrite.Applied, write);
        Assert.True(scope.TryRead(Subject(a), out var view));
        Assert.Equal(otherWrites ? 1 : 2, view.Revision);
        Assert.True(scope.TryRead(w.Of(a), out _));
        Assert.False(scope.TryRead(w.Of(b), out _));
        // The subject write, unlike the connection write, refuses while two accounts present the character.
        Assert.Equal(RecordWrite.Refused, scope.TryApply(Subject(a), Guid.NewGuid(), _ => new byte[] { 6 }));
    }
}

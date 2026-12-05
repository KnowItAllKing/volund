using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordGrantReadTests
{
    private static readonly Source Bond = new("example", "bond");
    private static readonly Source Lance = new("example", "lance");

    // The server's current connection to each client, by peer ID, across server restarts.
    private sealed class World
    {
        internal readonly NetKit Kit;
        private readonly Dictionary<long, PeerConnection> joined = new();
        internal World(int clients)
        {
            Kit = new NetKit(clients);
            Kit.Server.Joined += Join;
            Kit.ServerStarted += server => server.Joined += Join;
            Steps(Kit);
            Assert.True(Kit.RunUntilServerHasCharacters());
        }
        private void Join(PeerConnection connection) => joined[connection.Peer] = connection;
        internal KitMachine this[int client] => Kit.Clients[client];
        internal PeerConnection Of(KitMachine client) => joined[client.Peer];
        internal int Warnings => Kit.Trace.Count(e => e.Kind == "warning");
    }

    private static void Steps(NetKit kit, int n = 8) { for (int i = 0; i < n; i++) kit.Step(); }
    private static RecordSubject Subject(KitMachine c) => RecordSubject.Character(c.ReportedPlayerId);
    private static RecordWrite Write(RecordScope s, PeerConnection c, Guid grant, byte value = 1) => s.TryApply(c, grant, _ => new[] { value });

    // The read, checked against the account read: the same answer and view, and a default view on false.
    private static (bool Read, bool Applied) Ask(RecordScope s, PeerConnection c, Guid grant)
    {
        bool read = s.TryRead(c, grant, out var view, out bool applied);
        Assert.Equal(s.TryRead(c, out var plain), read);
        Assert.Equal(plain.Subject, view.Subject);
        Assert.Equal(plain.Revision, view.Revision);
        Assert.Equal(plain.Bytes, view.Bytes);
        Assert.Equal(plain.WorldUid, view.WorldUid);
        Assert.Equal(plain.Session, view.Session);
        if (!read)
        {
            Assert.False(applied);
            Assert.Null(view.Bytes);
        }
        return (read, applied);
    }

    // The write's answer in the same update, with a change that declines so the record is left as it was.
    private static RecordWrite Probe(RecordScope s, PeerConnection c, Guid grant, out bool ran)
    {
        bool called = false;
        var answer = s.TryApply(c, grant, _ =>
        {
            called = true;
            return null;
        });
        ran = called;
        return answer;
    }

    private static void Agrees(RecordScope s, PeerConnection c, Guid grant, bool read, bool applied)
    {
        Assert.Equal((read, applied), Ask(s, c, grant));
        var write = Probe(s, c, grant, out bool ran);
        Assert.Equal(applied ? RecordWrite.AlreadyApplied : RecordWrite.Refused, write);
        Assert.Equal(read && !applied, ran);
    }

    // A record bound to A's account, and B's connection reporting the same character.
    private static (World W, RecordScope Scope, KitMachine A, KitMachine B, Guid Grant) TwoAccountsOnOneCharacter()
    {
        var w = new World(2);
        var a = w[0];
        var b = w[1];
        var scope = w.Kit.Server.Records(Bond);
        var grant = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grant, 4));
        b.ReportedPlayerId = a.ReportedPlayerId;
        Assert.True(w.Kit.RunUntilServerHasCharacter(b));
        Assert.NotEqual(a.PlatformUser, b.PlatformUser);
        return (w, scope, a, b, grant);
    }

    [Fact]
    public void ARememberedGrantReadsTrueAndAlreadyApplied()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        var grant = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grant, 7));
        Assert.True(scope.TryRead(w.Of(a), grant, out var view, out bool applied));
        Assert.True(applied);
        Assert.Equal(new byte[] { 7 }, view.Bytes);
        Assert.Equal(1, view.Revision);
        Agrees(scope, w.Of(a), grant, true, true);
    }

    [Fact]
    public void ANewGrantReadsNotAppliedUntilTheWriteAppliesIt()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), Guid.NewGuid()));
        var grant = Guid.NewGuid();
        Agrees(scope, w.Of(a), grant, true, false);
        Assert.Equal((true, false), Ask(scope, w.Of(a), grant));
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grant, 2));
        Assert.Equal((true, true), Ask(scope, w.Of(a), grant));
        Agrees(scope, w.Of(a), grant, true, true);
        Assert.True(scope.TryRead(w.Of(a), grant, out var view, out _));
        Assert.Equal(new byte[] { 2 }, view.Bytes);
    }

    [Fact]
    public void AnotherAccountReadsFalseWithoutAWarning()
    {
        var (w, scope, a, b, grant) = TwoAccountsOnOneCharacter();
        int warnings = w.Warnings;
        Assert.Equal((false, false), Ask(scope, w.Of(b), grant));
        Assert.Equal((false, false), Ask(scope, w.Of(b), Guid.NewGuid()));
        Steps(w.Kit);
        Assert.Equal(warnings, w.Warnings);
        Agrees(scope, w.Of(b), grant, false, false);
        Assert.Equal(warnings + 1, w.Warnings);
        Agrees(scope, w.Of(a), grant, true, true);
    }

    [Fact]
    public void AGrantPushedOutOfTheLast1024ReadsNotAppliedAndAppliesAgain()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        var grants = Enumerable.Range(0, 1025).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var grant in grants) Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grant));
        Assert.Equal((true, false), Ask(scope, w.Of(a), grants[0]));
        Assert.Equal((true, true), Ask(scope, w.Of(a), grants[1]));
        Assert.Equal((true, true), Ask(scope, w.Of(a), grants[1024]));
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grants[0], 9));
        Assert.Equal((true, true), Ask(scope, w.Of(a), grants[0]));
        Assert.True(scope.TryRead(w.Of(a), out var view));
        Assert.Equal(1026, view.Revision);
        Agrees(scope, w.Of(a), grants[1], true, false);
        Agrees(scope, w.Of(a), grants[2], true, true);
    }

    [Fact]
    public void AfterARemovalAndANewWriteAnEarlierGrantReadsNotApplied()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        var old = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), old));
        Assert.True(scope.Remove(Subject(a)));
        Assert.Equal((false, false), Ask(scope, w.Of(a), old));
        var fresh = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), fresh, 3));
        Assert.Equal((true, true), Ask(scope, w.Of(a), fresh));
        Assert.Equal((true, false), Ask(scope, w.Of(a), old));
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), old, 4));
        Agrees(scope, w.Of(a), old, true, true);
    }

    [Fact]
    public void ARebindKeepsTheHistoryForTheNewAccountAndTheOldOneReadsFalse()
    {
        var (w, scope, a, b, grant) = TwoAccountsOnOneCharacter();
        var later = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), later, 5));
        Assert.Equal((false, false), Ask(scope, w.Of(b), grant));
        Assert.True(scope.Rebind(a.ReportedPlayerId, b.PlatformUser));
        Assert.Equal((true, true), Ask(scope, w.Of(b), grant));
        Assert.Equal((true, true), Ask(scope, w.Of(b), later));
        Assert.Equal((false, false), Ask(scope, w.Of(a), grant));
        Agrees(scope, w.Of(b), grant, true, true);
        Agrees(scope, w.Of(b), Guid.NewGuid(), true, false);
        Agrees(scope, w.Of(a), later, false, false);
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(b), Guid.NewGuid(), 6));
    }

    [Fact]
    public void TheAnswersSurviveASaveAndRestart()
    {
        var (w, scope, a, b, grant) = TwoAccountsOnOneCharacter();
        var later = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), later, 5));
        Assert.Equal((true, true), Ask(scope, w.Of(a), grant));
        Assert.Equal((true, true), Ask(scope, w.Of(a), later));
        Assert.Equal((true, false), Ask(scope, w.Of(a), fresh));
        Assert.Equal((false, false), Ask(scope, w.Of(b), grant));
        w.Kit.RestartServer();
        Assert.True(w.Kit.RunUntilServerHasCharacters());
        scope = w.Kit.Server.Records(Bond);
        Assert.True(scope.TryRead(w.Of(a), grant, out var view, out _));
        Assert.Equal(2, view.Revision);
        Assert.Equal(new byte[] { 5 }, view.Bytes);
        Agrees(scope, w.Of(a), grant, true, true);
        Agrees(scope, w.Of(a), later, true, true);
        Agrees(scope, w.Of(a), fresh, true, false);
        Agrees(scope, w.Of(b), grant, false, false);
    }

    [Fact]
    public void ReadingAddsNoLedgerMarksNothingPushesNothingAndWarnsNothing()
    {
        // The book's key for the scope: the GUID's length, a slash, the GUID and the name.
        const string BondKey = "7/examplebond";
        var w = new World(2);
        var a = w[0];
        var b = w[1];
        var other = w.Kit.Server.Records(Lance);
        var scope = w.Kit.Server.Records(Bond);
        var book = w.Kit.Book;
        var grant = Guid.NewGuid();
        int warnings = w.Warnings;
        Assert.Equal((false, false), Ask(scope, w.Of(a), grant));
        Assert.Equal((false, false), Ask(scope, default, grant));
        Assert.Equal(RecordWrite.Applied, other.TryApply(w.Of(a), Guid.NewGuid(), _ =>
        {
            Assert.Equal((false, false), Ask(scope, w.Of(a), grant));
            return new byte[] { 1 };
        }));
        Assert.Null(book.Find(BondKey));
        Assert.NotNull(book.Find("7/examplelance"));
        Assert.Equal(warnings, w.Warnings);

        var mirror = a.Records(Bond);
        var pushes = new List<RecordView>();
        mirror.OwnChanged += pushes.Add;
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grant, 6));
        Assert.True(w.Kit.RunUntil(() => pushes.Count == 1, 2));
        b.ReportedPlayerId = a.ReportedPlayerId;
        Assert.True(w.Kit.RunUntilServerHasCharacter(b));
        w.Kit.SaveWorld();
        warnings = w.Warnings;
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal((true, true), Ask(scope, w.Of(a), grant));
            Assert.Equal((true, false), Ask(scope, w.Of(a), Guid.NewGuid()));
            Assert.Equal((false, false), Ask(scope, w.Of(b), grant));
            w.Kit.Step(11);
        }
        Steps(w.Kit);
        Assert.Equal(warnings, w.Warnings);
        Assert.Single(pushes);
        w.Kit.SaveWorld();
        Assert.False(w.Kit.StorageChunkWritten);
        Assert.True(scope.TryRead(Subject(a), out var view));
        Assert.Equal(1, view.Revision);
        Assert.Equal(new byte[] { 6 }, view.Bytes);
    }

    [Fact]
    public void InsideAnotherScopesChangeCallbackTheReadAnswersTheSame()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        var other = w.Kit.Server.Records(Lance);
        var grant = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grant));
        Assert.Equal(RecordWrite.Applied, other.TryApply(w.Of(a), Guid.NewGuid(), _ =>
        {
            Agrees(scope, w.Of(a), grant, true, true);
            Agrees(scope, w.Of(a), fresh, true, false);
            return new byte[] { 1 };
        }));
        Agrees(scope, w.Of(a), grant, true, true);
        Agrees(scope, w.Of(a), fresh, true, false);
    }

    [Fact]
    public void InsideTheSameScopesChangeCallbackTheReadStillAnswersButEveryWriteIsRefused()
    {
        var w = new World(1);
        var a = w[0];
        var scope = w.Kit.Server.Records(Bond);
        var grant = Guid.NewGuid();
        Assert.Equal(RecordWrite.Applied, Write(scope, w.Of(a), grant));
        Assert.Equal(RecordWrite.Applied, scope.TryApply(w.Of(a), Guid.NewGuid(), _ =>
        {
            Assert.Equal((true, true), Ask(scope, w.Of(a), grant));
            Assert.Equal(RecordWrite.Refused, Write(scope, w.Of(a), grant));
            return new byte[] { 2 };
        }));
        Agrees(scope, w.Of(a), grant, true, true);
    }

    [Fact]
    public void ARepeatedGrantADifferentGrantAndAnotherAccountGetThreeDifferentAnswers()
    {
        var (w, scope, a, b, grant) = TwoAccountsOnOneCharacter();
        var different = Guid.NewGuid();
        Assert.Equal((true, true), Ask(scope, w.Of(a), grant));
        Assert.Equal((true, false), Ask(scope, w.Of(a), different));
        Assert.Equal((false, false), Ask(scope, w.Of(b), grant));
        Assert.Equal(RecordWrite.AlreadyApplied, Probe(scope, w.Of(a), grant, out bool ran));
        Assert.False(ran);
        Assert.Equal(RecordWrite.Refused, Probe(scope, w.Of(a), different, out ran));
        Assert.True(ran);
        Assert.Equal(RecordWrite.Refused, Probe(scope, w.Of(b), grant, out ran));
        Assert.False(ran);
        Assert.True(scope.TryRead(Subject(a), out var view));
        Assert.Equal(1, view.Revision);
        Assert.Equal(new byte[] { 4 }, view.Bytes);
    }
}

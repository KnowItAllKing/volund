using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordFullScopeTests
{
    private static readonly Source Source = new("example", "progress");
    private static readonly Source Other = new("other.mod", "quests");
    private const int Bound = 4096;
    private const long FirstFiller = 100001;

    private static NetKit Network()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 8; i++) kit.Step();
        Assert.True(kit.RunUntilServerHasCharacters());
        return kit;
    }

    private static RecordBook.Ledger Ledger(NetKit kit, Source source) =>
        kit.Book.For(source.PluginGuid.Length + "/" + source.PluginGuid + source.Name);

    private static void FillRecords(NetKit kit, Source source)
    {
        var rows = Ledger(kit, source).Rows;
        for (long id = FirstFiller; rows.Count < Bound; id++)
            rows.Add(id, new RecordBook.Row { Platform = "filler", Revision = 1, Bytes = new byte[] { 1 } });
    }

    private static void FillLatches(NetKit kit, Source source)
    {
        var latches = Ledger(kit, source).Latches;
        for (int i = 0; latches.Count < Bound; i++) latches.Add("filler" + i, (FirstFiller, null!));
    }

    private static RecordSubject Newcomer(NetKit kit) => RecordSubject.Character(kit.Clients[0].ReportedPlayerId);
    private static RecordWrite Put(RecordScope scope, RecordSubject subject) =>
        scope.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 2 });
    private static string[] Warnings(NetKit kit) =>
        kit.Trace.Where(e => e.Kind == "warning" && e.Data.Contains("4096")).Select(e => e.Data).ToArray();

    private static LatchState Ask(NetKit kit, Action<Action<LatchAnswer>> request)
    {
        LatchAnswer? answer = null;
        request(a => answer = a);
        Assert.True(kit.RunUntil(() => answer.HasValue, 2));
        return answer!.Value.State;
    }

    private sealed class NoVehicles : IRecordVehicles
    {
        public event Action SaveStarted { add { } remove { } }
        public IEnumerable<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Scan() =>
            Array.Empty<(object, string, long, string, byte[])>();
        public void Sweep(HashSet<object> owned, HashSet<object> quarantine) { }
        public bool Exists(object handle) => false;
        public object Create() => new();
        public void Write(object handle, string scope, long player, string latch, byte[] data) { }
        public void ClearFields(object handle) { }
        public void Reown(object handle) { }
        public object Stamp(object handle) => handle;
    }

    [Fact]
    public void AFullScopeWarnsOnceForManyRefusedFirstWrites()
    {
        var kit = Network();
        var scope = kit.Server.Records(Source);
        FillRecords(kit, Source);
        Assert.Empty(Warnings(kit));
        var connection = kit.Server.Protocol.Connection(kit.Clients[0].Peer);
        for (int i = 0; i < 50; i++)
        {
            Assert.Equal(RecordWrite.Refused, Put(scope, Newcomer(kit)));
            Assert.Equal(RecordWrite.Refused, scope.TryApply(connection, Guid.NewGuid(), _ => new byte[] { 2 }));
        }
        string warning = Assert.Single(Warnings(kit));
        Assert.Contains("\"example\"", warning);
        Assert.Contains("\"progress\"", warning);
        Assert.Contains("records", warning);
        Assert.Contains("Removing", warning);

        Assert.True(scope.Remove(RecordSubject.Character(FirstFiller)));
        Assert.Equal(RecordWrite.Applied, Put(scope, Newcomer(kit)));
        Assert.Equal(RecordWrite.Refused, Put(scope, RecordSubject.World));
        Assert.Single(Warnings(kit));
    }

    [Fact]
    public void ASecondFullScopeWarnsForItself()
    {
        var kit = Network();
        var first = kit.Server.Records(Source);
        var second = kit.Server.Records(Other);
        FillRecords(kit, Source);
        Assert.Equal(RecordWrite.Refused, Put(first, Newcomer(kit)));
        Assert.Equal(RecordWrite.Applied, Put(second, Newcomer(kit)));
        Assert.Single(Warnings(kit));
        FillRecords(kit, Other);
        Assert.Equal(RecordWrite.Refused, Put(second, RecordSubject.World));
        Assert.Equal(RecordWrite.Refused, Put(first, Newcomer(kit)));
        var warnings = Warnings(kit);
        Assert.Equal(2, warnings.Length);
        Assert.Contains("\"other.mod\"", warnings[1]);
        Assert.Contains("\"quests\"", warnings[1]);
    }

    [Fact]
    public void AnExistingRecordInAFullScopeIsWrittenWithoutAWarning()
    {
        var kit = Network();
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, Put(scope, Newcomer(kit)));
        FillRecords(kit, Source);
        Assert.Equal(RecordWrite.Applied, Put(scope, Newcomer(kit)));
        Assert.True(scope.TryRead(Newcomer(kit), out var view));
        Assert.Equal(2, view.Revision);
        Assert.Empty(Warnings(kit));
        Assert.Equal(RecordWrite.Refused, Put(scope, RecordSubject.World));
        Assert.Single(Warnings(kit));
    }

    [Fact]
    public void AScopeWarnsAgainOnlyAfterItIsRegisteredAgain()
    {
        var kit = Network();
        var scope = kit.Server.Records(Source);
        FillRecords(kit, Source);
        Assert.Equal(RecordWrite.Refused, Put(scope, RecordSubject.World));
        Assert.Single(Warnings(kit));

        kit.Book.Dispose();
        kit.Book = RecordBook.Open(true, new NoVehicles(), kit.WorldUid + 1, kit.Server.Peer);
        scope.Reset();
        Assert.Equal(RecordWrite.Applied, Put(scope, RecordSubject.World));
        FillRecords(kit, Source);
        Assert.Equal(RecordWrite.Refused, Put(scope, Newcomer(kit)));
        Assert.Single(Warnings(kit));

        scope.Dispose();
        scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Refused, Put(scope, Newcomer(kit)));
        Assert.Equal(RecordWrite.Refused, Put(scope, Newcomer(kit)));
        Assert.Equal(2, Warnings(kit).Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullLatchesWarnOnceForServerAndClientTogether(bool serverFirst)
    {
        var kit = Network();
        var scope = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "held", "door" } });
        var mirror = kit.Clients[0].Records(Source);
        Assert.Equal(LatchState.Claimed, Ask(kit, answered => mirror.RequestLatch("held", 60, answered)));
        FillLatches(kit, Source);
        Assert.Equal(LatchState.AlreadyLatched, scope.TryLatch("filler0", 5).State);
        Assert.Empty(Warnings(kit));
        if (serverFirst) Assert.Equal(LatchState.Refused, scope.TryLatch("gate", 5).State);
        else Assert.Equal(LatchState.Refused, Ask(kit, answered => mirror.CommitLatch("held", answered)));
        string warning = Assert.Single(Warnings(kit));
        Assert.Contains("\"example\"", warning);
        Assert.Contains("\"progress\"", warning);
        Assert.Contains("latches", warning);
        Assert.DoesNotContain("Removing", warning);

        Assert.Equal(LatchState.Refused, scope.TryLatch("gate", 5).State);
        Assert.Equal(LatchState.Refused, Ask(kit, answered => mirror.CommitLatch("held", answered)));
        Assert.Equal(LatchState.Refused, Ask(kit, answered => mirror.RequestLatch("door", 0, answered)));
        Assert.Equal(LatchState.Refused, Ask(kit, answered => mirror.RequestLatch("door", 60, answered)));
        Assert.Equal(LatchState.Released, Ask(kit, answered => mirror.ReleaseLatch("held", answered)));
        Assert.Single(Warnings(kit));
    }

    [Fact]
    public void AScopeFullOfBothGivesOneLineForEachKind()
    {
        var kit = Network();
        var scope = kit.Server.Records(Source);
        FillRecords(kit, Source);
        FillLatches(kit, Source);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(RecordWrite.Refused, Put(scope, RecordSubject.World));
            Assert.Equal(LatchState.Refused, scope.TryLatch("gate", 5).State);
        }
        var warnings = Warnings(kit);
        Assert.Equal(2, warnings.Length);
        Assert.Contains("records,", warnings[0]);
        Assert.Contains("latches,", warnings[1]);
    }
}

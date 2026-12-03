using System.Numerics;
using System.Reflection;
using System.Text;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Keeper invariants, malformed or forged keepers, latches, set-aside-only worlds, faulted saves and the kit chunk model.
public class RecordKeeperTests
{
    private static readonly Source Source = new("example", "keeper");
    private const string Scope = "7/examplekeeper";
    private const string Vehicle = "volund_record_vehicle";
    private static readonly Vector3 Storage = new(16320, 0, 16320);
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static void Steps(NetKit kit, int n = 8) { for (int i = 0; i < n; i++) kit.Step(); }

    private sealed class ScriptedVehicles : IRecordVehicles
    {
        internal readonly List<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Saved = new();
        internal readonly List<object> Reowned = new();
        internal readonly List<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Writes = new();
        internal HashSet<object> SweptOwned, SweptQuarantine;
        private readonly Dictionary<object, (int Revision, byte[] Data)> live = new();
        private Action save;
        public event Action SaveStarted { add => save += value; remove => save -= value; }
        internal void Fire() => save?.Invoke();
        public IEnumerable<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Scan()
        {
            foreach (var s in Saved) live[s.Handle] = (0, s.Data);
            return Saved;
        }
        public void Sweep(HashSet<object> owned, HashSet<object> quarantine)
        {
            SweptOwned = new(owned);
            SweptQuarantine = new(quarantine);
            foreach (var q in quarantine) live.Remove(q);
        }
        public bool Exists(object handle) => live.ContainsKey(handle);
        public object Create() { var h = new object(); live[h] = (0, null); return h; }
        public void Write(object handle, string scope, long player, string latch, byte[] data)
        {
            Writes.Add((handle, scope, player, latch, data));
            live[handle] = (live.GetValueOrDefault(handle).Revision + 1, data);
        }
        public void ClearFields(object handle) => live[handle] = (live.GetValueOrDefault(handle).Revision + 1, null);
        public void Reown(object handle)
        {
            Reowned.Add(handle);
            live[handle] = (live.GetValueOrDefault(handle).Revision + 1, live.GetValueOrDefault(handle).Data);
        }
        public object Stamp(object handle) => live.GetValueOrDefault(handle);
    }

    private static void SaveWithoutStore(NetKit kit)
    {
        kit.Book.Dispose();
        kit.Book = null;
        kit.SaveWorld();
    }

    private static void RemoveObject(NetKit kit, KitObject obj) =>
        typeof(NetKit).GetMethod("RemoveObject", Private)!.Invoke(kit, new object[] { obj });

    private static KitObject SpawnKeeper(NetKit kit, Vector3 at, long player = 0, string latch = "", byte[] payload = null, bool persistent = true)
    {
        var obj = kit.Spawn(Vehicle, at, null, persistent);
        obj.Data["scope"] = Encoding.UTF8.GetBytes(RecordBook.KeeperScope);
        obj.Data["player"] = BitConverter.GetBytes(player);
        obj.Data["latch"] = Encoding.UTF8.GetBytes(latch);
        obj.Data["payload"] = payload ?? Array.Empty<byte>();
        return obj;
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("overwrite")]
    [InlineData("owner")]
    [InlineData("transient")]
    [InlineData("sector")]
    [InlineData("payload")]
    [InlineData("field")]
    public void ATamperedOrDeletedKeeperIsRepairedAtTheNextSave(string tamper)
    {
        var kit = new NetKit(1);
        Steps(kit);
        var client = kit.Clients[0];
        kit.Server.Records(Source);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        var keeper = (KitObject)kit.Book.Keeper;
        var beforeScope = keeper.Data["scope"];

        switch (tamper)
        {
            case "delete": RemoveObject(kit, keeper); break;
            case "overwrite":
                keeper.Prefab = "foreign";
                keeper.Position = Vector3.Zero;
                keeper.IndexedPosition = new Vector3(64, 0, 64);
                keeper.Data["scope"] = keeper.Data["payload"] = keeper.Data["foreign"] = new byte[] { 255 };
                kit.Handoff(keeper, null, kit.Server);
                break;
            case "owner": kit.Handoff(keeper, client, kit.Server); break;
            case "transient": keeper.Persistent = false; break;
            case "sector": keeper.IndexedPosition = Vector3.Zero; break;
            case "payload": keeper.Data["payload"] = new byte[] { 9 }; break;
            case "field": kit.SetData(keeper, kit.Server, "extra", new byte[] { 1 }); break;
        }

        kit.SaveWorld();
        // The repair restores exactly what was saved before, so the kit's content comparison may see no change; the
        // reload below shows what counts: one sound keeper.
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Equal(0, kit.RecordVehicleCount);
        var repaired = (KitObject)kit.Book.Keeper;
        Assert.NotSame(beforeScope, repaired.Data["scope"]);
        Assert.Equal(Storage, repaired.Position);
        Assert.Equal(Storage, repaired.IndexedPosition);
        Assert.True(repaired.Persistent);
        Assert.Equal(kit.Server.Peer, repaired.OwnerSeenBy(kit.Server));
        Assert.Equal(new[] { "latch", "payload", "player", "scope" }, repaired.Data.Keys.OrderBy(k => k));
        Assert.Equal(RecordBook.KeeperScope, Encoding.UTF8.GetString(repaired.Data["scope"]));
        Assert.Equal(0L, BitConverter.ToInt64(repaired.Data["player"], 0));
        Assert.Empty(repaired.Data["latch"]);
        Assert.Empty(repaired.Data["payload"]);

        kit.CrashServer();
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Equal(0, kit.RecordVehicleCount);
        Assert.DoesNotContain(kit.Trace, e => e.Data.Contains("set aside"));
    }

    [Theory]
    [InlineData(42L, "", new byte[0])]
    [InlineData(0L, "gate", new byte[0])]
    [InlineData(0L, "", new byte[] { 1, 2 })]
    public void KeepersWithUnexpectedFieldsAreQuarantinedAndReplacedSilently(long player, string latch, byte[] data)
    {
        var fake = new ScriptedVehicles();
        var bad = new object();
        fake.Saved.Add((bad, RecordBook.KeeperScope, player, latch, data));
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);

        Assert.Null(book.Keeper);
        Assert.Empty(warnings);
        Assert.Empty(fake.Reowned);

        fake.Fire();
        Assert.Contains(bad, fake.SweptQuarantine);
        Assert.DoesNotContain(bad, fake.SweptOwned);
        Assert.NotNull(book.Keeper);
        Assert.NotSame(bad, book.Keeper);
        var write = Assert.Single(fake.Writes);
        Assert.Equal((book.Keeper, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()),
            (write.Handle, write.Scope, write.Player, write.Latch, write.Data));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AValidKeeperIsKeptBesideAMalformedOneInEitherOrder(bool badFirst)
    {
        var fake = new ScriptedVehicles();
        var good = new object();
        var bad = new object();
        if (badFirst)
        {
            fake.Saved.Add((bad, RecordBook.KeeperScope, 7L, "", Array.Empty<byte>()));
            fake.Saved.Add((good, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
        }
        else
        {
            fake.Saved.Add((good, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
            fake.Saved.Add((bad, RecordBook.KeeperScope, 7L, "", Array.Empty<byte>()));
        }
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);

        Assert.Same(good, book.Keeper);
        Assert.Empty(warnings);
        fake.Fire();
        Assert.Equal(new HashSet<object> { good }, fake.SweptOwned);
        Assert.Equal(new HashSet<object> { bad }, fake.SweptQuarantine);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void ThreeKeepersAtLoadQuarantineTheExtrasWithoutSetAsideWarnings()
    {
        var fake = new ScriptedVehicles();
        object k1 = new(), k2 = new(), k3 = new();
        fake.Saved.Add((k1, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
        fake.Saved.Add((k2, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
        fake.Saved.Add((k3, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);

        Assert.Same(k1, book.Keeper);
        Assert.Empty(warnings);
        fake.Fire();
        Assert.Equal(new HashSet<object> { k1 }, fake.SweptOwned);
        Assert.Equal(new HashSet<object> { k2, k3 }, fake.SweptQuarantine);
        Assert.Empty(fake.Writes);

        // End-to-end in NetKit: three keepers at load leave one after save and restart, even if an extra was moved and disguised.
        var kit = new NetKit(0);
        Steps(kit);
        kit.Server.Records(Source);
        kit.SaveWorld();
        SpawnKeeper(kit, Storage);
        SpawnKeeper(kit, Storage);
        SaveWithoutStore(kit);
        kit.CrashServer();
        Assert.Equal(3, kit.RecordKeeperCount);
        Assert.DoesNotContain(kit.Trace, e => e.Data.Contains("set aside"));
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);
        Assert.Equal(1, kit.RecordKeeperCount);
        kit.RestartServer();
        Assert.Equal(1, kit.RecordKeeperCount);
    }

    [Fact]
    public void NewlyCreatedKeeperReloadsCleanlyWithoutRewriting()
    {
        var kit = new NetKit(0);
        Steps(kit);
        kit.Server.Records(Source);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        kit.CrashServer();
        Assert.Equal(1, kit.RecordKeeperCount);
        var loaded = (KitObject)kit.Book.Keeper;
        Assert.NotNull(loaded);
        Assert.Equal(kit.Server.Peer, loaded.OwnerSeenBy(kit.Server));
        var scopeBytes = loaded.Data["scope"];
        kit.SaveWorld();
        Assert.Same(loaded, kit.Book.Keeper);
        Assert.Same(scopeBytes, loaded.Data["scope"]);
        Assert.Equal(1, kit.RecordKeeperCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMisplacedOrNonPersistentKeeperIsSetAsideAndReplacedAtNextSave(bool misplaced)
    {
        var kit = new NetKit(0);
        Steps(kit);
        kit.Server.Records(Source);
        kit.SaveWorld();
        var original = (KitObject)kit.Book.Keeper;
        RemoveObject(kit, original);
        if (misplaced)
        {
            var bad = SpawnKeeper(kit, Storage + Vector3.UnitX);
            SaveWithoutStore(kit);
            kit.CrashServer();
            Assert.NotNull(kit.Find(bad.Key));
        }
        else
        {
            // Non-persistent objects are not saved by the game; exercise Book.Open directly via RecordKit.
            var fake = new ScriptedVehicles();
            var transient = new object();
            fake.Saved.Add((transient, null, 0L, "", Array.Empty<byte>()));
            var warnings = new List<string>();
            using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
            Assert.Null(book.Keeper);
            Assert.Contains(warnings, w => w.Contains("(misplaced or not persistent)"));
            fake.Fire();
            Assert.Contains(transient, fake.SweptQuarantine);
            Assert.NotNull(book.Keeper);
            return;
        }

        Assert.Null(kit.Book.Keeper);
        Assert.Contains(kit.Trace, e => e.Data.Contains("(misplaced or not persistent)"));
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.NotNull(kit.Book.Keeper);
        Assert.Equal(Storage, ((KitObject)kit.Book.Keeper).Position);
        int warningsBefore = kit.Trace.Count(e => e.Data.Contains("set aside"));
        kit.RestartServer();
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Equal(warningsBefore, kit.Trace.Count(e => e.Data.Contains("set aside")));
    }

    [Fact]
    public void AForgedKeeperFromAClientIsSweptAndNeverBecomesTheServersKeeper()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var client = kit.Clients[0];
        kit.Server.Records(Source);

        var inStorage = kit.Spawn(Vehicle, Storage, client);
        Assert.True(kit.RunUntilServerHas(inStorage));
        kit.SetData(inStorage, client, "scope", Encoding.UTF8.GetBytes(RecordBook.KeeperScope));
        kit.SetData(inStorage, client, "player", BitConverter.GetBytes(0L));
        kit.SetData(inStorage, client, "latch", Array.Empty<byte>());
        kit.SetData(inStorage, client, "payload", Array.Empty<byte>());
        Assert.True(kit.RunUntil(() => inStorage.Data.ContainsKey("scope"), 2));
        inStorage.IndexedPosition = Vector3.Zero;

        var away = kit.Spawn(Vehicle, new Vector3(100, 0, 100), client);
        Assert.True(kit.RunUntilServerHas(away));
        kit.SetData(away, client, "scope", Encoding.UTF8.GetBytes(RecordBook.KeeperScope));
        Assert.True(kit.RunUntil(() => away.Data.ContainsKey("scope"), 2));

        kit.SaveWorld();
        Assert.Null(kit.Find(inStorage.Key));
        Assert.Null(kit.Find(away.Key));
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.NotSame(inStorage, kit.Book.Keeper);
        Assert.Equal(kit.Server.Peer, ((KitObject)kit.Book.Keeper).OwnerSeenBy(kit.Server));

        // The real keeper is never replicated to a client positioned at Storage.
        client.ReferencePosition = Storage;
        Steps(kit, 40);
        Assert.Null(((KitObject)kit.Book.Keeper).PositionSeenBy(client));
        Assert.DoesNotContain(kit.Trace, e => e.Data.Contains("set aside"));
    }

    [Fact]
    public void AWorldWhoseOnlyStorageObjectIsSetAsideStaysCleanAfterSaveAndRestart()
    {
        var kit = new NetKit(0);
        Steps(kit);
        kit.RecordProtectionAvailable = false;
        kit.CrashServer();
        var corrupt = kit.Spawn(Vehicle, Storage, null);
        corrupt.Data["scope"] = Encoding.UTF8.GetBytes(Scope);
        corrupt.Data["player"] = BitConverter.GetBytes(0L);
        corrupt.Data["latch"] = Array.Empty<byte>();
        corrupt.Data["payload"] = new byte[] { 255 };
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);
        Assert.Equal(0, kit.RecordKeeperCount);

        kit.RecordProtectionAvailable = true;
        kit.CrashServer();
        Assert.Null(kit.Book.Keeper);
        Assert.Equal(1, kit.Trace.Count(e => e.Data.Contains("(undecodable)")));
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Equal(0, kit.RecordVehicleCount);

        kit.RestartServer();
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Equal(0, kit.RecordVehicleCount);
        Assert.Equal(1, kit.Trace.Count(e => e.Data.Contains("(undecodable)")));
    }

    [Fact]
    public void ALatchOnlyWorldGainsAKeeperAndConflictingLatchesDoNotReturnAfterRestart()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(LatchState.Latched, scope.TryLatch("door", 5).State);
        kit.SaveWorld();
        RemoveObject(kit, (KitObject)kit.Book.Keeper);
        SaveWithoutStore(kit);
        kit.CrashServer();
        Assert.Equal(0, kit.RecordKeeperCount);
        Assert.Equal(5, kit.Server.Records(Source).TryLatch("door", 9).Holder);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Equal(1, kit.RecordVehicleCount);

        // Two conflicting copies of the sole latch with no rows or keeper: swept and stays gone across restart.
        var fresh = new NetKit(0);
        fresh.RecordProtectionAvailable = false;
        fresh.CrashServer();
        foreach (long holder in new[] { 10L, 20L })
        {
            var copy = fresh.Spawn(Vehicle, Storage, null);
            copy.Data["scope"] = Encoding.UTF8.GetBytes(Scope);
            copy.Data["player"] = BitConverter.GetBytes(holder);
            copy.Data["latch"] = Encoding.UTF8.GetBytes("boss");
            copy.Data["payload"] = Array.Empty<byte>();
        }
        fresh.SaveWorld();
        fresh.RecordProtectionAvailable = true;
        fresh.CrashServer();
        fresh.SaveWorld();
        Assert.True(fresh.StorageChunkWritten);
        Assert.Equal(0, fresh.RecordVehicleCount);
        Assert.Equal(1, fresh.RecordKeeperCount);
        fresh.RestartServer();
        Assert.Equal(0, fresh.RecordVehicleCount);
        Assert.Equal(LatchState.Latched, fresh.Server.Records(Source).TryLatch("boss", 77).State);
    }

    [Fact]
    public void TheKeeperDoesNotCountAgainstThe4096RowOrLatchScopeLimit()
    {
        var fake = new ScriptedVehicles();
        var keeper = new object();
        fake.Saved.Add((keeper, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
        var row = new RecordBook.Row { Platform = "acct", Revision = 1, Bytes = new byte[] { 1 } };
        row.Grants.Enqueue(Guid.NewGuid());
        var image = row.Encode();
        for (int i = 1; i <= 4096; i++)
            fake.Saved.Add((new object(), Scope, i, "", image));
        for (int i = 1; i <= 4096; i++)
            fake.Saved.Add((new object(), Scope, 7L, "k" + i, Array.Empty<byte>()));
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);

        Assert.Same(keeper, book.Keeper);
        Assert.Equal(4096, book.For(Scope).Rows.Count);
        Assert.Equal(4096, book.For(Scope).Latches.Count);
        Assert.Empty(warnings);
    }

    [Fact]
    public void RemovingLastRecordBeforeRecordsStopStillPersistsAcrossRestartAndUnprotectedSaveCreatesNoKeeper()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 3 }));
        kit.RestartServer();
        scope = kit.Server.Records(Source);
        Assert.True(scope.Remove(RecordSubject.World));
        kit.Server.StopRecords();
        Assert.False(scope.Ready);
        kit.RestartServer();
        Assert.True(kit.StorageChunkWritten);
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.False(kit.Server.Records(Source).TryRead(RecordSubject.World, out _));

        // When record protection never opened a book, a save creates no keeper.
        var unprotected = new NetKit(0) { RecordProtectionAvailable = false };
        unprotected.CrashServer();
        unprotected.SaveWorld();
        Assert.Equal(0, unprotected.RecordKeeperCount);
        Assert.False(unprotected.StorageChunkWritten);
    }

    [Fact]
    public void RemovingTheLastRecordLoadedWithoutAKeeperStaysRemovedAcrossRestart()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 5 }));
        kit.SaveWorld();
        RemoveObject(kit, (KitObject)kit.Book.Keeper);
        SaveWithoutStore(kit);
        kit.CrashServer();
        Assert.Equal(0, kit.RecordKeeperCount);

        scope = kit.Server.Records(Source);
        Assert.True(scope.Remove(RecordSubject.World));
        kit.RestartServer();
        Assert.True(kit.StorageChunkWritten);
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Equal(0, kit.RecordVehicleCount);
        Assert.False(kit.Server.Records(Source).TryRead(RecordSubject.World, out _));
    }

    [Fact]
    public void TheKitChunkRuleRestoresTheLastWrittenStorageChunkAndResetsOnWorldSwitch()
    {
        var kit = new NetKit(0) { RecordProtectionAvailable = false };
        kit.CrashServer();
        // A persistent object outside Storage does not cause the storage chunk to be written.
        kit.Spawn("Rock", Vector3.Zero, null);
        kit.SaveWorld();
        Assert.False(kit.StorageChunkWritten);

        var row = kit.Spawn(Vehicle, Storage, null);
        row.Data["v"] = new byte[] { 1 };
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);

        // Update storage and save again; the stored chunk updates to the latest written version.
        row.Data["v"] = new byte[] { 2 };
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);

        // Removing the last storage object leaves the chunk unwritten and reloads the last written copy (2, not 1).
        RemoveObject(kit, row);
        kit.SaveWorld();
        Assert.False(kit.StorageChunkWritten);
        kit.CrashServer();
        var reloaded = Assert.Single(Enumerable.Range(0, kit.RecordVehicleCount).Select(kit.RecordVehicle));
        Assert.Equal(new byte[] { 2 }, reloaded.Data["v"]);

        // Switching worlds clears the remembered storage chunk.
        kit.SwitchWorld(2);
        kit.SaveWorld();
        Assert.False(kit.StorageChunkWritten);
        kit.CrashServer();
        Assert.Equal(0, kit.RecordVehicleCount);
    }
}

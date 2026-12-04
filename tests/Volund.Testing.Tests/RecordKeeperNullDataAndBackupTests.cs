using System.Numerics;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Record keeper null-data scanning and backup restoration of the remembered storage chunk.
public class RecordKeeperNullDataAndBackupTests
{
    private sealed class NullKeeperVehicles : IRecordVehicles
    {
        internal readonly object Bad = new();
        internal HashSet<object> SweptQuarantine;
        private Action save;
        public event Action SaveStarted { add => save += value; remove => save -= value; }
        internal void Fire() => save?.Invoke();
        public IEnumerable<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Scan() =>
            new[] { (Bad, RecordBook.KeeperScope, 0L, "", (byte[])null) };
        public void Sweep(HashSet<object> owned, HashSet<object> quarantine) => SweptQuarantine = new(quarantine);
        public bool Exists(object handle) => !ReferenceEquals(handle, Bad);
        public object Create() => new object();
        public void Write(object handle, string scope, long player, string latch, byte[] data) { }
        public void ClearFields(object handle) { }
        public void Reown(object handle) { }
        public object Stamp(object handle) => 1;
    }

    [Fact]
    public void KeeperWithNullDataAtScanIsQuarantinedInsteadOfThrowing()
    {
        var fake = new NullKeeperVehicles();
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);

        Assert.Null(book.Keeper);
        Assert.Empty(warnings);
        fake.Fire();
        Assert.Contains(fake.Bad, fake.SweptQuarantine);
        Assert.NotNull(book.Keeper);
        Assert.NotSame(fake.Bad, book.Keeper);
    }

    [Fact]
    public void RestoreBackupResetsRememberedStorageChunkToTheRestoredSnapshot()
    {
        var kit = new NetKit(0) { RecordProtectionAvailable = false };
        kit.CrashServer();
        int emptySave = kit.SaveWorld();
        Assert.False(kit.StorageChunkWritten);

        var later = kit.Spawn("volund_record_vehicle", new Vector3(16320, 0, 16320), null);
        later.Data["v"] = new byte[] { 9 };
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);

        kit.RestoreBackup(emptySave);
        Assert.Equal(0, kit.RecordVehicleCount);
        kit.SaveWorld();
        Assert.False(kit.StorageChunkWritten);
        kit.CrashServer();
        Assert.Equal(0, kit.RecordVehicleCount);
    }
}

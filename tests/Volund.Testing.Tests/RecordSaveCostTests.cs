using System.Diagnostics;
using Volund.Net;
using Xunit.Abstractions;

namespace Volund.Tests;

// The store's work at save start at the stated bounds: 4096 records of 16 KB with full grant histories.
public class RecordSaveCostTests
{
    private readonly ITestOutputHelper output;
    public RecordSaveCostTests(ITestOutputHelper output) => this.output = output;

    private sealed class CountingVehicles : IRecordVehicles
    {
        internal readonly List<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Saved = new();
        private readonly Dictionary<object, (int Revision, byte[] Data)> live = new();
        internal int Writes, NewImages;
        private Action save;
        public event Action SaveStarted { add => save += value; remove => save -= value; }
        internal void Fire() => save?.Invoke();
        // The world already holds the store's keeper, as any world saved since the keeper exists does.
        private readonly object keeper = new();
        public IEnumerable<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Scan()
        {
            foreach (var s in Saved) live[s.Handle] = (0, s.Data);
            live[keeper] = (0, Array.Empty<byte>());
            return Saved.Append((keeper, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
        }
        public void Sweep(HashSet<object> owned, HashSet<object> quarantine) { }
        public bool Exists(object handle) => true;
        public object Create() => new object();
        public void Write(object handle, string scope, long player, string latch, byte[] data)
        {
            Writes++;
            if (!ReferenceEquals(live[handle].Data, data)) NewImages++;
            live[handle] = (live[handle].Revision + 1, data);
        }
        public void ClearFields(object handle) { }
        public void Reown(object handle) => live[handle] = (live[handle].Revision + 1, live[handle].Data);
        public object Stamp(object handle) => live[handle];
    }

    [Fact]
    public void AtTheBoundsAnUnchangedSaveComparesWithoutEncodingOrWriting()
    {
        var fake = new CountingVehicles();
        const string scope = "7/exampleprogress";
        for (int i = 0; i < 4096; i++)
        {
            var row = new RecordBook.Row { Platform = "account-" + i, Revision = 1024, Bytes = new byte[16384] };
            for (int g = 0; g < 1024; g++) row.Grants.Enqueue(Guid.NewGuid());
            fake.Saved.Add((new object(), scope, i + 1, "", row.Encode()));
        }
        var watch = Stopwatch.StartNew();
        using var book = RecordBook.Open(true, fake, 1, 1);
        output.WriteLine($"open: {watch.ElapsedMilliseconds} ms");
        var ledger = book.For(scope);
        for (int run = 0; run < 3; run++)
        {
            watch.Restart();
            fake.Fire();
            output.WriteLine($"unchanged save: {fake.Writes} writes, {fake.NewImages} encoded, {watch.Elapsed.TotalMilliseconds:F1} ms");
            Assert.Equal((0, 0), (fake.Writes, fake.NewImages));
        }
        ledger.Rows[17].Bytes = new byte[16384];
        ledger.Rows[17].Revision++;
        watch.Restart();
        fake.Fire();
        output.WriteLine($"one changed row: {fake.Writes} writes, {fake.NewImages} encoded, {watch.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal((1, 1), (fake.Writes, fake.NewImages));
        foreach (var row in ledger.Rows.Values) row.Revision++;
        fake.Writes = fake.NewImages = 0;
        watch.Restart();
        fake.Fire();
        output.WriteLine($"every row changed: {fake.Writes} writes, {fake.NewImages} encoded, {watch.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal((4096, 4096), (fake.Writes, fake.NewImages));
    }
}

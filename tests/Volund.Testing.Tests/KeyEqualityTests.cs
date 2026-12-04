using System.Diagnostics;
using Volund.Contracts;

namespace Volund.Tests;

/// <summary>
/// The public structs that consumers and the library use as keys compare by value, hash well and look up without
/// allocating. Measured on the test runtime (.NET); the in-game measurement is in docs/release-gates.md.
/// </summary>
public class KeyEqualityTests
{
    // The realistic case: a few creators, each with many objects numbered in sequence.
    private static List<ObjectKey> Keys(int creators, int perCreator)
    {
        var keys = new List<ObjectKey>();
        for (int c = 0; c < creators; c++)
        {
            long user = 1_000_000_007L * (c + 1) + 12345;
            for (uint id = 1; id <= perCreator; id++) keys.Add(new ObjectKey(user, id));
        }
        return keys;
    }

    [Fact]
    public void ObjectKeysCompareByValue()
    {
        var a = new ObjectKey(76561198000000001, 42);
        Assert.True(a == new ObjectKey(76561198000000001, 42));
        Assert.True(a.Equals((object)new ObjectKey(76561198000000001, 42)));
        Assert.True(a != new ObjectKey(76561198000000001, 43));
        Assert.True(a != new ObjectKey(76561198000000002, 42));
        Assert.False(a.Equals(null));
        Assert.Equal(a.GetHashCode(), new ObjectKey(76561198000000001, 42).GetHashCode());
        Assert.True(default(ObjectKey) == new ObjectKey(0, 0));
    }

    [Theory]
    [InlineData(1, 5000)]
    [InlineData(4, 1000)]
    [InlineData(64, 50)]
    public void SequentialKeysFromFewCreatorsGetDistinctHashes(int creators, int perCreator)
    {
        var keys = Keys(creators, perCreator);
        int distinct = keys.Select(k => k.GetHashCode()).Distinct().Count();
        Assert.True(distinct >= keys.Count * 999 / 1000, $"{distinct} distinct hashes for {keys.Count} keys");
        // The low bits pick a dictionary bucket: they must spread too.
        int buckets = keys.Select(k => k.GetHashCode() & 4095).Distinct().Count();
        Assert.True(buckets >= Math.Min(4096, keys.Count) * 6 / 10, $"{buckets} of 4096 low-bit buckets used by {keys.Count} keys");
    }

    [Fact]
    public void ADictionaryOfObjectKeysFillsAndProbesQuicklyWithoutAllocatingPerLookup()
    {
        var keys = Keys(4, 25_000);
        var timer = Stopwatch.StartNew();
        var map = new Dictionary<ObjectKey, int>();
        for (int i = 0; i < keys.Count; i++) map.Add(keys[i], i);
        var set = new HashSet<ObjectKey>(keys);
        long found = Probe(map, set, keys, 1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        found += Probe(map, set, keys, 4);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        timer.Stop();
        Assert.True(found > 0);
        // 800,000 lookups: anything per lookup would be megabytes. A few bytes may come from the runtime's own
        // recompilation of the loop.
        Assert.True(allocated <= 256, $"{allocated} bytes allocated over 800,000 lookups");
        // 100,000 inserts and 800,000 probes. The old reflection-based equality took seconds for 5,000.
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"fill and probe took {timer.Elapsed}");
    }

    private static long Probe(Dictionary<ObjectKey, int> map, HashSet<ObjectKey> set, List<ObjectKey> keys, int rounds)
    {
        long found = 0;
        for (int round = 0; round < rounds; round++)
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                if (map.TryGetValue(key, out int value)) found += value & 1;
                if (set.Contains(new ObjectKey(key.User, key.Id + 1_000_000))) found--;
            }
        return found;
    }

    [Fact]
    public void RecordSubjectsCompareByValue()
    {
        Assert.True(RecordSubject.World == default);
        Assert.True(RecordSubject.Character(7) == RecordSubject.Character(7));
        Assert.True(RecordSubject.Character(7).Equals((object)RecordSubject.Character(7)));
        Assert.True(RecordSubject.Character(7) != RecordSubject.Character(8));
        Assert.True(RecordSubject.Character(7) != RecordSubject.World);
        Assert.Equal(RecordSubject.Character(7).GetHashCode(), RecordSubject.Character(7).GetHashCode());
        AssertNoAllocationPerLookup(Enumerable.Range(1, 1000).Select(i => RecordSubject.Character(i)).ToList());
    }

    [Fact]
    public void CreditTagsCompareByPlayerSourceAndMarker()
    {
        var source = new Source("mod.example", "spear");
        Assert.True(new CreditTag(5, source, "a") == new CreditTag(5, source, "a"));
        Assert.True(new CreditTag(5, source, "a").Equals((object)new CreditTag(5, source, "a")));
        Assert.True(new CreditTag(5, source) == new CreditTag(5, source, ""));
        Assert.True(new CreditTag(5, source, "a") != new CreditTag(5, source, "b"));
        Assert.True(new CreditTag(5, source, "a") != new CreditTag(6, source, "a"));
        Assert.True(new CreditTag(5, source, "a") != new CreditTag(5, new Source("mod.example", "axe"), "a"));
        Assert.True(default(CreditTag) == default);
        Assert.Equal(new CreditTag(5, source, "a").GetHashCode(), new CreditTag(5, source, "a").GetHashCode());
        AssertNoAllocationPerLookup(Enumerable.Range(1, 1000).Select(i => new CreditTag(i, source, "m")).ToList());
    }

    [Fact]
    public void PeerIdentitiesCompareFieldByField()
    {
        var who = new PeerIdentity(3, "Steam_1", "Steam_1", PeerBackend.Steam, 99, new ObjectKey(3, 1));
        Assert.True(who == new PeerIdentity(3, "Steam_1", "Steam_1", PeerBackend.Steam, 99, new ObjectKey(3, 1)));
        Assert.True(who.Equals((object)new PeerIdentity(3, "Steam_1", "Steam_1", PeerBackend.Steam, 99, new ObjectKey(3, 1))));
        Assert.True(who != new PeerIdentity(3, "Steam_1", "Steam_1", PeerBackend.Steam, 99, new ObjectKey(3, 2)));
        Assert.True(who != new PeerIdentity(3, "", "Steam_1", PeerBackend.Steam, 99, new ObjectKey(3, 1)));
        Assert.True(default(PeerIdentity) == new PeerIdentity(0, null, null, PeerBackend.Other, 0, default));
        Assert.Equal(who.GetHashCode(), new PeerIdentity(3, "Steam_1", "Steam_1", PeerBackend.Steam, 99, new ObjectKey(3, 1)).GetHashCode());
    }

    [Fact]
    public void BoxedPeerConnectionsCompareByValue()
    {
        var scope = new object();
        var a = new PeerConnection(3, 7, scope);
        Assert.True(a.Equals((object)new PeerConnection(3, 7, scope)));
    }

    [Fact]
    public void HoldObservationsCompareFieldByField()
    {
        var id = Guid.NewGuid();
        var a = new HoldObservation(new ObjectKey(1, 2), id, 9, 10, 20, 3);
        Assert.True(a == new HoldObservation(new ObjectKey(1, 2), id, 9, 10, 20, 3));
        Assert.True(a.Equals((object)new HoldObservation(new ObjectKey(1, 2), id, 9, 10, 20, 3)));
        Assert.True(a != new HoldObservation(new ObjectKey(1, 2), id, 9, 10, 21, 3));
        Assert.True(a != new HoldObservation(new ObjectKey(1, 2), id, 9, 10, 20, 4));
        Assert.Equal(a.GetHashCode(), new HoldObservation(new ObjectKey(1, 2), id, 9, 10, 20, 3).GetHashCode());
    }

    private static void AssertNoAllocationPerLookup<T>(List<T> keys)
    {
        var map = keys.ToDictionary(k => k, k => 1);
        int found = Count(map, keys);
        // A collection can charge a whole allocation block to this thread. Sample three full windows of ten thousand
        // lookups each; one allocation per lookup would cost every window far more than the bound.
        long best = long.MaxValue;
        for (int window = 0; window < 3; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int round = 0; round < 10; round++) found += Count(map, keys);
            best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.True(best <= 256, $"The best of three windows allocated {best} bytes.");
        Assert.Equal(keys.Count * 31, found);
    }

    private static int Count<T>(Dictionary<T, int> map, List<T> keys)
    {
        int found = 0;
        for (int i = 0; i < keys.Count; i++) if (map.ContainsKey(keys[i])) found++;
        return found;
    }
}

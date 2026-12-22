using System.Numerics;
using System.Text;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordHardeningTests
{
    private static readonly Source Source = new("example", "progress");
    private const string Scope = "7/exampleprogress";
    private const string Vehicle = "volund_record_vehicle";
    private static readonly Vector3 Storage = new(16320, 0, 16320);
    private static void Steps(NetKit kit, int n = 8) { for (int i = 0; i < n; i++) kit.Step(); }
    private static RecordSubject Character(KitMachine c) => RecordSubject.Character(c.ReportedPlayerId);

    private static byte[] Image(string platform, long revision, int grants, params byte[] bytes)
    {
        var row = new RecordBook.Row { Platform = platform, Revision = revision, Bytes = bytes };
        for (int i = 0; i < grants; i++) row.Grants.Enqueue(Guid.NewGuid());
        return row.Encode();
    }

    private static KitObject Forge(NetKit kit, KitMachine by, long player, string latch, byte[] payload)
    {
        var forged = kit.Spawn(Vehicle, Storage, by);
        Assert.True(kit.RunUntilServerHas(forged));
        kit.SetData(forged, by, "scope", Encoding.UTF8.GetBytes(Scope));
        kit.SetData(forged, by, "player", BitConverter.GetBytes(player));
        kit.SetData(forged, by, "latch", Encoding.UTF8.GetBytes(latch));
        kit.SetData(forged, by, "payload", payload);
        Assert.True(kit.RunUntil(() => forged.Data.TryGetValue("payload", out var bytes) && bytes.AsSpan().SequenceEqual(payload), 2));
        forged.IndexedPosition = Vector3.Zero;
        return forged;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClientInRangeOfStorageReceivesRecordObjectsOnlyWithoutProtection(bool protectedWorld)
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, s.TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 4 }));
        kit.SaveWorld();
        kit.RecordProtectionAvailable = protectedWorld;
        kit.RestartServer();
        kit.Server.Records(Source);
        c.ReferencePosition = Storage;
        Steps(kit, 100);
        var vehicle = kit.RecordVehicle(0);
        if (protectedWorld)
        {
            Assert.Null(vehicle.PositionSeenBy(c));
            Assert.Null(vehicle.DataSeenBy(c, "payload"));
        }
        else Assert.Equal(vehicle.Data["payload"], vehicle.DataSeenBy(c, "payload"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForgedRowsAndLatchesListedUnderAnotherSectorNeverLoad(bool crash)
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, s.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 1 }));
        var row = Forge(kit, c, c.ReportedPlayerId, "", Image(c.PlatformUser, 500, 500, 9, 9, 9));
        var latch = Forge(kit, c, 666, "boss.first-kill", Array.Empty<byte>());
        var duplicate = Forge(kit, c, 0, "", Image("", 7, 7, 2));
        kit.SaveWorld();
        Assert.Null(kit.Find(row.Key));
        Assert.Null(kit.Find(latch.Key));
        Assert.Null(kit.Find(duplicate.Key));
        if (crash) kit.CrashServer(); else kit.RestartServer();
        Steps(kit);
        s = kit.Server.Records(Source);
        Assert.True(s.Ready);
        Assert.False(s.TryRead(Character(c), out _));
        Assert.True(s.TryRead(RecordSubject.World, out var world));
        Assert.Equal(1, world.Revision);
        Assert.Equal(new byte[] { 1 }, world.Bytes);
        Assert.Equal(1, kit.RecordVehicleCount);
        Assert.Equal(LatchState.Latched, s.TryLatch("boss.first-kill", 1).State);
        Assert.DoesNotContain(kit.Trace, e => e.Data.Contains("set aside"));
    }

    [Fact]
    public void AForgedObjectOutsideStorageOrWithAnotherPrefabIsRemovedOrIgnored()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        var away = Forge(kit, c, c.ReportedPlayerId, "", Image(c.PlatformUser, 1, 1, 5));
        away.Position = new Vector3(100, 0, 100);
        var disguised = Forge(kit, c, c.ReportedPlayerId, "", Image(c.PlatformUser, 1, 1, 6));
        disguised.Prefab = "Rock";
        var ordinary = kit.Spawn("Rock", new Vector3(100, 0, 100), c);
        Assert.True(kit.RunUntilServerHas(ordinary));
        kit.SaveWorld();
        Assert.Null(kit.Find(away.Key));
        Assert.Null(kit.Find(disguised.Key));
        Assert.Same(ordinary, kit.Find(ordinary.Key));
        kit.CrashServer();
        Assert.False(kit.Server.Records(Source).TryRead(Character(c), out _));
    }

    private sealed class FakeVehicles : IRecordVehicles
    {
        internal readonly List<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Saved = new();
        internal readonly List<object> Reowned = new();
        internal readonly Dictionary<object, int> Revisions = new();
        internal readonly List<(object Handle, byte[] Data)> Writes = new();
        private readonly Dictionary<object, byte[]> payloads = new();
        internal HashSet<object> SweptOwned, SweptQuarantine;
        private Action save;
        public event Action SaveStarted { add => save += value; remove => save -= value; }
        internal void Fire() => save?.Invoke();
        internal readonly object Keeper = new();
        public IEnumerable<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Scan()
        {
            foreach (var saved in Saved) payloads[saved.Handle] = saved.Data;
            payloads[Keeper] = Array.Empty<byte>();
            return Saved.Append((Keeper, RecordBook.KeeperScope, 0L, "", Array.Empty<byte>()));
        }
        public void Sweep(HashSet<object> owned, HashSet<object> quarantine) { SweptOwned = new(owned); SweptQuarantine = new(quarantine); }
        public bool Exists(object handle) => true;
        public object Create() => new object();
        public void Write(object handle, string scope, long player, string latch, byte[] data) { Writes.Add((handle, data)); payloads[handle] = data; Touch(handle); }
        public void ClearFields(object handle) => Touch(handle);
        public void Reown(object handle) { Reowned.Add(handle); Touch(handle); }
        internal void Touch(object handle) => Revisions[handle] = Revisions.GetValueOrDefault(handle) + 1;
        public object Stamp(object handle) => (Revisions.GetValueOrDefault(handle), payloads.GetValueOrDefault(handle));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void DuplicatesKeepTheHighestRevisionOrOneOfIdenticalCopiesAndDropDifferingTies(int order)
    {
        var fake = new FakeVehicles();
        var older = Image("acct", 1, 1, 1);
        var newer = Image("acct", 9, 9, 2);
        var same = Image("acct", 4, 4, 3);
        var tieA = Image("acct", 5, 5, 4);
        var tieB = Image("acct", 5, 5, 5);
        var saved = new List<(object Handle, string Scope, long Player, string Latch, byte[] Data)>
        {
            (new object(), Scope, 42, "", older), (new object(), Scope, 42, "", newer),
            (new object(), Scope, 43, "", same), (new object(), Scope, 43, "", (byte[])same.Clone()), (new object(), Scope, 43, "", Image("acct", 2, 2, 9)),
            (new object(), Scope, 44, "", tieA), (new object(), Scope, 44, "", tieB), (new object(), Scope, 44, "", Image("acct", 3, 3, 9)),
            (new object(), Scope, 5, "gate", Array.Empty<byte>()), (new object(), Scope, 6, "gate", Array.Empty<byte>()),
            (new object(), Scope, 5, "door", Array.Empty<byte>()), (new object(), Scope, 5, "door", Array.Empty<byte>()),
            (new object(), Scope, 45, "", new byte[] { 255 }), (new object(), Scope, 45, "", Image("acct", 2, 2, 7)),
        };
        if (order == 1) saved.Reverse();
        if (order == 2) saved = saved.OrderBy(v => v.Data.Length).ThenBy(v => v.Player).ThenByDescending(v => v.Latch).ToList();
        fake.Saved.AddRange(saved);
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        var rows = book.For(Scope).Rows;
        Assert.Equal(new long[] { 42, 43, 45 }, rows.Keys.OrderBy(k => k));
        Assert.Equal(new[] { 9L, 4L, 2L }, new[] { rows[42].Revision, rows[43].Revision, rows[45].Revision });
        Assert.Equal(new byte[] { 2, 3, 7 }, new[] { rows[42].Bytes.Single(), rows[43].Bytes.Single(), rows[45].Bytes.Single() });
        Assert.Equal(new[] { "door" }, book.For(Scope).Latches.Keys);
        Assert.Equal(5, book.For(Scope).Latches["door"].Holder);
        Assert.Equal(new[]
        {
            "server-records: 2 copies of character 42 in scope \"7/exampleprogress\"; kept revision 9.",
            "server-records: 3 copies of character 43 in scope \"7/exampleprogress\"; kept one of 2 identical copies at revision 4.",
            "server-records: 3 copies of character 44 in scope \"7/exampleprogress\"; 2 differing copies share revision 5, so none is used.",
            "server-records: 2 copies of latch \"door\" in scope \"7/exampleprogress\"; kept holder 5.",
            "server-records: 2 copies of latch \"gate\" in scope \"7/exampleprogress\"; the holders differ, so none is used.",
        }.OrderBy(w => w, StringComparer.Ordinal), warnings.Where(w => w.Contains(" copies of ")).OrderBy(w => w, StringComparer.Ordinal));
        Assert.Single(warnings, w => w.StartsWith("server-records: set aside 10 saved objects"));
        var dumped = warnings.Where(w => w.Contains("set-aside object")).ToList();
        Assert.Equal(10, dumped.Count);
        Assert.Equal(9, dumped.Count(w => w.Contains("(duplicate)")));
        Assert.Single(dumped, w => w.Contains("(undecodable)") && w.Contains("player 45") && w.Contains("base64 /w==."));
        Assert.Single(dumped, w => w.Contains("player 42") && w.Contains("base64 " + Convert.ToBase64String(older) + "."));
        var kept = new HashSet<object>(fake.Reowned);
        Assert.True(kept.Remove(fake.Keeper));
        Assert.Equal(4, kept.Count);
        fake.Fire();
        Assert.Equal(new HashSet<object>(kept) { fake.Keeper }, fake.SweptOwned);
        Assert.Equal(10, fake.SweptQuarantine.Count);
        fake.Fire();
        Assert.Empty(fake.SweptQuarantine);
        Assert.Equal(16, warnings.Count);
    }

    private static string Base64Of(string line)
    {
        int from = line.IndexOf("base64 ") + 7;
        return line.Substring(from, line.IndexOf('.', from) - from);
    }

    private static void AssertWithinLoadLimits(List<string> warnings)
    {
        Assert.True(warnings.Count <= RecordBook.ReportLinesPerLoad, $"{warnings.Count} lines");
        Assert.True(warnings.Sum(w => (long)w.Length) <= RecordBook.ReportBytesPerLoad, $"{warnings.Sum(w => (long)w.Length)} characters");
        Assert.All(warnings, w => Assert.True(w.All(c => c >= ' ' && c <= '~'), "a log line is not printable ASCII"));
    }

    [Fact]
    public void SetAsideBytesAreWrittenOnceWithinThePerObjectAndPerLoadLimits()
    {
        var fake = new FakeVehicles();
        var big = new byte[70000];
        new Random(3).NextBytes(big);
        fake.Saved.Add((new object(), Scope, 1, "", big));
        var parts = new List<byte[]>();
        for (int i = 0; i < 20; i++)
        {
            var data = new byte[60000];
            data[0] = 2;
            data[1] = (byte)i;
            parts.Add(data);
            fake.Saved.Add((new object(), Scope, 100 + i, "", data));
        }
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        AssertWithinLoadLimits(warnings);
        Assert.StartsWith("server-records: set aside 21 saved objects", warnings[0]);
        var lines = warnings.Where(w => w.StartsWith("server-records: set-aside object ")).ToList();
        Assert.Contains("data 70000 bytes", lines[0]);
        Assert.EndsWith("Cut at the per-object limit of 65536 bytes.", lines[0]);
        Assert.Equal(big.Take(RecordBook.ReportBytesPerObject), Convert.FromBase64String(Base64Of(lines[0])));
        int whole = lines.Count(l => !l.Contains("Cut at"));
        for (int i = 0; i < whole; i++) Assert.Equal(parts[i], Convert.FromBase64String(Base64Of(lines[1 + i])));
        var cut = lines[1 + whole];
        Assert.EndsWith("Cut at the per-load limit.", cut);
        var prefix = Convert.FromBase64String(Base64Of(cut));
        Assert.NotEmpty(prefix);
        Assert.Equal(parts[whole].Take(prefix.Length), prefix);
        Assert.Equal(2 + whole, lines.Count);
        Assert.Equal($"server-records: the log limit of 1048576 bytes and 1000 lines per world load was reached. {21 - lines.Count} further lines were not written.", warnings[^1]);
        Assert.True(warnings.Sum(w => (long)w.Length) > RecordBook.ReportBytesPerLoad - 600);
        int count = warnings.Count;
        fake.Fire();
        Assert.Equal(count, warnings.Count);
    }

    [Fact]
    public void AFloodOfEmptyObjectsWritesAtMostTheLineAndByteLimits()
    {
        var fake = new FakeVehicles();
        string key = new string('k', 64);
        for (int i = 0; i < 20000; i++) fake.Saved.Add((new object(), null, i, key, Array.Empty<byte>()));
        for (int i = 0; i < 3; i++)
        {
            fake.Saved.Add((new object(), Scope, 1, "gate", Array.Empty<byte>()));
            fake.Saved.Add((new object(), Scope, 2, "gate", Array.Empty<byte>()));
        }
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        AssertWithinLoadLimits(warnings);
        Assert.Equal(RecordBook.ReportLinesPerLoad, warnings.Count);
        Assert.StartsWith("server-records: set aside 20006 saved objects", warnings[0]);
        Assert.Equal("server-records: 6 copies of latch \"gate\" in scope \"7/exampleprogress\"; the holders differ, so none is used.", warnings[1]);
        Assert.Equal(RecordBook.ReportLinesPerLoad - 3, warnings.Count(w => w.StartsWith("server-records: set-aside object ")));
        int written = RecordBook.ReportLinesPerLoad - 1;
        Assert.Equal($"server-records: the log limit of 1048576 bytes and 1000 lines per world load was reached. {20006 + 2 - written} further lines were not written.", warnings[^1]);
    }

    [Fact]
    public void ASetAsideObjectsKeysAreQuotedOnOneLine()
    {
        var fake = new FakeVehicles();
        fake.Saved.Add((new object(), null, 7, "x\ny\"", new byte[] { 1, 2 }));
        fake.Saved.Add((new object(), new string('s', 300), 8, "", new byte[] { 3 }));
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        Assert.All(warnings, w => Assert.DoesNotContain('\n', w));
        Assert.Contains(warnings, w => w.Contains("(misplaced or not persistent): scope unknown player 7 latch \"x\\u000ay\\u0022\" data 2 bytes, base64 AQI=."));
        Assert.Contains(warnings, w => w.Contains("(invalid scope): scope \"" + new string('s', 256) + "\" (cut at 256 of 300 characters) player 8"));
    }

    [Fact]
    public void AnUnchangedSaveWritesNothingAndOnlyChangedOrTouchedRowsAreRewritten()
    {
        var fake = new FakeVehicles();
        var handles = Enumerable.Range(0, 8).Select(_ => new object()).ToArray();
        for (int i = 0; i < handles.Length; i++)
            fake.Saved.Add((handles[i], Scope, i + 1, "", Image("acct-" + i, 3, 3, (byte)i)));
        object latch = new();
        fake.Saved.Add((latch, Scope, 9, "gate", Array.Empty<byte>()));
        using var book = RecordBook.Open(true, fake, 1, 1);
        fake.Fire();
        Assert.Empty(fake.Writes);
        var ledger = book.For(Scope);
        ledger.Rows[3].Bytes = new byte[] { 33 };
        ledger.Rows[3].Revision++;
        fake.Fire();
        var write = Assert.Single(fake.Writes);
        Assert.Same(handles[2], write.Handle);
        Assert.Equal(33, write.Data[^1]);
        fake.Writes.Clear();
        fake.Fire();
        Assert.Empty(fake.Writes);
        fake.Touch(handles[5]);
        fake.Touch(latch);
        var image = fake.Saved[6].Data;
        image[^1] ^= 1;
        fake.Fire();
        Assert.Equal(new[] { handles[5], handles[6], latch }, fake.Writes.Select(w => w.Handle));
        Assert.Same(fake.Saved[5].Data, fake.Writes.Single(w => w.Handle == handles[5]).Data);
        Assert.NotSame(image, fake.Writes.Single(w => w.Handle == handles[6]).Data);
        Assert.Equal(6, fake.Writes.Single(w => w.Handle == handles[6]).Data[^1]);
        fake.Writes.Clear();
        fake.Fire();
        Assert.Empty(fake.Writes);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("overwrite")]
    [InlineData("owner")]
    [InlineData("transient")]
    [InlineData("sector")]
    [InlineData("payload")]
    [InlineData("array")]
    [InlineData("field")]
    public void KitVehiclesAreRewrittenOnlyWhenChangedOrTouched(string tamper)
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, s.TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 4 }));
        Assert.Equal(LatchState.Latched, s.TryLatch("gate", 5).State);
        kit.SaveWorld();
        var vehicles = Enumerable.Range(0, 2).Select(kit.RecordVehicle).ToArray();
        var scopes = vehicles.Select(v => v.Data["scope"]).ToArray();
        kit.SaveWorld();
        Assert.Equal(scopes, vehicles.Select(v => v.Data["scope"]));
        var target = vehicles.Single(v => v.Data["latch"].Length == 0);
        var untouched = vehicles.Single(v => v != target);
        switch (tamper)
        {
            case "delete": kit.DeleteRecordVehicle(Array.IndexOf(vehicles, target)); break;
            case "overwrite": kit.OverwriteRecordVehicle(Array.IndexOf(vehicles, target)); break;
            case "owner": kit.Handoff(target, c, kit.Server); break;
            case "transient": target.Persistent = false; break;
            case "sector": target.IndexedPosition = Vector3.Zero; break;
            case "payload": target.Data["payload"][^1] = 9; break;
            case "array": target.Data["payload"] = target.Data["payload"].Select(b => (byte)(b ^ 1)).ToArray(); break;
            case "field": kit.SetData(target, kit.Server, "extra", new byte[] { 1 }); break;
        }
        kit.SaveWorld();
        var after = Enumerable.Range(0, 2).Select(kit.RecordVehicle).ToArray();
        var row = after.Single(v => v.Data["latch"].Length == 0);
        Assert.Equal(Storage, row.Position);
        Assert.Equal(Storage, row.IndexedPosition);
        Assert.True(row.Persistent);
        Assert.Equal(new[] { "latch", "payload", "player", "scope" }, row.Data.Keys.OrderBy(k => k));
        Assert.Equal(kit.Server.Peer, row.OwnerSeenBy(kit.Server));
        Assert.NotSame(scopes[Array.IndexOf(vehicles, target)], row.Data["scope"]);
        Assert.Equal(new byte[] { 4 }, RecordBook.Row.Decode(row, row.Data["payload"]).Bytes);
        Assert.Same(untouched, after.Single(v => v.Data["latch"].Length != 0));
        Assert.Same(scopes[Array.IndexOf(vehicles, untouched)], untouched.Data["scope"]);
        kit.CrashServer();
        s = kit.Server.Records(Source);
        Assert.True(s.TryRead(Character(c), out var view));
        Assert.Equal(1, view.Revision);
        Assert.Equal(new byte[] { 4 }, view.Bytes);
        Assert.Equal(5, s.TryLatch("gate", 6).Holder);
    }

    [Fact]
    public void ARebindAloneIsEncodedAndSaved()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, s.TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 4 }));
        kit.SaveWorld();
        Assert.True(s.Rebind(c.ReportedPlayerId, "other"));
        kit.SaveWorld();
        kit.CrashServer();
        Steps(kit);
        Assert.Equal(RecordWrite.Refused, kit.Server.Records(Source).TryApply(Character(c), Guid.NewGuid(), _ => new byte[1]));
    }

    [Fact]
    public void ARebindToALongerAccountThanTheStoredImageSaves()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, s.TryApply(Character(c), Guid.NewGuid(), _ => Array.Empty<byte>()));
        kit.SaveWorld();
        Assert.True(s.Rebind(c.ReportedPlayerId, new string('x', 200)));
        kit.SaveWorld();
        kit.CrashServer();
        Steps(kit);
        c.PlatformUser = new string('x', 200);
        Assert.Equal(RecordWrite.Applied, kit.Server.Records(Source).TryApply(Character(c), Guid.NewGuid(), _ => new byte[1]));
    }

    [Fact]
    public void ARecordLoadedFromTheSaveIsNotRewrittenUntilItChanges()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, s.TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 4 }));
        kit.SaveWorld();
        kit.CrashServer();
        Steps(kit);
        var loaded = kit.RecordVehicle(0).Data["payload"];
        kit.SaveWorld();
        Assert.Same(loaded, kit.RecordVehicle(0).Data["payload"]);
        Assert.Equal(RecordWrite.Applied, kit.Server.Records(Source).TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 5 }));
        kit.SaveWorld();
        Assert.NotSame(loaded, kit.RecordVehicle(0).Data["payload"]);
        kit.CrashServer();
        Assert.True(kit.Server.Records(Source).TryRead(Character(c), out var view));
        Assert.Equal(2, view.Revision);
        Assert.Equal(new byte[] { 5 }, view.Bytes);
    }

    [Fact]
    public void TheHostsOwnCharacterCanBeGrantedThroughItsLocalConnectionOrItsSubject()
    {
        var kit = new NetKit(0);
        var host = kit.Server;
        var progress = host.Records(Source);
        var results = new List<RecordWrite>();
        using var reports = host.Open(new Source("example", "reports"), 64, message =>
            results.Add(progress.TryApply(message.Connection, new Guid(message.Payload), _ => new byte[] { message.Payload[0] })));
        var id = Guid.NewGuid();
        Assert.Equal(SendResult.Queued, reports.ToServer(id.ToByteArray()));
        Steps(kit, 2);
        Assert.Equal(new[] { RecordWrite.Applied }, results);
        Assert.True(progress.TryRead(Character(host), out var view));
        Assert.Equal(id.ToByteArray()[0], Assert.Single(view.Bytes));
        Assert.Equal(RecordWrite.AlreadyApplied, progress.TryApply(Character(host), id, _ => throw new InvalidOperationException()));
        Assert.Equal(RecordWrite.Applied, progress.TryApply(Character(host), Guid.NewGuid(), _ => new byte[] { 2 }));
        int calls = 0;
        Assert.Equal(RecordWrite.Refused, progress.TryApply(default(PeerConnection), Guid.NewGuid(), _ => { calls++; return new byte[1]; }));
        Assert.Equal(0, calls);
    }

    private static LatchAnswer Latch(NetKit kit, RecordScope scope, string key, float ttl)
    {
        LatchAnswer? answer = null;
        scope.RequestLatch(key, ttl, a => answer = a);
        Assert.True(kit.RunUntil(() => answer.HasValue, 6));
        return answer.Value;
    }

    [Fact]
    public void ClientsLatchOnlyListedKeysOrKeysUnderAListedPrefixCaseSensitively()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "door" }, ClientLatchPrefixes = new[] { "race." } });
        var client = kit.Clients[0].Records(Source);
        Assert.Equal(LatchState.Latched, Latch(kit, client, "race.1", 0).State);
        Assert.Equal(LatchState.Claimed, Latch(kit, client, "race.2", 5).State);
        Assert.Equal(LatchState.Latched, Latch(kit, client, "door", 0).State);
        foreach (var key in new[] { "Race.3", "race", "doors", "do", "Door", "other" })
            Assert.Equal(LatchState.Refused, Latch(kit, client, key, 0).State);
        Assert.Equal(LatchState.Latched, server.TryLatch("other", 4).State);
        Assert.Equal(kit.Clients[0].ReportedPlayerId, server.TryLatch("race.1", 4).Holder);
        Assert.Equal(LatchState.Busy, server.TryLatch("race.2", 4).State);
        var defaults = new RecordOptions();
        Assert.Empty(defaults.ClientLatchKeys);
        Assert.Empty(defaults.ClientLatchPrefixes);
        var copied = new List<string> { "copy." };
        var later = kit.Server.Records(new Source("later", "copy"), new RecordOptions { ClientLatchPrefixes = copied });
        var laterClient = kit.Clients[0].Records(new Source("later", "copy"));
        copied[0] = "changed.";
        Assert.Equal(LatchState.Latched, Latch(kit, laterClient, "copy.a", 0).State);
        Assert.Equal(LatchState.Refused, Latch(kit, laterClient, "changed.a", 0).State);
        var none = kit.Server.Records(new Source("none", "lists"), new RecordOptions { ClientLatchKeys = null, ClientLatchPrefixes = null });
        Assert.Equal(LatchState.Refused, Latch(kit, kit.Clients[0].Records(new Source("none", "lists")), "a", 0).State);
        Assert.Equal(LatchState.Latched, none.TryLatch("a", 3).State);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123x")]
    [InlineData("ééééééééééééééééééééééééééééééééx")]
    public void InvalidClientLatchPrefixesAreRefusedAtRegistration(string prefix)
    {
        var kit = new NetKit(0);
        Assert.Throws<ArgumentException>(() => kit.Server.Records(Source, new RecordOptions { ClientLatchPrefixes = new[] { "ok", prefix } }));
        Assert.Throws<ArgumentException>(() => kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { prefix } }));
        Assert.NotNull(kit.Server.Records(Source, new RecordOptions { ClientLatchPrefixes = new[] { new string('é', 32) } }));
    }

    private static readonly string[] IllFormed = { "\uD800", "\uDC00", "gate\uD800", "\uDC00\uD800" };
    private const string Emoji = "\uD83D\uDE00";

    private static void WritesStrictly(string text)
    {
        using var writer = new BinaryWriter(new MemoryStream(), new System.Text.UTF8Encoding(false, true));
        writer.Write(text);
    }

    [Fact]
    public void LatchKeysOfIllFormedTextAreRefusedOnEveryPath()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchPrefixes = new[] { "gate" } });
        var client = kit.Clients[0].Records(Source);
        foreach (var key in IllFormed)
        {
            Assert.Equal(LatchState.Refused, server.TryLatch(key, 4).State);
            var answers = new List<LatchState>();
            client.RequestLatch(key, 0, a => answers.Add(a.State));
            client.RequestLatch(key, 5, a => answers.Add(a.State));
            client.CommitLatch(key, a => answers.Add(a.State));
            client.ReleaseLatch(key, a => answers.Add(a.State));
            Assert.Equal(Enumerable.Repeat(LatchState.Refused, 4), answers);
            Assert.Throws<ArgumentException>(() => kit.Server.Records(new Source("keys", "listed"), new RecordOptions { ClientLatchKeys = new[] { key } }));
            Assert.Throws<ArgumentException>(() => kit.Server.Records(new Source("keys", "prefixed"), new RecordOptions { ClientLatchPrefixes = new[] { key } }));
        }
        Assert.Equal(LatchState.Latched, server.TryLatch(Emoji, 4).State);
        Assert.Equal(LatchState.Latched, Latch(kit, client, "gate" + Emoji, 0).State);
        WritesStrictly(Emoji);
        kit.SaveWorld();
        kit.RestartServer();
        Steps(kit);
        var reloaded = kit.Server.Records(Source);
        Assert.Equal(4, reloaded.TryLatch(Emoji, 5).Holder);
        Assert.Equal(kit.Clients[0].ReportedPlayerId, reloaded.TryLatch("gate" + Emoji, 5).Holder);
        Assert.NotNull(kit.Server.Records(new Source("emoji", "keys"), new RecordOptions { ClientLatchKeys = new[] { Emoji } }));
    }

    [Fact]
    public void AScopeOfIllFormedTextIsRefusedAtRegistration()
    {
        var kit = new NetKit(0);
        foreach (var text in IllFormed)
        {
            Assert.Throws<ArgumentException>(() => kit.Server.Records(new Source(text, "progress")));
            Assert.Throws<ArgumentException>(() => kit.Server.Records(new Source("example", text)));
        }
        var scope = kit.Server.Records(new Source(Emoji, Emoji));
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 3 }));
        WritesStrictly(Emoji.Length + "/" + Emoji + Emoji);
        kit.SaveWorld();
        kit.RestartServer();
        Steps(kit);
        Assert.True(kit.Server.Records(new Source(Emoji, Emoji)).TryRead(RecordSubject.World, out var view));
        Assert.Equal(new byte[] { 3 }, view.Bytes);
    }

    [Fact]
    public void ARebindToIllFormedTextChangesNothing()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, s.TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 4 }));
        foreach (var text in IllFormed) Assert.False(s.Rebind(c.ReportedPlayerId, text));
        kit.SaveWorld();
        kit.CrashServer();
        Steps(kit);
        var reloaded = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, reloaded.TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 5 }));
        Assert.True(reloaded.Rebind(c.ReportedPlayerId, Emoji));
        WritesStrictly(Emoji);
        kit.SaveWorld();
        kit.CrashServer();
        Steps(kit);
        c.PlatformUser = Emoji;
        Assert.Equal(RecordWrite.Applied, kit.Server.Records(Source).TryApply(Character(c), Guid.NewGuid(), _ => new byte[] { 6 }));
    }

    [Fact]
    public void ClientLatchesUnderAPrefixShareTheScopesBound()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchPrefixes = new[] { "p." } });
        var client = kit.Clients[0].Records(Source);
        for (int i = 0; i < RecordScope.MaxLatches - 1; i++) Assert.Equal(LatchState.Latched, server.TryLatch("s." + i, 1).State);
        Assert.Equal(LatchState.Latched, Latch(kit, client, "p.last", 0).State);
        Assert.Equal(LatchState.Refused, Latch(kit, client, "p.over", 0).State);
        Assert.Equal(LatchState.Refused, Latch(kit, client, "p.claim", 5).State);
        Assert.Equal(LatchState.Refused, server.TryLatch("s.over", 1).State);
        Assert.Equal(LatchState.AlreadyLatched, Latch(kit, client, "p.last", 0).State);
        kit.SaveWorld();
        Assert.Equal(RecordScope.MaxLatches, kit.RecordVehicleCount);
        kit.RestartServer();
        Steps(kit);
        Assert.Equal(LatchState.Refused, kit.Server.Records(Source).TryLatch("s.again", 1).State);
    }

    [Fact]
    public void AFullScopeStillReleasesALiveClaimAndFreesTheClaimantsSlot()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var keys = Enumerable.Range(0, 17).Select(i => "k" + i).ToArray();
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = keys });
        kit.Server.Records(new Source("second", "scope"), new RecordOptions { ClientLatchKeys = keys });
        var full = kit.Clients[0].Records(Source);
        var other = kit.Clients[0].Records(new Source("second", "scope"));
        Assert.Equal(LatchState.Claimed, Latch(kit, full, keys[0], 30).State);
        for (int i = 1; i < 16; i++) Assert.Equal(LatchState.Claimed, Latch(kit, other, keys[i], 30).State);
        for (int i = 0; i < RecordScope.MaxLatches; i++) Assert.Equal(LatchState.Latched, server.TryLatch("s." + i, 1).State);
        Assert.Equal(LatchState.Refused, Latch(kit, other, keys[16], 30).State);
        LatchAnswer? released = null;
        full.ReleaseLatch(keys[0], a => released = a);
        Assert.True(kit.RunUntil(() => released.HasValue, 6));
        Assert.Equal(LatchState.Released, released.Value.State);
        Assert.Equal(LatchState.Claimed, Latch(kit, other, keys[16], 30).State);
    }

    [Fact]
    public void ReleasingAnotherClientsClaimAnswersBusyWhetherTheScopeIsFullOrNot()
    {
        var kit = new NetKit(2);
        Steps(kit);
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "k" } });
        var holder = kit.Clients[0].Records(Source);
        var other = kit.Clients[1].Records(Source);
        Assert.Equal(LatchState.Claimed, Latch(kit, holder, "k", 30).State);
        var open = Release(kit, other, "k");
        for (int i = 0; i < RecordScope.MaxLatches; i++) Assert.Equal(LatchState.Latched, server.TryLatch("s." + i, 1).State);
        var full = Release(kit, other, "k");
        Assert.Equal((LatchState.Busy, kit.Clients[0].ReportedPlayerId), (open.State, open.Holder));
        Assert.Equal((open.State, open.Holder), (full.State, full.Holder));
        Assert.InRange(full.RemainingSeconds, 1, 30);
        Assert.Equal(LatchState.Released, Release(kit, holder, "k").State);
    }

    private static LatchAnswer Release(NetKit kit, RecordScope scope, string key)
    {
        LatchAnswer? answer = null;
        scope.ReleaseLatch(key, a => answer = a);
        Assert.True(kit.RunUntil(() => answer.HasValue, 6));
        return answer.Value;
    }

    [Fact]
    public void AClaimIsClampedToSixtySecondsAndCannotHoldOffTheServerLonger()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "boss.first-kill" } });
        var client = kit.Clients[0].Records(Source);
        var claim = Latch(kit, client, "boss.first-kill", 1e30f);
        Assert.Equal(LatchState.Claimed, claim.State);
        var busy = server.TryLatch("boss.first-kill", 1);
        Assert.Equal(60, claim.RemainingSeconds);
        Assert.Equal((LatchState.Busy, kit.Clients[0].ReportedPlayerId), (busy.State, busy.Holder));
        Assert.InRange(busy.RemainingSeconds, 59, 60);
        kit.RunUntil(() => false, 59);
        Assert.Equal(LatchState.Busy, server.TryLatch("boss.first-kill", 1).State);
        kit.RunUntil(() => false, 1.1f);
        Assert.Equal(LatchState.Latched, server.TryLatch("boss.first-kill", 1).State);
        Assert.Equal(LatchState.AlreadyLatched, Latch(kit, client, "boss.first-kill", 0).State);
    }

    [Fact]
    public void LeavingReleasesEveryClaimAndItsReservationsAcrossScopes()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        var keys = Enumerable.Range(0, 16).Select(i => "k" + i).ToArray();
        var first = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = keys });
        var second = kit.Server.Records(new Source("second", "scope"), new RecordOptions { ClientLatchKeys = keys });
        var a = c.Records(Source);
        var b = c.Records(new Source("second", "scope"));
        for (int i = 0; i < 8; i++) Assert.Equal(LatchState.Claimed, Latch(kit, a, keys[i], 30).State);
        for (int i = 8; i < 16; i++) Assert.Equal(LatchState.Claimed, Latch(kit, b, keys[i], 30).State);
        Assert.Equal(LatchState.Refused, Latch(kit, a, keys[15], 30).State);
        Assert.Equal(LatchState.Busy, first.TryLatch(keys[0], 1).State);
        kit.Relog(c, c.Peer);
        Steps(kit);
        Assert.Equal(LatchState.Latched, first.TryLatch(keys[0], 1).State);
        Assert.Equal(LatchState.Latched, second.TryLatch(keys[8], 1).State);
        for (int i = 1; i < 8; i++) Assert.Equal(LatchState.Claimed, Latch(kit, a, keys[i], 30).State);
        for (int i = 9; i < 16; i++) Assert.Equal(LatchState.Claimed, Latch(kit, b, keys[i], 30).State);
        Assert.Equal(LatchState.Claimed, Latch(kit, b, keys[0], 30).State);
        Assert.Equal(LatchState.Claimed, Latch(kit, a, keys[8], 30).State);
        Assert.Equal(LatchState.Refused, Latch(kit, a, keys[15], 30).State);
    }

    [Fact]
    public void ExpiredClaimsFreeTheirReservationEvenBeforeTheirScopeSweeps()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var keys = Enumerable.Range(0, 17).Select(i => "k" + i).ToArray();
        kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = keys });
        var other = kit.Server.Records(new Source("other", "scope"), new RecordOptions { ClientLatchKeys = keys });
        var a = kit.Clients[0].Records(Source);
        var b = kit.Clients[0].Records(new Source("other", "scope"));
        for (int i = 0; i < 16; i++) Assert.Equal(LatchState.Claimed, Latch(kit, a, keys[i], 2).State);
        Assert.Equal(LatchState.Refused, Latch(kit, b, keys[16], 2).State);
        kit.RunUntil(() => false, 2.05f);
        Assert.Equal(LatchState.Claimed, Latch(kit, b, keys[16], 2).State);
        Assert.Equal(LatchState.Latched, other.TryLatch(keys[0], 1).State);
    }

    private static byte[] Raw(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    [Fact]
    public void OpeningSetsAsideEveryMalformedOrNonCanonicalObject()
    {
        var fake = new FakeVehicles();
        var good = Image("acct", 2, 2, 1);
        var duplicateGrant = Guid.NewGuid();
        var bad = new (string Scope, long Player, string Latch, byte[] Data)[]
        {
            (Scope, 0, "holderless", Array.Empty<byte>()),
            (Scope, 5, "payloaded", new byte[] { 1 }),
            (Scope, 11, "", Raw(w => { w.Write((byte)1); w.Write("acct"); w.Write(5L); w.Write(2); w.Write(Guid.NewGuid().ToByteArray()); w.Write(Guid.NewGuid().ToByteArray()); })),
            (Scope, 12, "", Raw(w => { w.Write((byte)1); w.Write("acct"); w.Write(2L); w.Write(2); w.Write(duplicateGrant.ToByteArray()); w.Write(duplicateGrant.ToByteArray()); })),
            (Scope, 13, "", new byte[] { 1, 5 }),
            (Scope, 14, "", Raw(w => { w.Write((byte)1); w.Write("acct"); w.Write(1L); w.Write(1); w.Write(new byte[5]); })),
            ("07/exampleprogress", 15, "", good),
            ("17/exampleprogress", 16, "", good),
            ("0/x", 17, "", good),
            ("/exampleprogress", 18, "", good),
            ("x/exampleprogress", 19, "", good),
            (Scope, 0, "", Image("acct", 1, 1, 3)),
            (Scope, 21, "", Image("", 1, 1, 3)),
            ("7/example", 22, "", good),
        };
        foreach (var b in bad) fake.Saved.Add((new object(), b.Scope, b.Player, b.Latch, b.Data));
        object sound = new();
        fake.Saved.Add((sound, Scope, 20, "", good));
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        Assert.Equal(new long[] { 20 }, book.For(Scope).Rows.Keys);
        Assert.Empty(book.For(Scope).Latches);
        Assert.Empty(book.For("07/exampleprogress").Rows);
        Assert.Empty(book.For("17/exampleprogress").Rows);
        Assert.Contains($"set aside {bad.Length} ", warnings[0]);
        Assert.Equal(new[] { "latch without holder", "latch with data", "undecodable", "undecodable", "undecodable", "undecodable",
            "invalid scope", "invalid scope", "invalid scope", "invalid scope", "invalid scope", "invalid scope",
            "binding does not match subject", "binding does not match subject" }.OrderBy(r => r),
            warnings.Skip(1).Select(w => w.Substring(w.IndexOf('(') + 1, w.IndexOf(')') - w.IndexOf('(') - 1)).OrderBy(r => r));
        fake.Fire();
        Assert.Equal(new HashSet<object> { sound, fake.Keeper }, fake.SweptOwned);
        Assert.Equal(bad.Length, fake.SweptQuarantine.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningKeepsTheSameRecordsAtTheBoundInAnyListingOrder(bool reversed)
    {
        var fake = new FakeVehicles();
        var image = Image("acct", 1, 1, 1);
        var saved = new List<(object Handle, string Scope, long Player, string Latch, byte[] Data)>();
        for (int i = 1; i <= 4097; i++) saved.Add((new object(), Scope, i, "", image));
        for (int i = 1; i <= 4097; i++) saved.Add((new object(), Scope, 7, "k" + i, Array.Empty<byte>()));
        if (reversed) saved.Reverse();
        fake.Saved.AddRange(saved);
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        Assert.Equal(Enumerable.Range(1, 4096).Select(i => (long)i), book.For(Scope).Rows.Keys.OrderBy(k => k));
        var latches = Enumerable.Range(1, 4097).Select(i => "k" + i).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(latches.Take(4096), book.For(Scope).Latches.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Contains("set aside 2 ", warnings[0]);
        Assert.Equal(new[] { "player 4097 latch \"\"", $"player 7 latch \"{latches[^1]}\"" },
            warnings.Where(w => w.Contains("(over the scope limit)")).Select(w => w.Substring(w.IndexOf("player "), w.IndexOf(" data ") - w.IndexOf("player "))).OrderBy(w => w, StringComparer.Ordinal));
        Assert.Equal(3, warnings.Count);
    }

    [Fact]
    public void TheStorageZoneIncludesItsLowerEdgesAndExcludesItsUpperEdges()
    {
        Assert.True(RecordBook.InStorage(16288f, 16288f));
        Assert.True(RecordBook.InStorage(16351.998f, 16351.998f));
        Assert.False(RecordBook.InStorage(16287.998f, 16300f));
        Assert.False(RecordBook.InStorage(16300f, 16287.998f));
        Assert.False(RecordBook.InStorage(16352f, 16300f));
        Assert.False(RecordBook.InStorage(16300f, 16352f));
        var kit = new NetKit(1);
        Steps(kit);
        var c = kit.Clients[0];
        kit.Server.Records(Source);
        var edge = kit.Spawn("Rock", new Vector3(16288f, 0, 16288f), c);
        Assert.True(kit.RunUntilServerHas(edge));
        var outside = kit.Spawn("Rock", new Vector3(16287.998f, 0, 16288f), c);
        Assert.True(kit.RunUntilServerHas(outside));
        kit.SaveWorld();
        Assert.Null(kit.Find(edge.Key));
        Assert.Same(outside, kit.Find(outside.Key));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(50)]
    [InlineData(55)]
    public void AnInPlaceEditAnywhereInTheStoredImageIsRewritten(int offsetFromEnd)
    {
        var fake = new FakeVehicles();
        object handle = new();
        var image = Image("account", 2, 2, 1, 2, 3, 4, 5, 6, 7, 8);
        fake.Saved.Add((handle, Scope, 4, "", image));
        using var book = RecordBook.Open(true, fake, 1, 1);
        fake.Fire();
        Assert.Empty(fake.Writes);
        image[^offsetFromEnd] ^= 0x40;
        fake.Fire();
        var write = Assert.Single(fake.Writes);
        Assert.NotSame(image, write.Data);
        image[^offsetFromEnd] ^= 0x40;
        Assert.Equal(image, write.Data);
    }
}

using System.Numerics;
using System.Text;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Foreign record objects, client latch limits, the host's own character and change-detected saves.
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

    // A client's object messages can create any prefab and fields at any position, and invalidate its sector list.
    private static KitObject Forge(NetKit kit, KitMachine by, long player, string latch, byte[] payload)
    {
        var forged = kit.Spawn(Vehicle, Storage, by);
        forged.Data["scope"] = Encoding.UTF8.GetBytes(Scope);
        forged.Data["player"] = BitConverter.GetBytes(player);
        forged.Data["latch"] = Encoding.UTF8.GetBytes(latch);
        forged.Data["payload"] = payload;
        forged.IndexedPosition = Vector3.Zero;
        return forged;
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
        public IEnumerable<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Scan()
        {
            foreach (var saved in Saved) payloads[saved.Handle] = saved.Data;
            return Saved;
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

    [Fact]
    public void OpeningSetsAsideDuplicateUndecodableAndInconsistentObjectsAndKeepsEveryOtherRecord()
    {
        var fake = new FakeVehicles();
        object real = new(), copy = new(), broken = new(), stranger = new(), gate = new(), gateCopy = new(), other = new(), mismatch = new();
        fake.Saved.Add((real, Scope, 42, "", Image("acct", 1, 1, 1)));
        fake.Saved.Add((copy, Scope, 42, "", Image("forger", 9, 9, 2)));
        fake.Saved.Add((broken, "5/otherscope", 7, "", new byte[] { 255 }));
        fake.Saved.Add((stranger, "5/otherscope", 8, "", Image("acct-8", 2, 2, 8)));
        fake.Saved.Add((gate, Scope, 5, "gate", Array.Empty<byte>()));
        fake.Saved.Add((gateCopy, Scope, 6, "gate", Array.Empty<byte>()));
        fake.Saved.Add((other, Scope, 5, "door", Array.Empty<byte>()));
        fake.Saved.Add((mismatch, Scope, 0, "", Image("acct", 1, 1, 3)));
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        var ledger = book.For(Scope);
        Assert.Empty(ledger.Rows);
        Assert.Equal(new[] { "door" }, ledger.Latches.Keys);
        Assert.Equal(2, book.For("5/otherscope").Rows.Single().Value.Revision);
        Assert.Equal(new[] { stranger, other }, fake.Reowned);
        var warning = Assert.Single(warnings);
        Assert.Contains("6 ", warning);
        fake.Fire();
        Assert.Equal(new HashSet<object> { stranger, other }, fake.SweptOwned);
        Assert.Equal(new HashSet<object> { real, copy, broken, gate, gateCopy, mismatch }, fake.SweptQuarantine);
        fake.Fire();
        Assert.Empty(fake.SweptQuarantine);
        Assert.Single(warnings);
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
        // A grant changes only its own row.
        ledger.Rows[3].Bytes = new byte[] { 33 };
        ledger.Rows[3].Revision++;
        fake.Fire();
        var write = Assert.Single(fake.Writes);
        Assert.Same(handles[2], write.Handle);
        Assert.Equal(33, write.Data[^1]);
        fake.Writes.Clear();
        fake.Fire();
        Assert.Empty(fake.Writes);
        // A peer or the game touched one vehicle, and another mod edited one saved array in place.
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
        // Every rewrite encodes the scope field again, so its array identity shows whether a vehicle was rewritten.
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
            case "field": target.Data["extra"] = new byte[] { 1 }; break;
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
        foreach (var key in new[] { "Race.3", "race", "doors", "Door", "other" })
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
    public void AClaimIsClampedToSixtySecondsAndCannotHoldOffTheServerLonger()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "boss.first-kill" } });
        var client = kit.Clients[0].Records(Source);
        var claim = Latch(kit, client, "boss.first-kill", 1e30f);
        Assert.Equal(LatchState.Claimed, claim.State);
        var busy = server.TryLatch("boss.first-kill", 1);
        Assert.Equal((LatchState.Busy, kit.Clients[0].ReportedPlayerId, claim.Until), (busy.State, busy.Holder, busy.Until));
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
        Assert.Contains($"set aside {bad.Length} ", Assert.Single(warnings));
        fake.Fire();
        Assert.Equal(new HashSet<object> { sound }, fake.SweptOwned);
        Assert.Equal(bad.Length, fake.SweptQuarantine.Count);
    }

    [Fact]
    public void OpeningKeepsAtMostTheBoundOfRowsAndLatchesPerScope()
    {
        var fake = new FakeVehicles();
        var image = Image("acct", 1, 1, 1);
        for (int i = 1; i <= 4097; i++) fake.Saved.Add((new object(), Scope, i, "", image));
        for (int i = 1; i <= 4097; i++) fake.Saved.Add((new object(), Scope, 7, "k" + i, Array.Empty<byte>()));
        var warnings = new List<string>();
        using var book = RecordBook.Open(true, fake, 1, 1, warnings.Add);
        Assert.Equal(4096, book.For(Scope).Rows.Count);
        Assert.Equal(4096, book.For(Scope).Latches.Count);
        Assert.Contains("set aside 2 ", Assert.Single(warnings));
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

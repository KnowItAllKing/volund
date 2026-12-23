using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordTests
{
    private static readonly Source Source = new("example", "progress");
    private static readonly RecordSubject World = RecordSubject.World;
    private static readonly Guid Grant = new("809620b6-139d-4741-bd31-34b560367b4c");
    private static RecordSubject Subject(KitMachine c) => RecordSubject.Character(c.ReportedPlayerId);
    private static RecordWrite Put(RecordScope s, RecordSubject p, byte value) => s.TryApply(p, Guid.NewGuid(), _ => new[] { value });
    private static RecordView Read(RecordScope scope, RecordSubject p)
    {
        Assert.True(scope.TryRead(p, out var view));
        Assert.Equal(p, view.Subject);
        return view;
    }
    private static void Steps(NetKit kit, int n = 8) { for (int i = 0; i < n; i++) kit.Step(); }
    private static NetKit Network(int clients = 1)
    {
        var kit = new NetKit(clients);
        Steps(kit);
        Assert.True(kit.RunUntilServerHasCharacters());
        return kit;
    }
    private static RecordView? Ask(NetKit kit, RecordScope scope, bool world = false)
    {
        int count = 0;
        RecordView? view = null;
        void Answer(RecordView? value) { count++; view = value; }
        if (world) scope.RequestWorld(Answer); else scope.RequestOwn(Answer);
        Assert.True(kit.RunUntil(() => count == 1, 6));
        return view;
    }

    [Fact]
    public void ScopeAndSubjectAreIndependentAndAllByteArraysAreSnapshots()
    {
        var kit = Network();
        var subject = Subject(kit.Clients[0]);
        using var a = kit.Server.Records(new Source("a/", "b"));
        using var b = kit.Server.Records(new Source("a", "/b"));
        byte[] initial = { 2 };
        Assert.Equal(RecordWrite.Applied, a.TryApply(subject, Grant, v => { Assert.Empty(v.Bytes); Assert.Equal(0, v.Revision); return initial; }));
        initial[0] = 37;
        Read(a, subject).Bytes[0] = 38;
        Assert.Equal(new byte[] { 2 }, Read(a, subject).Bytes);
        Assert.False(b.TryRead(subject, out _));
        Assert.False(a.TryRead(World, out _));
        Assert.Equal(RecordWrite.Applied, b.TryApply(subject, Grant, _ => initial));
        Assert.Equal(RecordWrite.Applied, a.TryApply(World, Grant, _ => initial));
        Assert.Equal(2, a.Subjects.Count());
        a.Dispose();
        using var again = kit.Server.Records(new Source("a/", "b", 17));
        Assert.Equal(1, Read(again, subject).Revision);
    }

    [Fact]
    public void KeepsExactlyTheLast1024CommittedGrantsInCommitOrderAcrossLoad()
    {
        var kit = Network(0);
        var scope = kit.Server.Records(Source);
        var ids = Enumerable.Range(0, 1025).Select(_ => Guid.NewGuid()).Reverse().ToArray();
        foreach (var id in ids) Assert.Equal(RecordWrite.Applied, scope.TryApply(World, id, _ => Array.Empty<byte>()));
        kit.SaveWorld();
        kit.RestartServer();
        Assert.False(scope.Ready);
        scope = kit.Server.Records(Source);
        foreach (var id in ids.Skip(1).Reverse())
            Assert.Equal(RecordWrite.AlreadyApplied, scope.TryApply(World, id, _ => throw new Exception()));
        Assert.Equal(RecordWrite.Applied, scope.TryApply(World, ids[0], _ => new byte[] { 3 }));
        Assert.Equal(1026, Read(scope, World).Revision);
    }

    [Fact]
    public void ChangeFailureAndReentryCannotConsumeGrantOrPartiallyModifyRecord()
    {
        var kit = Network(0);
        var s = kit.Server.Records(Source, new RecordOptions { MaxBytes = 1 });
        Put(s, World, 6);
        Assert.Equal(RecordWrite.Refused, s.TryApply(World, Grant, v => { v.Bytes[0]++; throw new Exception("bad callback"); }));
        Assert.Equal(RecordWrite.Refused, s.TryApply(World, Grant, _ => null));
        Assert.Equal(RecordWrite.Refused, s.TryApply(World, Grant, _ => new byte[2]));
        Assert.Equal(1, Read(s, World).Revision);
        Assert.Equal(6, Read(s, World).Bytes[0]);
        Assert.Equal(RecordWrite.Applied, s.TryApply(World, Grant, v =>
        {
            Assert.Equal(RecordWrite.Refused, Put(s, World, 8));
            return v.Bytes;
        }));
        int calls = 0;
        Assert.Equal(RecordWrite.AlreadyApplied, s.TryApply(World, Grant, _ => { calls++; return Array.Empty<byte>(); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void HardBoundsApplyPerScopeToCommittedSubjectsAndPayloads()
    {
        var kit = Network();
        var s = kit.Server.Records(Source);
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Server.Records(new Source("m", "q"), new RecordOptions { MaxBytes = 16385 }));
        Assert.Equal(RecordWrite.Refused, s.TryApply(World, Grant, _ => new byte[16385]));
        Assert.Empty(s.Subjects);
        Assert.Equal(RecordWrite.Applied, s.TryApply(World, Grant, _ => new byte[16384]));
        var client = kit.Clients[0];
        kit.CharacterDelay = 0;
        for (int id = 1; id < 4096; id++)
        {
            client.ReportedPlayerId = 100000 + id;
            Assert.True(kit.RunUntilServerHasCharacter(client));
            Assert.Equal(RecordWrite.Applied, Put(s, Subject(client), 7));
        }
        client.ReportedPlayerId++;
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(RecordWrite.Refused, Put(s, Subject(client), 8));
        Assert.False(s.TryRead(Subject(client), out _));
        Assert.Equal(4096, s.Subjects.Count());
        Assert.Equal(RecordWrite.Applied, Put(s, World, 9));
        Assert.True(s.Remove(RecordSubject.Character(100001)));
        Assert.Equal(RecordWrite.Applied, Put(s, Subject(client), 8));
        Assert.Equal(4096, s.Subjects.Count());
        Assert.Equal(RecordWrite.Applied, Put(kit.Server.Records(new Source("other", "progress")), Subject(client), 8));
    }

    [Fact]
    public void SubjectGrantsRequireAnAccountForFirstWriteAndRejectAConnectedMismatch()
    {
        var kit = new NetKit(2, options: new NetKitOptions { ClientVersions = new[] { PeerProtocol.Version, 0 } });
        Steps(kit);
        var bound = kit.Clients[0];
        var other = kit.Clients[1];
        var subject = Subject(bound);
        var scope = kit.Server.Records(Source);
        kit.Disconnect(bound);
        Assert.Equal(RecordWrite.Refused, scope.TryApply(subject, Grant, _ => throw new Exception("unexpected callback")));
        kit.Connect(bound);
        Steps(kit);
        Assert.Equal(RecordWrite.Applied, Put(scope, subject, 1));
        var connection = kit.Server.Protocol.Connection(bound.Peer);
        kit.Disconnect(bound);
        Assert.Equal(RecordWrite.Refused, scope.TryApply(connection, Grant, _ => throw new Exception("unexpected callback")));
        Assert.Equal(RecordWrite.Applied, scope.TryApply(subject, Grant, v => new[] { (byte)(v.Bytes[0] + 1) }));
        Assert.Equal(RecordWrite.AlreadyApplied, scope.TryApply(subject, Grant, _ => throw new Exception("unexpected callback")));
        other.ReportedPlayerId = subject.PlayerId;
        Assert.True(kit.RunUntilServerHasCharacter(other));
        Assert.Equal(RecordWrite.Refused, Put(scope, subject, 99));
        kit.Connect(bound);
        Steps(kit);
        Assert.Equal(RecordWrite.Refused, Put(scope, subject, 99));
        kit.Disconnect(other);
        var view = Ask(kit, bound.Records(Source))!.Value;
        Assert.True(view.Exists);
        Assert.Equal(2, view.Revision);
        Assert.Equal(new byte[] { 2 }, view.Bytes);
    }

    [Fact]
    public void RemovalPushPrecedesSameUpdateRecreationAndOnlyGoesToTheBoundAccount()
    {
        var kit = Network(2);
        var client = kit.Clients[0];
        var other = kit.Clients[1];
        var subject = Subject(client);
        var server = kit.Server.Records(Source);
        var mirror = client.Records(Source);
        var updates = new List<RecordView>();
        mirror.OwnChanged += updates.Add;
        var otherUpdates = new List<RecordView>();
        other.Records(Source).OwnChanged += otherUpdates.Add;
        var link = kit.Link(kit.Server, client);
        link.Duplicate = 1;
        Put(server, subject, 4);
        Put(server, subject, 5);
        Steps(kit);
        Assert.Equal(2, Assert.Single(updates).Revision);

        other.ReportedPlayerId = subject.PlayerId;
        Assert.True(kit.RunUntilServerHasCharacter(other));
        link.QueuedBytes = 10240;
        Assert.False(mirror.Remove(subject));
        Assert.True(server.Remove(subject));
        Assert.False(server.Remove(subject));
        Assert.False(server.TryRead(subject, out _));
        Assert.DoesNotContain(subject, server.Subjects);
        other.ReportedPlayerId++;
        Assert.True(kit.RunUntilServerHasCharacter(other));
        Assert.Equal(RecordWrite.Applied, server.TryApply(subject, Grant, view =>
        {
            Assert.False(view.Exists);
            Assert.Equal(0, view.Revision);
            Assert.Empty(view.Bytes);
            return new byte[] { 6 };
        }));
        Steps(kit);
        Assert.Single(updates);
        link.QueuedBytes = 0;
        Steps(kit);
        Assert.Equal(new long[] { 2, 0, 1 }, updates.Select(v => v.Revision));
        var removed = updates[1];
        Assert.False(removed.Exists);
        Assert.Empty(removed.Bytes);
        Assert.Equal((subject, kit.WorldUid, kit.Server.Peer), (removed.Subject, removed.WorldUid, removed.Session));
        Assert.True(updates[2].Exists);
        Assert.Equal(new byte[] { 6 }, updates[2].Bytes);
        Assert.Empty(otherUpdates);
    }

    [Fact]
    public void RemovalClearsVehicleBindingAndHistoryAtSaveAndKeepsLatches()
    {
        var kit = Network();
        var client = kit.Clients[0];
        var subject = Subject(client);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(subject, Grant, _ => new byte[] { 4 }));
        Assert.Equal(LatchState.Latched, scope.TryLatch("door", subject.PlayerId).State);
        int before = kit.SaveWorld();
        Assert.Equal(2, kit.RecordVehicleCount);
        Assert.True(scope.Remove(subject));
        Assert.Equal(2, kit.RecordVehicleCount);
        kit.CrashServer();
        Steps(kit);
        scope = kit.Server.Records(Source);
        Assert.Equal(new byte[] { 4 }, Read(scope, subject).Bytes);
        Assert.Equal(RecordWrite.AlreadyApplied, scope.TryApply(subject, Grant, _ => throw new Exception("unexpected callback")));
        kit.OverwriteRecordVehicle(0);
        Assert.True(scope.Remove(subject));
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordVehicleCount);
        kit.CrashServer();
        Steps(kit);
        scope = kit.Server.Records(Source);
        Assert.False(scope.TryRead(subject, out _));
        Assert.Equal(subject.PlayerId, scope.TryLatch("door", 1).Holder);
        kit.Disconnect(client);
        Assert.Equal(RecordWrite.Refused, scope.TryApply(subject, Grant, _ => new byte[] { 5 }));
        client.PlatformUser = "another-account";
        kit.Connect(client);
        Steps(kit);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(subject, Grant, _ => new byte[] { 5 }));
        Assert.Equal(1, Read(scope, subject).Revision);
        kit.RestoreBackup(before);
        Steps(kit);
        scope = kit.Server.Records(Source);
        Assert.Equal(new byte[] { 4 }, Read(scope, subject).Bytes);
        Assert.Equal(RecordWrite.Refused, Put(scope, subject, 99));
    }

    [Fact]
    public void PublicWorldRemovalReadsAsMissingAndRaisesNoOwnChanged()
    {
        var kit = Network();
        var options = new RecordOptions { WorldRecordPublic = true };
        var scope = kit.Server.Records(Source, options);
        var mirror = kit.Clients[0].Records(Source, options);
        var pushes = new List<RecordView>();
        mirror.OwnChanged += pushes.Add;
        Assert.Equal(RecordWrite.Applied, scope.TryApply(World, Grant, _ => Array.Empty<byte>()));
        Assert.True(Ask(kit, mirror, true)!.Value.Exists);
        Assert.True(scope.Remove(World));
        Assert.Null(Ask(kit, mirror, true));
        Assert.False(scope.TryRead(World, out _));
        Assert.Empty(pushes);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(World, Grant, _ => new byte[] { 3 }));
        Assert.Equal(1, Ask(kit, mirror, true)!.Value.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairsBackingObjectsEvenWithoutANewGrant(bool delete)
    {
        var kit = Network();
        var scope = kit.Server.Records(Source);
        var p = Subject(kit.Clients[0]);
        Assert.Equal(RecordWrite.Applied, Put(scope, p, 17));
        kit.SaveWorld();
        if (delete) kit.DeleteRecordVehicle(0); else kit.OverwriteRecordVehicle(0);
        Assert.Equal(new byte[] { 17 }, Read(scope, p).Bytes);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordVehicleCount);
        Assert.Equal(kit.Server.Peer, kit.RecordVehicleOwner(0));
        kit.RestartServer();
        scope = kit.Server.Records(Source);
        Assert.Equal(new byte[] { 17 }, Read(scope, p).Bytes);
        Assert.Equal(kit.Server.Peer, kit.RecordVehicleOwner(0));
        kit.OverwriteRecordVehicle(0);
        Assert.Equal(0, kit.RecordVehicleOwner(0));
        Steps(kit);
        Assert.Equal(RecordWrite.Applied, Put(scope, p, 18));
        kit.SaveWorld();
        kit.CrashServer();
        Assert.Equal(new byte[] { 18 }, Read(kit.Server.Records(Source), p).Bytes);
    }

    [Fact]
    public void RestoreRollsBackBytesHistoryLatchAndBindingAndCrashLosesUnsavedWork()
    {
        var kit = Network();
        var s = kit.Server.Records(Source);
        var c = kit.Clients[0];
        var p = Subject(c);
        Put(s, p, 1);
        int first = kit.SaveWorld();
        Assert.Equal(RecordWrite.Applied, s.TryApply(p, Grant, _ => new byte[] { 2 }));
        Assert.Equal(LatchState.Latched, s.TryLatch("won", 5).State);
        Assert.True(s.Rebind(p.PlayerId, "other"));
        kit.SaveWorld();
        Put(s, World, 12);
        kit.CrashServer();
        s = kit.Server.Records(Source);
        Steps(kit);
        Assert.False(s.TryRead(World, out _));
        Assert.Equal(2, Read(s, p).Revision);
        Assert.Equal(RecordWrite.Refused, Put(s, p, 3));
        Assert.Equal(5, s.TryLatch("won", 9).Holder);
        kit.RestoreBackup(first);
        s = kit.Server.Records(Source);
        Steps(kit);
        Assert.Equal(new byte[] { 1 }, Read(s, p).Bytes);
        Assert.Equal(RecordWrite.Applied, s.TryApply(p, Grant, _ => new byte[] { 7 }));
        Assert.Equal(LatchState.Latched, s.TryLatch("won", 8).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindingUsesTheSocketWhereAvailableAndReportedIdentityOtherwise(bool socket)
    {
        var kit = Network(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        a.PlatformUser = socket ? "socket-A" : "";
        b.PlatformUser = socket ? "socket-B" : "";
        a.ReportedPlatformUser = "reported-A";
        b.ReportedPlatformUser = socket ? "reported-A" : "reported-B";
        var server = kit.Server.Records(Source);
        var remote = b.Records(Source);
        Put(server, Subject(a), 42);
        b.ReportedPlayerId = a.ReportedPlayerId;
        Assert.True(kit.RunUntilServerHasCharacter(b));
        Assert.Equal(RecordWrite.Refused, Put(server, Subject(a), 9));
        Assert.Null(Ask(kit, remote));
        kit.Disconnect(a);
        Assert.Equal(RecordWrite.Refused, Put(server, Subject(b), 9));
        Assert.Equal(1, Read(server, Subject(b)).Revision);
        Assert.Contains(kit.Trace, e => e.Data.Contains("binding"));
        Assert.True(server.Rebind(b.ReportedPlayerId, socket ? b.PlatformUser : b.ReportedPlatformUser));
        Assert.Equal(new byte[] { 42 }, Ask(kit, remote)!.Value.Bytes);
        Assert.Equal(RecordWrite.Applied, Put(server, Subject(b), 2));
        Assert.Equal(RecordWrite.Refused, Put(remote, Subject(b), 3));
        Assert.False(remote.Rebind(b.ReportedPlayerId, "me"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MirrorReassemblesMaximumRecordOnceAndOwnReadIsIsolated(bool publish)
    {
        var kit = Network(2);
        var a = kit.Clients[0]; var b = kit.Clients[1];
        var options = new RecordOptions { WorldRecordPublic = publish };
        var s = kit.Server.Records(Source, options);
        var mirror = a.Records(Source, options);
        var other = b.Records(Source, options);
        var bytes = new byte[16384];
        new Random(6).NextBytes(bytes);
        var changes = new List<RecordView>();
        mirror.OwnChanged += changes.Add;
        int leaked = 0; other.OwnChanged += _ => leaked++;
        kit.Link(kit.Server, a).Duplicate = 1;
        kit.Link(kit.Server, a).Reorder = .09;
        Put(s, Subject(a), 12);
        Assert.Equal(RecordWrite.Applied, s.TryApply(Subject(a), Grant, _ => bytes));
        Put(s, World, 10);
        Steps(kit, 25);
        var push = Assert.Single(changes);
        Assert.Equal(0, leaked);
        Assert.Equal(bytes, push.Bytes);
        Assert.Equal(2, push.Revision);
        Assert.Equal(kit.Server.Peer, push.Session);
        Assert.Equal(kit.WorldUid, push.WorldUid);
        Assert.Equal(bytes, Ask(kit, mirror)!.Value.Bytes);
        Assert.Null(Ask(kit, other));
        var world = Ask(kit, other, true);
        if (publish) Assert.Equal(new byte[] { 10 }, world!.Value.Bytes); else Assert.Null(world);
    }

    [Fact]
    public void LocalRequestsUseTheSameDeferredProtocolAndSwitchDropsOldReplies()
    {
        var kit = Network(0);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, Put(scope, Subject(kit.Server), 3));
        Assert.Equal(new byte[] { 3 }, Ask(kit, scope)!.Value.Bytes);
        bool called = false;
        scope.RequestOwn(v => { Assert.Null(v); called = true; });
        Assert.False(called);
        kit.SwitchWorld(99);
        Assert.True(called);
        var fresh = kit.Server.Records(Source);
        Assert.False(fresh.TryRead(Subject(kit.Server), out _));
        Put(fresh, Subject(kit.Server), 4);
        Assert.Equal(99, Ask(kit, fresh)!.Value.WorldUid);
    }

    [Fact]
    public void RacingClaimsCommitOnlyOnceReleaseAndExpiryUseServerMonotonicTime()
    {
        var kit = Network(2);
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "gate" } });
        var a = kit.Clients[0].Records(Source); var b = kit.Clients[1].Records(Source);
        LatchAnswer? x = null, y = null;
        a.RequestLatch("gate", 2, v => x = v);
        b.RequestLatch("gate", 2, v => y = v);
        Steps(kit);
        Assert.Equal(LatchState.Claimed, x!.Value.State);
        Assert.Equal(LatchState.Busy, y!.Value.State);
        Assert.Equal(x.Value.Holder, y.Value.Holder);
        Assert.Equal(2, x.Value.RemainingSeconds);
        Assert.InRange(y.Value.RemainingSeconds, 1.5, 2);
        b.CommitLatch("gate", v => y = v); Steps(kit);
        Assert.Equal(LatchState.Busy, y.Value.State);
        kit.JumpWorldTime(999);
        a.ReleaseLatch("gate", v => x = v); Steps(kit);
        Assert.Equal(LatchState.Released, x.Value.State);
        b.RequestLatch("gate", .5f, v => y = v); Steps(kit);
        Assert.Equal(LatchState.Claimed, y.Value.State);
        kit.Step(1);
        b.CommitLatch("gate", v => y = v); Steps(kit);
        Assert.Equal(LatchState.Refused, y.Value.State);
        a.RequestLatch("gate", 1, v => x = v); Steps(kit);
        a.CommitLatch("gate", v => x = v); Steps(kit);
        Assert.Equal(LatchState.Latched, x.Value.State);
        b.RequestLatch("gate", 0, v => y = v); Steps(kit);
        Assert.Equal(LatchState.AlreadyLatched, y.Value.State);
        Assert.Equal(kit.Clients[0].ReportedPlayerId, y.Value.Holder);
    }

    [Fact]
    public void ProtectionUsesPrefixAndActualInboundContextAndDisposesIndependently()
    {
        var keys = new ProtectedKeys();
        using var first = keys.Protect(Source, "Milestone.");
        var second = keys.Protect(new Source("second", "mod"), "MILESTONE.");
        Assert.False(keys.Allows("milestone.A 2", true));
        Assert.True(keys.Allows("milestone.A 2", false));
        Assert.True(keys.Allows("xmilestone.A", true));
        second.Dispose();
        Assert.False(keys.Allows("Milestone.A", true));
        first.Dispose();
        Assert.True(keys.Allows("Milestone.A", true));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(17)]
    public void AReplyForAnotherWorldOrSessionCannotFinishAPendingRead(int tagOffset)
    {
        var kit = Network();
        var client = kit.Clients[0];
        var options = new RecordOptions { WorldRecordPublic = true };
        var s = kit.Server.Records(Source, options);
        var c = client.Records(Source, options);
        Put(s, World, 91);
        kit.Link(kit.Server, client).Hold();
        int answers = 0;
        c.RequestWorld(view => { Assert.Equal(91, view!.Value.Bytes[0]); answers++; });
        Steps(kit);
        var good = Convert.FromBase64String(kit.Trace.Last(e => e.Kind == "send" && e.From == kit.Server.Peer && e.To == client.Peer).Data);
        int nameLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(good.AsSpan(9));
        var stale = (byte[])good.Clone();
        stale[11 + nameLength + tagOffset] ^= 1;
        client.Protocol.Receive(kit.Server.Peer, stale);
        Steps(kit);
        Assert.Equal(0, answers);
        kit.Link(kit.Server, client).Release();
        Steps(kit);
        Assert.Equal(1, answers);
    }

    [Fact]
    public void ACommitThatLosesItsConnectionCannotBindTheReplacementCharacter()
    {
        var kit = Network();
        var s = kit.Server.Records(Source);
        var c = kit.Clients[0];
        var p = Subject(c);
        Assert.Equal(RecordWrite.Refused, s.TryApply(p, Grant, _ =>
        {
            c.PlatformUser = "replacement";
            return new byte[] { 11 };
        }));
        Assert.False(s.TryRead(p, out _));
        Assert.Equal(RecordWrite.Applied, s.TryApply(p, Grant, _ => new byte[] { 12 }));
    }

    [Fact]
    public void RefusedLatchInputsAndSourceIsolationDoNotChangePermanentState()
    {
        var kit = Network();
        var client = kit.Clients[0];
        var s = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "gate" } });
        var c = client.Records(Source);
        foreach (float duration in new[] { -1f, float.NaN, float.PositiveInfinity })
        {
            LatchAnswer? answer = null;
            c.RequestLatch("gate", duration, v => answer = v);
            Steps(kit);
            Assert.Equal(LatchState.Refused, answer!.Value.State);
        }
        Assert.Equal(LatchState.Refused, s.TryLatch("", 1).State);
        Assert.Equal(LatchState.Refused, s.TryLatch("gate", 0).State);
        Assert.Equal(LatchState.Latched, s.TryLatch("gate", 7).State);
        var other = kit.Server.Records(new Source("other", "progress"));
        Assert.Equal(LatchState.Latched, other.TryLatch("gate", 8).State);
        s.Dispose();
        kit.SaveWorld();
        kit.RestartServer();
        Assert.Equal(7, kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "gate" } }).TryLatch("gate", 9).Holder);
    }

    [Fact]
    public void MissingProtectionDisablesWritesAndKeepsTheOnlySavedCopy()
    {
        var kit = Network(0);
        var s = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, Put(s, World, 1));
        kit.SaveWorld();
        kit.RecordProtectionAvailable = false;
        kit.RestartServer();
        s = kit.Server.Records(Source);
        Assert.False(s.Ready);
        Assert.Equal(RecordWrite.Refused, Put(s, World, 9));
        Assert.Equal(0, kit.RecordVehicleOwner(0));
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordVehicleCount);
        kit.RecordProtectionAvailable = true;
        kit.RestartServer();
        Assert.Equal(new byte[] { 1 }, Read(kit.Server.Records(Source), World).Bytes);
    }

    [Fact]
    public void CongestionDelaysTheMirrorAndRebindRevokesQueuedBytes()
    {
        var kit = Network();
        var client = kit.Clients[0];
        var s = kit.Server.Records(Source);
        var mirror = client.Records(Source);
        var received = new List<RecordView>();
        mirror.OwnChanged += received.Add;
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        Put(s, Subject(client), 7);
        Steps(kit);
        Assert.Empty(received);
        kit.Link(kit.Server, client).QueuedBytes = 0;
        Steps(kit);
        Assert.Equal(7, Assert.Single(received).Bytes[0]);
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        Put(s, Subject(client), 8);
        Steps(kit);
        Assert.True(s.Rebind(client.ReportedPlayerId, "new-account"));
        kit.Link(kit.Server, client).QueuedBytes = 0;
        Steps(kit);
        Assert.Single(received);
        Assert.Null(Ask(kit, mirror));
    }

    [Fact]
    public void ARebindSendsTheRecordOnceToTheNewAccountAndNothingToTheOldOne()
    {
        var kit = Network(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var scope = kit.Server.Records(Source);
        var heardA = new List<RecordView>();
        var heardB = new List<RecordView>();
        a.Records(Source).OwnChanged += heardA.Add;
        b.Records(Source).OwnChanged += heardB.Add;
        Put(scope, Subject(a), 6);
        Put(scope, Subject(a), 7);
        Steps(kit);
        Assert.Equal(2, Assert.Single(heardA).Revision);
        b.ReportedPlayerId = a.ReportedPlayerId;
        Assert.True(kit.RunUntilServerHasCharacter(b));
        Steps(kit);
        Assert.Empty(heardB);

        Assert.True(scope.Rebind(a.ReportedPlayerId, b.PlatformUser));
        Steps(kit, 100);
        var view = Assert.Single(heardB);
        Assert.Equal((Subject(a), 2L), (view.Subject, view.Revision));
        Assert.Equal(new byte[] { 7 }, view.Bytes);
        Assert.Single(heardA);
    }

    [Fact]
    public void ARebindKeepsNothingForAnAccountThatJoinsLater()
    {
        var kit = Network(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var scope = kit.Server.Records(Source);
        Put(scope, Subject(a), 7);
        Steps(kit);
        kit.Disconnect(b);
        b.ReportedPlayerId = a.ReportedPlayerId;
        Assert.True(scope.Rebind(a.ReportedPlayerId, b.PlatformUser));
        Steps(kit);

        kit.Connect(b);
        var mirror = b.Records(Source);
        var heard = new List<RecordView>();
        mirror.OwnChanged += heard.Add;
        Assert.True(kit.RunUntilServerHasCharacter(b));
        Steps(kit, 100);
        Assert.Empty(heard);
        var view = Ask(kit, mirror)!.Value;
        Assert.Equal(1, view.Revision);
        Assert.Equal(new byte[] { 7 }, view.Bytes);
        Assert.Empty(heard);
    }

    [Fact]
    public void ConnectionGrantRechecksTheIdentityAfterConsumerCodeAndRejectsAReusedPeerId()
    {
        var kit = new NetKit(1);
        var c = kit.Clients[0];
        var s = kit.Server.Records(Source);
        PeerConnection connection = default;
        kit.Server.Joined += joined => connection = joined;
        Steps(kit);
        var old = connection;
        var player = c.ReportedPlayerId;
        Assert.Equal(RecordWrite.Refused, s.TryApply(connection, Grant, _ =>
        {
            c.ReportedPlayerId++;
            return new byte[] { 4 };
        }));
        Assert.False(s.TryRead(RecordSubject.Character(player), out _));
        kit.Relog(c, c.Peer);
        Steps(kit);
        Assert.Equal(RecordWrite.Refused, s.TryApply(old, Grant, _ => new byte[] { 1 }));
        Assert.Equal(RecordWrite.Applied, s.TryApply(connection, Grant, _ => new byte[] { 2 }));
        Assert.Equal(2, Read(s, Subject(c)).Bytes[0]);
    }

    [Fact]
    public void LatchResponsesSurviveDuplicatesAndLostRepliesTimeoutExactlyOnce()
    {
        var kit = Network();
        var c = kit.Clients[0];
        kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "gate" } });
        var scope = c.Records(Source);
        var answers = new List<LatchAnswer>();
        kit.Link(c, kit.Server).Duplicate = 1;
        kit.Link(kit.Server, c).Duplicate = 1;
        kit.Link(kit.Server, c).Reorder = .08;
        scope.RequestLatch("gate", 0, answers.Add);
        Steps(kit, 20);
        Assert.Equal(LatchState.Latched, Assert.Single(answers).State);
        kit.Link(kit.Server, c).Hold();
        scope.RequestLatch("gate", 0, answers.Add);
        Steps(kit);
        kit.Step(6);
        Assert.Equal(LatchState.NoAnswer, answers[1].State);
        kit.Link(kit.Server, c).Release();
        Steps(kit);
        Assert.Equal(2, answers.Count);
    }

    [Fact]
    public void DisconnectedClaimCannotCommitOnAReplacementConnection()
    {
        var kit = Network(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var server = kit.Server.Records(Source, new RecordOptions { ClientLatchKeys = new[] { "door" } });
        var first = a.Records(Source);
        var second = b.Records(Source);
        LatchAnswer x = default, y = default;
        first.RequestLatch("door", 20, v => x = v);
        Steps(kit);
        Assert.Equal(LatchState.Claimed, x.State);
        kit.Relog(a, a.Peer);
        Steps(kit);
        first.CommitLatch("door", v => x = v);
        Steps(kit);
        Assert.Equal(LatchState.Refused, x.State);
        second.RequestLatch("door", 0, v => y = v);
        Steps(kit);
        Assert.Equal(LatchState.Latched, y.State);
        Assert.Equal(y.Holder, server.TryLatch("door", 123).Holder);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void UnsupportedClientsCannotReadOrLatch(int version)
    {
        var kit = new NetKit(1, options: new NetKitOptions { ClientVersions = new[] { version } });
        var server = kit.Server.Records(Source, new RecordOptions { WorldRecordPublic = true });
        var client = kit.Clients[0].Records(Source);
        Steps(kit);
        Put(server, World, 1);
        Assert.Null(Ask(kit, client, true));
        LatchAnswer answer = default;
        client.RequestLatch("gate", 0, v => answer = v);
        Assert.Equal(LatchState.NoAnswer, answer.State);
        Assert.Equal(LatchState.Latched, server.TryLatch("gate", 1).State);
    }

    [Fact]
    public void ProtectedSetsAndRemovesOnlyAdmitLocalServerChanges()
    {
        var kit = Network();
        var client = kit.Clients[0];
        using var protection = kit.Server.ProtectWorldKeys(Source, "private.");
        Assert.False(client.ChangeWorldKey("PRIVATE.one", true));
        Assert.False(kit.Server.HasWorldKey("private.one"));
        Assert.True(kit.Server.ChangeWorldKey("private.one", true));
        Assert.False(client.ChangeWorldKey("private.one", false));
        Assert.True(kit.Server.HasWorldKey("private.one"));
        Assert.True(kit.Server.ChangeWorldKey("private.one", false));
        Assert.True(client.ChangeWorldKey("public.one", true));
        Assert.True(kit.Server.HasWorldKey("public.one"));
        Assert.True(client.ChangeWorldKey("public.one", false));
        var keys = new ProtectedKeys();
        bool outer = keys.Enter(true);
        bool nested = keys.Enter(false);
        Assert.False(keys.Incoming);
        keys.Restore(nested);
        Assert.True(keys.Incoming);
        keys.Restore(outer);
        Assert.False(keys.Incoming);
    }

    [Fact]
    public void PrivateDestroysRunLocallyWhileOrdinaryNoticesKeepTheirOrder()
    {
        var filter = new VehicleVisibility<int, int>(id => id);
        filter.Ids.UnionWith(new[] { 2, 3 });
        var notices = new List<int> { 1, 2, 7, 3, 5 };
        var local = new List<int>();
        filter.ConsumePrivateDestroys(notices, local.Add);
        Assert.Equal(new[] { 1, 7, 5 }, notices);
        Assert.Equal(new[] { 2, 3 }, local.Order());
    }

    [Fact]
    public void ReplicationFilterOnlyVisitsCandidatesPreservingOrdinaryObjectsAndOrder()
    {
        int reads = 0;
        var filter = new VehicleVisibility<int,int>(x => { reads++; return x; });
        var data = new List<int> { 1, 3, 2, 4 };
        var invalid = new HashSet<int> { 2, 3 };
        var forced = new HashSet<int> { 1, 4 };
        filter.Filter(data, invalid, forced);
        Assert.Equal(0, reads);
        for (int i = 4; i < 10000; i++) filter.Ids.Add(i);
        filter.Ids.Add(2);
        filter.Filter(data, invalid, forced);
        Assert.Equal(new[] { 1, 3 }, data);
        Assert.Equal(3, Assert.Single(invalid));
        Assert.Equal(1, Assert.Single(forced));
        Assert.Equal(4, reads);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) filter.Filter(data, invalid, forced);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(204, reads);
    }

    [Fact]
    public void AGrantAndARemovalInOneServerUpdateLeaveNothingToPush()
    {
        var kit = new NetKit(1);
        Steps(kit);
        using var server = kit.Server.Records(Source);
        using var client = kit.Clients[0].Records(Source);
        var views = new List<RecordView>();
        client.OwnChanged += views.Add;
        var subject = RecordSubject.Character(kit.Clients[0].ReportedPlayerId);
        Assert.Equal(RecordWrite.Applied, server.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 1 }));
        Assert.True(server.Remove(subject));
        Steps(kit, 20);
        Assert.False(server.TryRead(subject, out _));
        Assert.False(Assert.Single(views).Exists);
    }

    [Fact]
    public void RemoveIsRefusedInsideAChangeCallback()
    {
        var kit = new NetKit(1);
        Steps(kit);
        using var server = kit.Server.Records(Source);
        var subject = RecordSubject.Character(kit.Clients[0].ReportedPlayerId);
        Assert.Equal(RecordWrite.Applied, server.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 1 }));
        bool removed = true;
        Assert.Equal(RecordWrite.Applied, server.TryApply(subject, Guid.NewGuid(), _ => { removed = server.Remove(subject); return new byte[] { 2 }; }));
        Assert.False(removed);
        Assert.True(server.TryRead(subject, out var view));
        Assert.Equal(2, view.Revision);
    }

    [Fact]
    public void ARemovalNoticeGoesOnlyToTheBoundAccount()
    {
        var kit = new NetKit(2);
        Steps(kit);
        using var server = kit.Server.Records(Source);
        using var a = kit.Clients[0].Records(Source);
        using var b = kit.Clients[1].Records(Source);
        int toA = 0, toB = 0;
        a.OwnChanged += _ => toA++;
        b.OwnChanged += _ => toB++;
        var subject = RecordSubject.Character(kit.Clients[0].ReportedPlayerId);
        Assert.Equal(RecordWrite.Applied, server.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 1 }));
        Steps(kit, 20);
        Assert.Equal((1, 0), (toA, toB));
        kit.Clients[1].ReportedPlayerId = kit.Clients[0].ReportedPlayerId;
        Assert.True(kit.RunUntilServerHasCharacter(kit.Clients[1]));
        Assert.True(server.Remove(subject));
        Steps(kit, 20);
        Assert.Equal((2, 0), (toA, toB));
    }

    [Fact]
    public void RemovalRetriesAfterTheKeptSendDeadline()
    {
        var kit = Network();
        var client = kit.Clients[0];
        using var server = kit.Server.Records(Source);
        using var scope = client.Records(Source);
        int changes = 0;
        scope.OwnChanged += _ => changes++;
        var subject = Subject(client);
        Assert.Equal(RecordWrite.Applied, Put(server, subject, 1));
        Assert.True(kit.RunUntil(() => changes == 1, 2));
        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;
        Assert.True(server.Remove(subject));
        for (int i = 0; i < 7; i++) kit.Step(1f);
        Assert.Equal(1, changes);
        link.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => changes == 2, 2));
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFirstGrantWhileTheSocketIsClosedBindsNothing(bool byConnection)
    {
        var kit = Network();
        var client = kit.Clients[0];
        using var server = kit.Server.Records(Source);
        var subject = Subject(client);
        string account = client.PlatformUser;
        int calls = 0;
        RecordWrite Write()
        {
            byte[] Change(RecordView _) { calls++; return new byte[] { 5 }; }
            return byConnection ? server.TryApply(kit.Server.Protocol.Connection(client.Peer), Grant, Change)
                : server.TryApply(subject, Grant, Change);
        }

        client.SocketClosed = true;
        client.PlatformUser = "0";
        Assert.True(kit.Server.Protocol.IsCurrent(kit.Server.Protocol.Connection(client.Peer)));
        Assert.Equal(RecordWrite.Refused, Write());
        Assert.Equal(0, calls);
        Assert.Empty(server.Subjects);

        client.PlatformUser = account;
        kit.Relog(client);
        Steps(kit);
        Assert.True(kit.RunUntilServerHasCharacters());
        Assert.Equal(RecordWrite.Applied, Write());
        Assert.Equal(1, calls);
        Assert.True(server.TryRead(kit.Server.Protocol.Connection(client.Peer), Grant, out var view, out bool applied));
        Assert.Equal((5, true), (view.Bytes[0], applied));
    }

    [Fact]
    public void ABoundRecordTakesAGrantBySubjectWhileTheSocketIsClosed()
    {
        var kit = Network();
        var client = kit.Clients[0];
        using var server = kit.Server.Records(Source);
        var subject = Subject(client);
        Assert.Equal(RecordWrite.Applied, Put(server, subject, 1));
        string account = client.PlatformUser;

        client.SocketClosed = true;
        client.PlatformUser = "0";
        Assert.Equal(RecordWrite.Applied, Put(server, subject, 2));
        Assert.Equal(RecordWrite.Refused, server.TryApply(kit.Server.Protocol.Connection(client.Peer), Grant, _ => new byte[] { 3 }));

        client.PlatformUser = account;
        kit.Relog(client);
        Steps(kit);
        Assert.True(kit.RunUntilServerHasCharacters());
        Assert.True(server.TryRead(kit.Server.Protocol.Connection(client.Peer), out var view));
        Assert.Equal(2, view.Bytes[0]);
    }
}

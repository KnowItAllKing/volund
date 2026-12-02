using System.Numerics;
using Volund.Testing;

namespace Volund.Tests;

public class NetWorldTests
{
    // The server's store keeps an unchanged key's array when another key is set, as the game's does.
    [Fact]
    public void SettingOneKeyOnTheServerKeepsTheOtherKeysArrays()
    {
        var kit = new NetKit(1);
        var record = kit.Spawn("body", Vector3.Zero, kit.Server);
        kit.SetData(record, kit.Server, "a", new byte[] { 1 });
        var a = record.Data["a"];
        kit.SetData(record, kit.Server, "b", new byte[] { 2 });
        Assert.Same(a, record.Data["a"]);
        kit.SetData(record, kit.Server, "a", new byte[] { 1 });
        Assert.NotSame(a, record.Data["a"]);
        Assert.Equal(new byte[] { 1 }, record.Data["a"]);
    }

    [Fact]
    public void SweepVisitsServerThenConnectedPeersAndKeepsAnActiveOwner()
    {
        var k = new NetKit(2) { SweepOwnership = true, DedicatedServer = false };
        var a = k.Clients[0]; var b = k.Clients[1];
        k.Server.ReferencePosition = Vector3.Zero;
        var o = k.Spawn("drop", Vector3.Zero, null);
        var ignored = k.Spawn("temporary", Vector3.Zero, null, false);
        k.Step(2);
        Assert.Equal(0, o.Owner);
        k.Step(.001f);
        Assert.Equal(k.Server.Peer, o.Owner);
        k.Server.ReferencePosition = new Vector3(800, 0, 0);
        a.ReferencePosition = new Vector3(65, 0, 0);
        k.Step(2.01f);
        Assert.Equal(a.Peer, o.Owner);
        k.Step(2.01f);
        Assert.Equal(a.Peer, o.Owner);
        k.Disconnect(a);
        k.Step(2.01f);
        Assert.Equal(b.Peer, o.Owner);
        Assert.Equal(0, ignored.Owner);
    }

    [Theory]
    [InlineData(1, true, 64, 64, true)]
    [InlineData(1, true, 64.01f, 0, false)]
    [InlineData(2, true, 96, 96, true)]
    [InlineData(2, false, 85, 85, false)]
    [InlineData(2, false, 79, 79, true)]
    [InlineData(3, false, 96, 95, true)]
    public void ActiveAreaUsesSectorCenterAndSimulationDistance(int near, bool classic, float x, float z, bool expected)
    {
        var k = new NetKit(1) { SweepOwnership = true, NearDistance = near, ClassicDistance = classic };
        var c = k.Clients[0];
        c.ReferencePosition = new Vector3(25, 300, 0);
        var o = k.Spawn("body", new Vector3(x, -900, z), null);
        k.Step(2.01f);
        Assert.Equal(expected ? c.Peer : 0, o.Owner);
    }

    [Fact]
    public void UnloadRebuildAndRestartSeparateRuntimeInstancesFromRecords()
    {
        var k = new NetKit(1); var c = k.Clients[0];
        var p = k.Spawn("body", new Vector3(2, 3, 4), c);
        Assert.True(k.RunUntilServerHas(p));
        var key = p.Key;
        p.Data["v"] = new byte[] { 7 };
        var first = p.Loaded(c);
        k.Load(c, p); Assert.Same(first, p.Loaded(c));
        k.Load(k.Server, p); var other = p.Loaded(k.Server);
        k.Unload(c, p);
        Assert.Null(p.Loaded(c)); Assert.Same(other, p.Loaded(k.Server));
        Assert.Same(p, k.Find(key));
        k.Load(c, p);
        Assert.NotSame(first, p.Loaded(c)); Assert.Equal(first.Generation + 1, p.Loaded(c).Generation);
        var temp = k.Spawn("temp", default, c, false);
        Assert.True(k.RunUntilServerHas(temp));
        k.Load(k.Server, temp); k.Unload(k.Server, temp);
        Assert.Same(temp, k.Find(temp.Key));
        k.Unload(c, temp); Assert.Null(k.Find(temp.Key));
        var oldServer = k.Server.Peer;
        int starts = 0;
        k.ServerStarted += server =>
        {
            starts++;
            Assert.NotEqual(oldServer, server.Peer);
            Assert.Equal(1, p.Key.User);
            Assert.Null(k.Find(key));
            Assert.Same(p, k.Find(p.Key));
            Assert.Null(p.Loaded(server));
            Assert.Equal(0, p.Owner);
        };
        k.RestartServer();
        Assert.Equal(1, starts);
        Assert.Null(k.Find(key)); Assert.NotEqual(key, p.Key);
        Assert.Same(p, k.Find(p.Key)); Assert.Null(p.Loaded(c));
        Assert.Equal(0, p.Owner); Assert.Equal(7, p.Data["v"][0]);
        Assert.Equal("body", p.Prefab); Assert.True(p.Persistent);
        Assert.Equal(new Vector3(2, 3, 4), p.Position);
        var loadedKey = p.Key;
        k.RestartServer();
        Assert.Equal(loadedKey, p.Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvariantsRejectStaleIncarnationAndSameStepDualDrive(bool rebuild)
    {
        var k = new NetKit(2); var a = k.Clients[0]; var b = k.Clients[1];
        var o = k.Spawn("body", default, a); var first = o.Loaded(a);
        Assert.True(k.RunUntilServerHas(o));
        k.Step(.11f);
        a.Drive(first);
        if (rebuild)
        {
            k.Unload(a, o); k.Load(a, o);
            Assert.Throws<InvalidOperationException>(() => a.Drive(first));
        }
        else
        {
            k.Handoff(o, b); k.Load(b, o);
            Assert.Throws<InvalidOperationException>(() => b.Drive(o.Loaded(b)));
        }
    }

    [Fact]
    public void TwoActiveClaimsDriveUntilTheOldOwnerReceivesTheRevision()
    {
        var k = new NetKit(2);
        var a = k.Clients[0]; var b = k.Clients[1];
        var record = k.Spawn("body", default, a);
        Assert.True(k.RunUntilServerHas(record));
        k.Step(.11f);
        var key = new Source("fixture", "drive");
        Assert.True(record.Loaded(a).Motion.Claim(key, (_, _) => Vector3.One, _ => { }).Activate());
        k.Handoff(record, b);
        k.Load(b, record);
        Assert.Equal(a.Peer, record.OwnerSeenBy(a));
        Assert.Equal(b.Peer, record.OwnerSeenBy(b));
        Assert.True(record.Loaded(b).Motion.Claim(key, (_, _) => Vector3.One, _ => { }).Activate());
        Assert.Throws<InvalidOperationException>(() => k.Step());
    }

    [Fact]
    public void LossOnEachHopDelaysOwnerKnowledgeUntilResend()
    {
        var k = new NetKit(2); var a = k.Clients[0]; var b = k.Clients[1];
        var o = k.Spawn("body", default, a);
        Assert.True(k.RunUntilServerHas(o));
        k.Step(.11f);
        k.Link(b, k.Server).Loss = 1;
        k.Handoff(o, b);
        k.Step(1);
        Assert.Equal(a.Peer, o.OwnerSeenBy(k.Server));
        k.Link(b, k.Server).Loss = 0;
        k.Link(k.Server, a).Hold();
        k.Step(1); k.Step(1);
        Assert.Equal(b.Peer, o.OwnerSeenBy(k.Server));
        Assert.Equal(a.Peer, o.OwnerSeenBy(a));
        k.Link(k.Server, a).Release();
        k.Step();
        Assert.Equal(b.Peer, o.OwnerSeenBy(a));
    }

    [Fact]
    public void MonitorDetectsOwnershipRequestEvenIfGuardCaughtIt()
    {
        var k = new NetKit(0); var o = k.Spawn("body", default, k.Server);
        var key = new Source("fixture", "drive");
        k.Server.Requests.Handle(key, r => { k.Server.RequestOwnership(o); return OwnerVerdict.Admit(); });
        k.Server.Requests.Send(key, o.Key, Array.Empty<byte>(), 2, _ => { });
        Assert.Throws<InvalidOperationException>(() => k.Step());
    }
    [Fact]
    public void ADelayedOlderRevisionCannotUndoANewerAssignment()
    {
        var k = new NetKit(3) { OwnerSyncDelay = 0 };
        var a = k.Clients[0]; var b = k.Clients[1]; var c = k.Clients[2];
        var record = k.Spawn("body", default, a);
        Assert.True(k.RunUntilServerHas(record));
        k.Step();
        var upstream = k.Link(b, k.Server);
        upstream.Reorder = 100;
        k.Handoff(record, b); k.Step();
        Assert.Equal(a.Peer, record.OwnerSeenBy(k.Server));
        upstream.Reorder = 0;
        k.Handoff(record, c, b); k.Step(); k.Step();
        Assert.Equal(c.Peer, record.OwnerSeenBy(k.Server));
        k.Step(101);
        foreach (var machine in k.Clients.Append(k.Server)) Assert.Equal(c.Peer, record.OwnerSeenBy(machine));
    }
    [Fact]
    public void RestartClearsOwnerUpdatesAndClockSessionBeforeReusingARecordKey()
    {
        var k = new NetKit(2);
        var a = k.Clients[0]; var b = k.Clients[1];
        var record = k.Spawn("body", Vector3.Zero, a);
        Assert.True(k.RunUntilServerHas(record));
        k.RestartServer();
        var recurringKey = record.Key;
        k.Handoff(record, a, k.Server);
        k.Load(a, record);
        for (int i = 0; i < 12; i++) k.Step();
        k.Link(b, k.Server).Hold();
        k.Handoff(record, b);
        Assert.Equal(a.Peer, record.OwnerSeenBy(a));
        Assert.Equal(a.Peer, record.OwnerSeenBy(k.Server));
        Assert.Equal(b.Peer, record.OwnerSeenBy(b));

        k.JumpWorldTime(100);
        k.JumpWorldTime(-2);
        Assert.True(k.Server.Clock.Now > k.Server.Clock.RawNow);
        long previousServer = k.Server.Peer;
        var answers = new List<OwnerAnswer>();
        k.Server.Requests.Send(new Source("fixture", "restart"), recurringKey, Array.Empty<byte>(), 5, answers.Add);
        k.ServerStarted += server =>
        {
            Assert.NotEqual(previousServer, server.Peer);
            Assert.Null(server.Clock.Now);
            Assert.Same(record, k.Find(recurringKey));
            Assert.Null(record.Loaded(a));
            Assert.Equal(0, record.OwnerSeenBy(server));
        };
        k.RestartServer();
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
        Assert.Equal(k.WorldTime, k.Server.Clock.Now);
        k.Link(b, k.Server).Release();
        k.Step(3); k.Step();
        Assert.All(k.Clients.Append(k.Server), m => Assert.Equal(0, record.OwnerSeenBy(m)));
    }

    [Fact]
    public void NewerPositionAndFieldsRestoreAFormerOwnerAfterAServerHandoff()
    {
        var k = new NetKit(3) { OwnerSyncDelay = 0 };
        var old = k.Clients[0]; var next = k.Clients[1]; var observer = k.Clients[2];
        var o = k.Spawn("body", default, old);
        Assert.True(k.RunUntilServerHas(o));
        k.Step();
        k.Link(k.Server, old).Hold();
        k.Handoff(o, next, k.Server);
        k.Step();
        Assert.Equal(next.Peer, o.OwnerSeenBy(observer));
        var bytes = new byte[] { 9 };
        k.SetData(o, old, "phase", bytes);
        bytes[0] = 2;
        k.SetPosition(o, old, Vector3.One);
        k.Step(); k.Step();
        foreach (var machine in k.Clients.Append(k.Server))
        {
            Assert.Equal(old.Peer, o.OwnerSeenBy(machine));
            Assert.Equal(Vector3.One, o.PositionSeenBy(machine));
            Assert.Equal(new byte[] { 9 }, o.DataSeenBy(machine, "phase"));
        }
        k.Link(k.Server, old).Release(); k.Step();
        Assert.Equal(old.Peer, o.OwnerSeenBy(old));
        Assert.Equal(Vector3.One, o.Position);
        Assert.Equal(new byte[] { 9 }, o.Data["phase"]);
        k.RestartServer();
        Assert.Equal(new byte[] { 9 }, o.DataSeenBy(k.Server, "phase"));
    }

    [Fact]
    public void NewerOwnerWithOlderDataPreservesTheLocalPositionAndFields()
    {
        var k = new NetKit(2) { OwnerSyncDelay = 0 };
        var a = k.Clients[0]; var b = k.Clients[1];
        var o = k.Spawn("body", default, a);
        Assert.True(k.RunUntilServerHas(o));
        k.Step();
        k.Link(a, k.Server).Hold();
        k.SetPosition(o, a, Vector3.UnitX);
        k.SetData(o, a, "value", new byte[] { 3 });
        k.Handoff(o, b, k.Server); k.Step();
        Assert.Equal(b.Peer, o.OwnerSeenBy(a));
        Assert.Equal(Vector3.UnitX, o.PositionSeenBy(a));
        Assert.Equal(new byte[] { 3 }, o.DataSeenBy(a, "value"));
        Assert.Throws<InvalidOperationException>(() => k.SetPosition(o, a, default));
    }

    [Fact]
    public void LeavingInterestKeepsTheFormerOwnerStaleUntilReentry()
    {
        var k = new NetKit(2);
        var a = k.Clients[0]; var b = k.Clients[1];
        var far = new Vector3(1024, 0, 0);
        b.ReferencePosition = far;
        var o = k.Spawn("body", default, a);
        Assert.True(k.RunUntilServerHas(o));
        k.Step(.2f);
        Assert.Null(o.PositionSeenBy(b));
        Assert.Throws<InvalidOperationException>(() => k.Handoff(o, b));
        b.ReferencePosition = default;
        Assert.True(k.RunUntil(() => o.OwnerSeenBy(b) == a.Peer, 1));
        a.ReferencePosition = far;
        k.Unload(a, o);
        k.Handoff(o, b); k.Load(b, o);
        k.Step(.2f); k.Step(.2f);
        Assert.Equal(b.Peer, o.OwnerSeenBy(k.Server));
        Assert.Equal(a.Peer, o.OwnerSeenBy(a));
        var answers = new List<OwnerAnswer>();
        a.Requests.Send(new Source("fixture", "interest"), o.Key, Array.Empty<byte>(), 2, answers.Add);
        Assert.True(k.RunUntil(() => answers.Count == 1, 1));
        Assert.Equal(OwnerAnswerKind.OwnerChanged, answers[0].Kind);
        Assert.Equal(a.Peer, answers[0].OwnerSeen);
        Assert.Equal(a.Protocol.Connection(a.Peer), answers[0].Connection);
        Assert.Equal(0, b.GuardedOwnerCalls);
        a.ReferencePosition = default;
        Assert.True(k.RunUntil(() => o.OwnerSeenBy(a) == b.Peer, 1));
    }

    [Fact]
    public void NearDistanceAndShapeBelongToEachReceiverAndDistantRecordsWaitForNearTraffic()
    {
        var k = new NetKit(2) { OwnerSyncDelay = 0 };
        var a = k.Clients[0]; var b = k.Clients[1];
        a.SyncNearDistance = b.SyncNearDistance = 2;
        b.SyncClassicDistance = false;
        var edge = k.Spawn("edge", new Vector3(128, 0, 128), null);
        var far = k.Spawn("far", new Vector3(256, 0, 0), null); far.Distant = true;
        var ordinary = k.Spawn("ordinary", far.Position, null);
        for (int i = 0; i < 10; i++) k.Spawn("near", default, null);
        k.Step();
        Assert.Equal(edge.Position, edge.PositionSeenBy(a));
        Assert.Null(edge.PositionSeenBy(b));
        Assert.Null(far.PositionSeenBy(a));
        k.Step();
        Assert.Equal(far.Position, far.PositionSeenBy(a));
        Assert.Null(ordinary.PositionSeenBy(a));
        b.SyncNearDistance = 3;
        k.Step();
        Assert.Equal(edge.Position, edge.PositionSeenBy(b));
    }

    [Fact]
    public void ReconnectQueuesOnlyInRangeRecordsAndBusyLinksRetryAtTheGameThreshold()
    {
        var k = new NetKit(2);
        var a = k.Clients[0]; var b = k.Clients[1];
        var link = k.Link(k.Server, b);
        link.QueuedBytes = 8193;
        var o = k.Spawn("body", default, a);
        Assert.True(k.RunUntilServerHas(o));
        var far = k.Spawn("far", new Vector3(512, 0, 0), a);
        Assert.True(k.RunUntilServerHas(far));
        k.Step(.11f);
        Assert.Null(o.PositionSeenBy(b));
        link.QueuedBytes = 8192; k.Step(.06f);
        Assert.Equal(a.Peer, o.OwnerSeenBy(b));
        k.Disconnect(b);
        Assert.Null(o.PositionSeenBy(b));
        k.Handoff(o, null, k.Server);
        k.Connect(b);
        Assert.Null(o.PositionSeenBy(b));
        k.Step(.11f);
        Assert.Equal(o.Position, o.PositionSeenBy(b));
        Assert.Equal(0, o.OwnerSeenBy(b));
        Assert.Null(far.PositionSeenBy(b));
    }

    [Fact]
    public void DedicatedReferencePositionIsRepinnedOnEveryStep()
    {
        var k = new NetKit(1) { SweepOwnership = true };
        k.Server.ReferencePosition = default;
        var o = k.Spawn("body", default, null);
        k.Step(2.01f);
        Assert.Equal(k.Clients[0].Peer, o.OwnerSeenBy(k.Server));
        Assert.Equal(new Vector3(1000000, 0, 1000000), k.Server.ReferencePosition);
    }

    [Fact]
    public void OmittedByteFieldsPersistUntilTheObserverErasesItsOwnCopy()
    {
        var k = new NetKit(2) { OwnerSyncDelay = 0 };
        var owner = k.Clients[0]; var observer = k.Clients[1];
        var o = k.Spawn("body", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        k.SetData(o, owner, "note", new byte[] { 4 });
        k.Step(); k.Step();
        Assert.Equal(new byte[] { 4 }, o.DataSeenBy(observer, "note"));
        var read = o.DataSeenBy(observer, "note"); read[0] = 0;
        Assert.True(k.RemoveData(o, owner, "note"));
        k.SetPosition(o, owner, Vector3.One);
        k.Step(); k.Step();
        Assert.Null(o.DataSeenBy(owner, "note"));
        Assert.Equal(Vector3.One, o.PositionSeenBy(observer));
        Assert.Equal(new byte[] { 4 }, o.DataSeenBy(observer, "note"));
        Assert.True(k.RemoveData(o, observer, "note"));
        Assert.False(k.RemoveData(o, observer, "note"));
        Assert.Null(o.DataSeenBy(observer, "note"));
        Assert.Equal(new byte[] { 4 }, o.DataSeenBy(k.Server, "note"));
        Assert.True(k.RemoveData(o, k.Server, "note"));
        Assert.False(o.Data.ContainsKey("note"));
    }

    [Fact]
    public void FormerOwnersActiveMotionPublishesPositionAfterTheServerSweep()
    {
        var k = new NetKit(2) { OwnerSyncDelay = 0, SweepOwnership = true };
        var old = k.Clients[0]; var next = k.Clients[1];
        var record = k.Spawn("body", default, old);
        Assert.True(k.RunUntilServerHas(record));
        k.Step();
        old.ReferencePosition = new Vector3(1024, 0, 0);
        var motion = record.Loaded(old).Motion;
        Assert.True(motion.Claim(new Source("fixture", "move"), (_, _) => Vector3.UnitX, _ => { }).Activate());
        k.Step(2.01f);
        Assert.Equal(next.Peer, record.OwnerSeenBy(k.Server));
        Assert.Equal(old.Peer, record.OwnerSeenBy(old));
        Assert.True(motion.Writes > 0);
        k.Step(); k.Step();
        Assert.Equal(old.Peer, record.OwnerSeenBy(k.Server));
        Assert.Equal(old.Peer, record.OwnerSeenBy(next));
        Assert.True(record.Position.X > 0);
    }
}

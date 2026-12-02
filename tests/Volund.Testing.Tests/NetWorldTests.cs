using System.Numerics;
using Volund.Testing;

namespace Volund.Tests;

public class NetWorldTests
{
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
}

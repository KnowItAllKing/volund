using System.Numerics;
using Volund.Testing;

namespace Volund.Tests;

public class OwnerEffectTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ClaimEndsOnLossWithoutRunningOnSuccessor(bool unload, bool local)
    {
        var k = new NetKit(2);
        for (int i = 0; i < 6; i++) k.Step();
        var owner = k.Clients[0];
        var caller = local ? owner : k.Clients[1];
        var o = k.Spawn("creature", default, owner);
        Assert.True(k.RunUntilServerHas(o));
        k.Step(.11f);
        var key = new Source("test.fixture", "hold");
        OwnerRequest received = null;
        owner.Requests.Handle(key, r => { received = r; return OwnerVerdict.Admit(); });
        var finals = new List<OwnerAnswer>(); var ends = new List<OwnerAnswer>();
        var t = caller.Requests.Send(key, o.Key, Array.Empty<byte>(), 4, finals.Add, ends.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 3));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(finals).Kind);
        var body = (KitInstance)received.Body;
        var lease = body.Motion.Claim(key, (_, _) => Vector3.One, reason => owner.Requests.NotifyEnded(received, reason.ToString()));
        Assert.True(lease.Activate());
        k.Step();
        int writes = body.Motion.Writes;
        Assert.True(writes > 0);
        if (unload) { k.Unload(owner, o); k.Load(owner, o); }
        else { k.Handoff(o, k.Clients[1]); k.Load(k.Clients[1], o); }
        Assert.True(k.RunUntil(() => ends.Count > 0, 2));
        if (!unload) Assert.True(body.Motion.Writes >= writes);
        writes = body.Motion.Writes;
        Assert.Equal(t.Id, Assert.Single(ends).RequestId);
        Assert.Equal("OwnershipLost", ends[0].Reason);
        Assert.Equal(OwnerAnswerKind.Ended, ends[0].Kind);
        owner.Requests.NotifyEnded(received, "duplicate");
        k.Step(); k.Step();
        Assert.Single(finals); Assert.Single(ends);
        Assert.Equal(writes, body.Motion.Writes);
        Assert.Equal(0, o.Loaded(unload ? owner : k.Clients[1]).Motion.Writes);
    }
}

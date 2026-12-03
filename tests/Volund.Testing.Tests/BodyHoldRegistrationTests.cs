using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Testing;

namespace Volund.Tests;

// BodyHold registration refusal parameter naming and dormant/sweep body lease verification.
public class BodyHoldRegistrationTests
{
    private static readonly Source Source = new("example.holds", "reg");

    private sealed class SimpleRules : BodyHoldRules
    {
        public override string ServerAdmit(HoldRequest r) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Ready(new byte[1]);
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => Vector3.Zero;
    }

    [Fact]
    public void DuplicateLiveBodyHoldScopeRefusalNamesTheScopeParameter()
    {
        var kit = new NetKit(0);
        using var first = kit.Server.Holds.Register(Source, new SimpleRules());
        var error = Assert.Throws<ArgumentException>(() => kit.Server.Holds.Register(Source, new SimpleRules()));
        Assert.Equal("scope", error.ParamName);
        Assert.Contains("is already registered on this machine", error.Message);
    }

    [Fact]
    public void DormantLeaseEndsOnStepOrCheckWhenAuthorityIsLost()
    {
        var first = new BodyKit();
        MotionEnd? endedOnTick = null;
        var dormant = first.Claim(new Source("example.body", "dormant"), (f, dt) => Vector3.Zero, r => endedOnTick = r);
        Assert.NotNull(dormant);
        Assert.True(dormant.IsActive);
        first.Owned = false;
        Assert.True(first.Tick(.02f));
        Assert.False(dormant.IsActive);
        Assert.Equal(MotionEnd.OwnershipLost, endedOnTick);

        var second = new BodyKit();
        MotionEnd? endedOnCheck = null;
        var checkedLease = second.Claim(new Source("example.body", "checked"), (f, dt) => Vector3.Zero, r => endedOnCheck = r);
        Assert.NotNull(checkedLease);
        second.Owned = false;
        second.Subject.Check();
        Assert.False(checkedLease.IsActive);
        Assert.Equal(MotionEnd.OwnershipLost, endedOnCheck);
    }
}

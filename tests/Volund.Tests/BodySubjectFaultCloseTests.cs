using System.Numerics;
using Volund.Bodies;
using Volund.Control;

namespace Volund.Tests;

// BodySubject.Close reports Faulted on service faults while preserving WorldLeft on normal shutdown.
public class BodySubjectFaultCloseTests
{
    private sealed class StubAdapter : IBodyAdapter
    {
        public MotionEnd? Authority => null;
        public BodyFrame Measure() => default;
        public void Write(Vector3 velocity) { }
        public void End(bool successor) { }
    }

    [Fact]
    public void CloseWithFaultedReasonEndsActiveLeaseAsFaultedWhileDefaultEndsAsWorldLeft()
    {
        var guard = new CallbackGuard(_ => { });
        MotionEnd? faultedReason = null;
        var faulting = new BodySubject(new StubAdapter(), guard, _ => { });
        var leaseA = faulting.Claim(new Source("example.body", "fault"), (_, _) => Vector3.Zero, r => faultedReason = r);
        Assert.NotNull(leaseA);
        faulting.Close(MotionEnd.Faulted);
        Assert.False(leaseA.IsActive);
        Assert.Equal(MotionEnd.Faulted, faultedReason);

        MotionEnd? shutdownReason = null;
        var closing = new BodySubject(new StubAdapter(), guard, _ => { });
        var leaseB = closing.Claim(new Source("example.body", "close"), (_, _) => Vector3.Zero, r => shutdownReason = r);
        Assert.NotNull(leaseB);
        closing.Close();
        Assert.False(leaseB.IsActive);
        Assert.Equal(MotionEnd.WorldLeft, shutdownReason);
    }
}

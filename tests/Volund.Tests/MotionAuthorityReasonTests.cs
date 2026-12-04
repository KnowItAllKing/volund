using Volund;
using Volund.Control;

namespace Volund.Tests;

// MotionArbiter forwards Authority's end reason on Verify and post-payment invalid admission, with Closed taking precedence.
public class MotionAuthorityReasonTests
{
    private static readonly object Subject = new();
    private static Source S(string name) => new("example.motion", name);

    [Theory]
    [InlineData(MotionEnd.Faulted)]
    [InlineData(MotionEnd.OwnershipLost)]
    [InlineData(MotionEnd.Blocked)]
    [InlineData(MotionEnd.WorldLeft)]
    public void VerifyForwardsExactAuthorityReason(MotionEnd reason)
    {
        MotionEnd? current = null;
        MotionEnd? observed = null;
        var arbiter = new MotionArbiter(null, null) { Authority = _ => current };
        Assert.Equal(Admission.Admitted, arbiter.TryStart(Subject, S("a"), r => observed = r, null, out var lease));
        Assert.True(arbiter.Verify(lease));
        current = reason;
        Assert.False(arbiter.Verify(lease));
        Assert.Equal(reason, observed);
        Assert.Equal(reason, lease.EndReason);
    }

    [Fact]
    public void VerifyReportsFaultedWhenClosedEvenIfAuthorityReturnsOwnershipLost()
    {
        MotionEnd? observed = null;
        var arbiter = new MotionArbiter(null, null) { Authority = _ => MotionEnd.OwnershipLost };
        // Admit while Authority returns null, then flip both Closed and Authority.
        bool allow = true;
        arbiter.Authority = _ => allow ? null : MotionEnd.OwnershipLost;
        Assert.Equal(Admission.Admitted, arbiter.TryStart(Subject, S("a"), r => observed = r, null, out var lease));
        allow = false;
        arbiter.Close();
        Assert.False(arbiter.Verify(lease));
        Assert.Equal(MotionEnd.Faulted, observed);
        Assert.Equal("Volund is unloading", lease.EndDetail);
    }

    [Theory]
    [InlineData(MotionEnd.Faulted)]
    [InlineData(MotionEnd.OwnershipLost)]
    [InlineData(MotionEnd.Blocked)]
    public void PostPaymentInvalidAdmissionForwardsExactAuthorityReason(MotionEnd reason)
    {
        MotionEnd? current = null;
        MotionEnd? observed = null;
        var arbiter = new MotionArbiter(null, null) { Authority = _ => current };
        var admission = arbiter.TryStart(Subject, S("a"), r => observed = r, () =>
        {
            current = reason;
            return true;
        }, out var lease);
        Assert.Equal(Admission.Admitted, admission);
        Assert.False(lease.IsActive);
        Assert.Equal(reason, observed);
        Assert.Equal(reason, lease.EndReason);
    }
}

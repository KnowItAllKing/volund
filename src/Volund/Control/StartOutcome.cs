using Volund.Contracts;

namespace Volund.Control;

internal static class StartOutcome
{
    internal static Refusal Reason(this Admission decision, MotionEnd? authority) => decision switch
    {
        Admission.Vetoed => Refusal.ClaimGate,
        Admission.Blocked => Refusal.Blocked,
        Admission.Closed => Refusal.Shutdown,
        Admission.Duplicate => Refusal.Duplicate,
        Admission.Outranked => Refusal.Outranked,
        Admission.PaymentRefused => Refusal.PaymentRefused,
        Admission.Busy => Refusal.Busy,
        Admission.Invalid when authority == MotionEnd.OwnershipLost || authority == MotionEnd.WorldLeft => Refusal.NotOwner,
        Admission.Invalid when authority == MotionEnd.Blocked => Refusal.Blocked,
        Admission.Invalid => Refusal.InvalidClaim,
        _ => throw new System.ArgumentOutOfRangeException(nameof(decision)),
    };
}

using System;

namespace Volund
{
    /// <summary>How a Volund heal interprets changes to the ordinary healing argument.</summary>
    public enum HealScaling
    {
        /// <summary>Use the amount left by other mods.</summary>
        Respect,
        /// <summary>Restore the requested amount inside the native owner heal.</summary>
        Exact,
        /// <summary>Restore the request after high-priority bonuses and honour subsequent diversions up to that request.</summary>
        AllowDiversion
    }
}

namespace Volund.Control
{
    internal static class HealAdmission
    {
        internal static float BeforeDiversion(HealScaling mode, float request, float scaled) =>
            mode == HealScaling.AllowDiversion ? request : scaled;

        internal static float Amount(HealScaling mode, float request, float remaining) =>
            mode == HealScaling.Exact ? request : mode == HealScaling.AllowDiversion ? Math.Min(request, remaining) : remaining;

        internal static float Admit(float before, float max, float amount, ConsumerFunc<float,Source,bool> payment,
            Source cause, CallbackGuard guard, Func<object,bool> valid, object subject, Action<string> warn, Action<float> remember = null)
        {
            float admitted = Decide(before, max, amount, payment, cause, guard, valid, subject, warn);
            if (admitted > 0) remember?.Invoke(before);
            return admitted;
        }

        private static float Decide(float before, float max, float amount, ConsumerFunc<float,Source,bool> payment,
            Source cause, CallbackGuard guard, Func<object,bool> valid, object subject, Action<string> warn)
        {
            float restored = Math.Min(max, before + amount) - before;
            if (!(restored > 0) || float.IsInfinity(restored)) return 0;
            if (payment == null) return restored;
            if (!payment.Call(guard, restored, cause, valid, subject, out bool paid, out string error))
                return paid && guard.ShutdownPending && valid(subject) ? restored : 0;
            if (error != null) warn(cause + ": " + error);
            return paid ? restored : 0;
        }
    }
}

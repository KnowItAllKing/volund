using System;
using Volund.Control;

namespace Volund
{
    internal static class HealthBoundary
    {
        internal static void Fault(string what, Exception e)
        {
            if (ServiceStates.UsableWithoutTestOutages(ServiceNames.Health)) ServiceStates.Fault(ServiceNames.Health, what, e);
        }

        internal static bool Submit<TVictim, THit>(DamageDeliveries<TVictim, THit> deliveries, TVictim victim, THit hit,
            string place, Action call) where TVictim : class where THit : class
        {
            if (GameCalls.Try(ServiceNames.Health, place, call)) return true;
            deliveries.DropFailed(victim, hit);
            return false;
        }

        internal static bool BeforeResistance(Func<bool> apply) =>
            ServiceGate.Run(ServiceNames.Health, "before resistance", apply, true);

        internal static bool ContinueRouted<TVictim, THit>(DamageDeliveries<TVictim, THit> deliveries, TVictim victim, THit hit,
            Func<TVictim, bool> owned) where TVictim : class where THit : class
        {
            try { if (Api.IsUsable(ServiceNames.Health) && !owned(victim)) return false; }
            catch (Exception e) { Fault("returning to routed damage", e); }
            try { deliveries.StatusDamageReached(victim, hit); }
            catch (Exception e) { Fault("marking status damage as applied", e); }
            return true;
        }

        internal static float Final(float incoming, Func<float> apply) =>
            ServiceGate.Run(ServiceNames.Health, "final damage", apply, incoming);

        internal static float AdmitHeal(float scaled, Func<float> apply) =>
            ServiceGate.Run(ServiceNames.Health, "admitting heal payment", apply, scaled);
    }
}

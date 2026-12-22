using System;

namespace Volund
{
    internal static class HealthBoundary
    {
        internal static void Fault(string what, Exception e)
        {
            if (ServiceStates.UsableWithoutTestOutages(ServiceNames.Health)) ServiceStates.Fault(ServiceNames.Health, what, e);
        }

        internal static bool BeforeResistance(Func<bool> apply) =>
            ServiceGate.Run(ServiceNames.Health, "before resistance", apply, true);

        internal static float Final(float incoming, Func<float> apply) =>
            ServiceGate.Run(ServiceNames.Health, "final damage", apply, incoming);

        internal static float AdmitHeal(float scaled, Func<float> apply) =>
            ServiceGate.Run(ServiceNames.Health, "admitting heal payment", apply, scaled);
    }
}

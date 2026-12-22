using System;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Volund.Control;

namespace Volund
{
    internal static class GameCalls
    {
        internal static bool Try(string place, Action call)
        {
            try
            {
                call();
                return true;
            }
            catch (Exception e)
            {
                Forgive(place, e);
                return false;
            }
        }

        internal static void Forgive(string place, Exception e)
        {
            for (var inner = e; inner != null; inner = inner.InnerException)
                if (inner is DependencyUnavailableException missing) ExceptionDispatchInfo.Capture(missing).Throw();
            while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            ServiceStates.WarnSafely($"Volund: {place} threw {CallbackGuard.Describe(e)}. Only that call failed; the service stays on.");
        }
    }
}

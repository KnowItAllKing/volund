using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Volund.Control;

namespace Volund
{
    internal static class GameCalls
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        internal static RepeatedWarnings Warnings = new RepeatedWarnings(ServiceStates.WarnSafely, () => Clock.Elapsed.TotalSeconds);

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
            Warnings.Add(place, CallbackGuard.Describe(e));
        }
    }
}

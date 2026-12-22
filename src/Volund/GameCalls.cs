using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Volund.Control;

namespace Volund
{
    internal static class GameCalls
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        internal static RepeatedWarnings Warnings = new RepeatedWarnings(ServiceStates.WarnSafely, () => Clock.Elapsed.TotalSeconds);

        internal static bool Try(string service, string place, Action call)
        {
            try
            {
                call();
                return true;
            }
            catch (Exception e)
            {
                Forgive(service, place, e);
                return false;
            }
        }

        /// <summary>Log what another mod or the game threw. A missing entry that <paramref name="service"/> itself declares is
        /// thrown on, so that its gate turns it off.</summary>
        internal static void Forgive(string service, string place, Exception e)
        {
            for (var inner = e; inner != null; inner = inner.InnerException)
                if (inner is DependencyUnavailableException { Entry: { } entry } missing && entry.Needs.Any(n => n.Service.Id == service))
                    ExceptionDispatchInfo.Capture(missing).Throw();
            while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            Warnings.Add(place, CallbackGuard.Describe(e));
        }
    }
}

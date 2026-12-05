using System;
using Volund.Registry;

namespace Volund
{
    internal sealed class DependencyUnavailableException : Exception
    {
        internal DependencyUnavailableException(Dependency entry, string reason)
            : base($"Game dependency '{entry?.Id}' ({entry?.Target}) is unavailable: {reason} Declared at {entry?.DeclaredAt}.")
        {
            Entry = entry;
        }

        internal Dependency Entry { get; }
    }

    internal static class ServiceGate
    {
        internal static bool TryRun(string service, string what, Action action)
        {
            if (!Api.IsUsable(service)) return false;
            try
            {
                action();
                return true;
            }
            catch (Exception e)
            {
                ServiceStates.Fault(service, what, e);
                return false;
            }
        }

        internal delegate void GameHook<T>(T value);
        internal static void TryRun<T>(string service, string what, GameHook<T> action, T value)
        {
            if (!Api.IsUsable(service)) return;
            try { action(value); }
            catch (Exception error) { ServiceStates.Fault(service, what, error); }
        }

        internal static Action<string, Exception> Degrader(string service, string part) =>
            (what, e) => ServiceStates.Degrade(service, part, what, e);

        internal static T Run<T>(string service, string what, Func<T> func, T fallback)
        {
            if (!Api.IsUsable(service)) return fallback;
            try
            {
                return func();
            }
            catch (Exception e)
            {
                ServiceStates.Fault(service, what, e);
                return fallback;
            }
        }

        internal static T Call<T>(string service, string what, Func<T> func)
        {
            Api.Require(service);
            try
            {
                return func();
            }
            catch (Exception e)
            {
                ServiceStates.Fault(service, what, e);
                throw new ServiceUnavailableException(Api.GetStatus(service));
            }
        }
    }
}

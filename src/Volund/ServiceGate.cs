using System;
using Volund.Registry;

namespace Volund
{
    /// <summary>
    /// Thrown inside Volund when code reaches for a game dependency that did not check out (or whose binding type
    /// does not match its declaration). Never escapes Volund: <see cref="ServiceGate"/> turns it into a disabled
    /// service, and public operations turn that into <see cref="ServiceUnavailableException"/> or a false result.
    /// </summary>
    internal sealed class DependencyUnavailableException : Exception
    {
        internal DependencyUnavailableException(Dependency entry, string reason)
            : base($"Game dependency '{entry?.Id}' ({entry?.Target}) is unavailable: {reason} Declared at {entry?.DeclaredAt}.")
        {
            Entry = entry;
        }

        internal Dependency Entry { get; }
    }

    /// <summary>
    /// The boundary every service operation and every hook body runs behind. A usable service runs the operation;
    /// an exception from it disables that service for the session (logged once, <see cref="Api.StatusChanged"/>
    /// raised) and the caller gets the documented failure instead. Other services and the game carry on.
    /// </summary>
    internal static class ServiceGate
    {
        /// <summary>Runs <paramref name="action"/> if the service is usable. False when skipped or faulted.</summary>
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

        // Receive hooks run for every network object. Pass the object without allocating a closure.
        internal delegate void GameHook<T>(T value);
        internal static void TryRun<T>(string service, string what, GameHook<T> action, T value)
        {
            if (!Api.IsUsable(service)) return;
            try { action(value); }
            catch (Exception error) { ServiceStates.Fault(service, what, error); }
        }

        /// <summary>A fault reporter that switches off one part of a service and leaves the rest usable
        /// (<see cref="ServiceStates.Degrade"/>), for a hook body that turns itself off on its first fault.</summary>
        internal static Action<string, Exception> Degrader(string service, string part) =>
            (what, e) => ServiceStates.Degrade(service, part, what, e);

        /// <summary>
        /// Runs <paramref name="func"/> if the service is usable and returns its result; otherwise, or when it throws
        /// (which disables the service), returns <paramref name="fallback"/>. Use in hook bodies, where the fallback
        /// is "let the game do what it would have done".
        /// </summary>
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

        /// <summary>
        /// For public operations without a Try form: throws <see cref="ServiceUnavailableException"/> when the service
        /// is not usable or faults during the call; otherwise returns the result.
        /// </summary>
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

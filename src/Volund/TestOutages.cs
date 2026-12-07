using System;
using System.Linq;
using System.Threading;

namespace Volund
{
    /// <summary>
    /// For test runs only: put one Volund service into an outage in a running game, so a mod's tests can see what it does
    /// while the service is out. Usable only when the game was started with the command-line argument
    /// <c>--volund-test-outages</c>, read once at plugin start. Otherwise <see cref="Enabled"/> is false, and
    /// <see cref="Inject"/> and <see cref="Deliver"/> throw <see cref="InvalidOperationException"/> and change nothing.
    /// They also throw in a process running in batch mode, inside a Volund callback and off the game thread. A dedicated
    /// server is refused only when it runs in batch mode.
    /// Never call it from a shipped mod: with the argument set, any mod can take any service down for every mod in the
    /// process, name any source as the owner, and raise every pending status notification with <see cref="Deliver"/>.
    /// </summary>
    public static class TestOutages
    {
        /// <summary>The command-line argument that enables this hook for the whole process.</summary>
        public const string Argument = "--volund-test-outages";

        private static bool s_enabled, s_headless;

        internal static Action Ended;
        private static int s_thread = -1;

        /// <summary>True when the process was started with <see cref="Argument"/> and is not running in batch mode.</summary>
        public static bool Enabled => s_enabled && !s_headless;

        internal static void Start(string[] arguments, bool headless)
        {
            s_enabled = arguments != null && arguments.Contains(Argument, StringComparer.Ordinal);
            s_headless = headless;
            s_thread = Thread.CurrentThread.ManagedThreadId;
        }

        private static void Check()
        {
            if (!s_enabled) throw new InvalidOperationException($"Test outages need the command-line argument {Argument}.");
            if (s_headless) throw new InvalidOperationException("Test outages are refused on a dedicated server or headless process.");
            if (Thread.CurrentThread.ManagedThreadId != s_thread) throw new InvalidOperationException("Test outages are game-thread only.");
            if (Control.Callbacks.Guard.InCallback) throw new InvalidOperationException("Test outages are refused inside a Volund callback.");
        }

        /// <summary>
        /// On behalf of <paramref name="owner"/>, fault <paramref name="service"/> as a genuine fault would: it stops being usable, with a failure naming this
        /// injection and <paramref name="reason"/>; the services that build on it follow; <see cref="Api.StatusChanged"/>
        /// subscribers hear it at the next Volund update, or at <see cref="Deliver"/>. Dispose the returned handle to undo
        /// it. Check results and genuine faults remain in effect. A second outage for the same service throws
        /// <see cref="InvalidOperationException"/> while the first is active.
        /// <paramref name="owner"/> must be valid, <paramref name="service"/> one of <see cref="Api.Services"/>, and
        /// <paramref name="reason"/> not blank (<see cref="ArgumentException"/>). Dispose the handle on the game thread outside
        /// Volund callbacks; elsewhere it throws and the outage stays. Ending it updates <see cref="Api.GetStatus"/> at once,
        /// and subscribers hear it at the next Volund update or at <see cref="Deliver"/>.
        /// </summary>
        public static IDisposable Inject(Source owner, string service, string reason)
        {
            Check();
            if (!owner.IsValid) throw new ArgumentException("A test outage needs a valid source.", nameof(owner));
            if (!Registry.ServiceCatalog.All.Any(s => s.Id == service))
                throw new ArgumentException($"'{service}' is not a Volund service.", nameof(service));
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Give the outage a reason.", nameof(reason));
            string label = $"{reason}, by {owner.PluginGuid}";
            return new Outage(service, ServiceStates.Inject(service, label));
        }

        /// <summary>Raise the status notifications still waiting for the next Volund update, now, on the game thread.</summary>
        public static void Deliver()
        {
            Check();
            ServiceStates.Deliver();
        }

        private sealed class Outage : IDisposable
        {
            private readonly string service;
            private readonly DependencyFailure outage;
            private bool done;
            internal Outage(string service, DependencyFailure outage)
            { this.service = service; this.outage = outage; }

            public void Dispose()
            {
                if (done) return;
                Check();
                done = true;
                ServiceStates.RestoreInjected(service, outage);
                Ended?.Invoke();
            }
        }
    }
}

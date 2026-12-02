using System;
using System.Linq;
using System.Threading;

namespace Volund
{
    /// <summary>
    /// For test runs only: put one Volund service into an outage in a running game, so a mod's tests can see what it does
    /// while the service is out. Usable only when the game was started with the command-line argument
    /// <c>--volund-test-outages</c>, read once at plugin start; otherwise every call throws and changes nothing. Refused on
    /// a dedicated server or headless process, inside a Volund callback and off the game thread.
    /// </summary>
    public static class TestOutages
    {
        /// <summary>The command-line argument that enables this hook for the whole process.</summary>
        public const string Argument = "--volund-test-outages";

        private static bool s_enabled, s_headless;
        private static int s_thread = -1;

        /// <summary>True when the process was started with <see cref="Argument"/> and is not headless.</summary>
        public static bool Enabled => s_enabled && !s_headless;

        // Once, at plugin start, on the game thread.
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
        /// it: the earlier status returns only if the service still carries this injection's status. A genuine fault in
        /// the meantime stays.
        /// </summary>
        public static IDisposable Inject(Source owner, string service, string reason)
        {
            Check();
            if (!owner.IsValid) throw new ArgumentException("A test outage needs a valid source.", nameof(owner));
            if (!Registry.ServiceCatalog.All.Any(s => s.Id == service))
                throw new ArgumentException($"'{service}' is not a Volund service.", nameof(service));
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Give the outage a reason.", nameof(reason));
            string label = $"{reason}, by {owner.PluginGuid}";
            var (injected, before) = ServiceStates.Inject(service, label);
            return new Outage(service, label, injected, before);
        }

        /// <summary>Raise the status notifications still waiting for the next Volund update, now, on the game thread.</summary>
        public static void Deliver()
        {
            Check();
            ServiceStates.Deliver();
        }

        private sealed class Outage : IDisposable
        {
            private readonly string service, reason;
            private readonly ServiceStatus injected, before;
            private bool done;
            internal Outage(string service, string reason, ServiceStatus injected, ServiceStatus before)
            { this.service = service; this.reason = reason; this.injected = injected; this.before = before; }

            public void Dispose()
            {
                if (done) return;
                Check();
                done = true;
                ServiceStates.RestoreInjected(service, reason, injected, before);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Everything a scenario registers or changes, undone in reverse order when the scope is disposed. Open it in a
    /// <c>using</c> around the scenario's body: the harness disposes a stopped scenario's iterators (a failed wait, an
    /// exception, the time limit, a lost connection), so the undo runs on every path.
    /// </summary>
    /// <example>
    /// <code>
    /// using (var scope = Scope.Open(ctx))
    /// {
    ///     scope.Add("sleep limit", SleepSkip.Limit(source, now => now + 60));
    ///     scope.Undo("day length", () => EnvMan.instance.m_dayLengthSec = saved);
    ///     yield return ...;
    /// }
    /// </code>
    /// </example>
    /// <remarks>
    /// An undo that throws is recorded as a failure of the scenario and the remaining undos still run. A scope never
    /// disposed is closed by the scenario's guard when the scenario ends, and that is a failure too; one somehow left
    /// past that (a scope opened outside a scenario) is closed by the plugin's recovery step before the next scenario.
    /// </remarks>
    public sealed class Scope : IDisposable
    {
        private static readonly List<Scope> s_open = new List<Scope>();
        private static int s_serial;

        private readonly TestContext ctx;
        private readonly int serial;
        private readonly List<(string What, Action Undo)> undos = new List<(string, Action)>();
        private bool closed;

        private Scope(TestContext ctx)
        {
            this.ctx = ctx;
            serial = ++s_serial;
            s_open.Add(this);
        }

        /// <summary>Opens a scope for <paramref name="ctx"/>'s scenario.</summary>
        public static Scope Open(TestContext ctx) => new Scope(ctx ?? throw new ArgumentNullException(nameof(ctx)));

        /// <summary>Disposes <paramref name="registration"/> when the scope closes; returns it.</summary>
        public T Add<T>(string what, T registration) where T : IDisposable
        {
            if (registration != null) Undo(what, registration.Dispose);
            return registration;
        }

        /// <summary>Runs <paramref name="undo"/> when the scope closes.</summary>
        public void Undo(string what, Action undo)
        {
            if (closed) throw new ObjectDisposedException(nameof(Scope), $"'{what}' was added after the scope closed");
            undos.Add((what ?? "an undo", undo ?? throw new ArgumentNullException(nameof(undo))));
        }

        /// <summary>Subscribes now and unsubscribes when the scope closes.</summary>
        public void Subscribe(string what, Action subscribe, Action unsubscribe)
        {
            subscribe();
            Undo(what, unsubscribe);
        }

        /// <summary>What is still registered, latest first.</summary>
        public IEnumerable<string> Pending
        {
            get { for (int i = undos.Count - 1; i >= 0; i--) yield return undos[i].What; }
        }

        public void Dispose() => Close(ctx);

        private void Close(TestContext report)
        {
            if (closed) return;
            closed = true;
            s_open.Remove(this);
            for (int i = undos.Count - 1; i >= 0; i--)
            {
                var (what, undo) = undos[i];
                try { undo(); }
                catch (Exception e)
                {
                    string message = $"cleanup: undoing '{what}' threw {e.GetType().Name}: {e.Message}";
                    if (report != null) report.Fail(message);
                    else ScenarioPlugin.Log?.LogWarning(message);
                }
            }
            undos.Clear();
        }

        // ---------------------------------------------------------------- the guard and the recovery step

        internal static int Mark() => s_serial;

        /// <summary>
        /// Closes the scopes opened after <paramref name="mark"/> and still open; returns what they held. A failing undo is
        /// recorded on <paramref name="report"/>, or logged when there is no scenario to report to.
        /// </summary>
        internal static List<string> CloseFrom(int mark, TestContext report)
        {
            var left = new List<string>();
            for (int i = s_open.Count - 1; i >= 0; i--)
            {
                if (i >= s_open.Count) continue;
                var scope = s_open[i];
                if (scope.serial <= mark) continue;
                left.AddRange(scope.Pending);
                scope.Close(report);
            }
            return left;
        }

        /// <summary>Closes every scope still open; returns what they held.</summary>
        internal static List<string> CloseAll() => CloseFrom(int.MinValue, null);
    }
}

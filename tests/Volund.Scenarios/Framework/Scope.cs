using System;
using System.Collections.Generic;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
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

        public static Scope Open(TestContext ctx) => new Scope(ctx ?? throw new ArgumentNullException(nameof(ctx)));

        public T Add<T>(string what, T registration) where T : IDisposable
        {
            if (registration != null) Undo(what, registration.Dispose);
            return registration;
        }

        public void Undo(string what, Action undo)
        {
            if (closed) throw new ObjectDisposedException(nameof(Scope), $"'{what}' was added after the scope closed");
            undos.Add((what ?? "an undo", undo ?? throw new ArgumentNullException(nameof(undo))));
        }

        public void Subscribe(string what, Action subscribe, Action unsubscribe)
        {
            subscribe();
            Undo(what, unsubscribe);
        }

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

        internal static int Mark() => s_serial;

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

        internal static List<string> CloseAll() => CloseFrom(int.MinValue, null);
    }
}

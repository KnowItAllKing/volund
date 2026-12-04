using System;
using System.Collections.Generic;

namespace Volund.Control
{
    /// <summary>
    /// The one rule for consumer callbacks (gates, payment, steps, wind samples, end notifications, status subscribers):
    /// nothing re-enters. A consumer delegate is held in a wrapper type (marked <see cref="CallbackWrapperAttribute"/>)
    /// whose only way of being invoked is: enter, invoke, leave, apply the deferred requests, then return the single
    /// decision (<see cref="Decide{TState}"/>). While any callback runs, <see cref="InCallback"/> is true; operations that
    /// would change Volund's state (a lease release, a registration change, unloading) are <see cref="Defer">deferred</see>
    /// and applied in order when the outermost callback returns; claims are refused outright. A shutdown requested
    /// during a callback is visible at once through <see cref="ShutdownPending"/>, which every decision includes.
    /// Game-free.
    /// </summary>
    internal sealed class CallbackGuard
    {
        private readonly Action<string> _warn;
        private readonly Queue<Action> _deferred = new Queue<Action>();
        private int _depth;
        private bool _draining;
        private readonly Queue<Action> _idle = new();
        private bool _runningIdle;

        // Floor selection can invoke consumer predicates. Run it after deferred registrations
        // have settled, when callbacks can enter normally again.
        internal void WhenIdle(Action action)
        {
            _idle.Enqueue(action);
            RunIdle();
        }
        private void RunIdle()
        {
            if (InCallback || _runningIdle || _idle.Count == 0) return;
            _runningIdle = true;
            try { while (_idle.Count > 0) { var action = _idle.Dequeue(); if (!ShutdownPending) action(); } }
            finally { _runningIdle = false; }
        }

        internal CallbackGuard(Action<string> warn) => _warn = warn ?? (_ => { });

        /// <summary>True while a consumer callback runs (or deferred operations are being applied).</summary>
        internal bool InCallback => _depth > 0 || _draining;

        /// <summary>
        /// True from the moment unloading is requested (even from inside a callback, before the unload itself has been
        /// applied) until the provider is created again. Every decision after a callback is false while it is set.
        /// </summary>
        internal bool ShutdownPending { get; private set; }

        /// <summary>For wrapper types only (the callback-discipline test enforces it): marks the start of a consumer callback.</summary>
        internal void Enter() => _depth++;

        /// <summary>For wrapper types only: marks the end of a consumer callback; applies deferred operations when the outermost one ends.</summary>
        internal void Exit()
        {
            _depth--;
            if (_depth == 0) Drain();
        }

        /// <summary>
        /// The single decision after a callback (and its deferred requests): false while a shutdown is pending, otherwise
        /// what <paramref name="decide"/> says (true when there is none).
        /// </summary>
        internal bool Decide<TState>(Func<TState, bool> decide, TState state) =>
            !ShutdownPending && (decide == null || decide(state));

        /// <summary>
        /// A consumer exception as text, for wrappers to call inside the guard (its message getter is consumer code). A
        /// getter that throws leaves the type name.
        /// </summary>
        internal static string Describe(Exception e)
        {
            string type = e.GetType().Name;
            try
            {
                return type + ": " + e.Message;
            }
            catch
            {
                return type;
            }
        }

        /// <summary>Runs <paramref name="operation"/> now, or after the current callback returns if one is running.</summary>
        internal void Defer(Action operation)
        {
            if (!InCallback)
            {
                operation();
                return;
            }
            _deferred.Enqueue(operation);
        }

        /// <summary>
        /// A registration (a gate, a wind source or factor): applied like <see cref="Defer"/>, but dropped when a shutdown
        /// is pending, whether it was requested before this call or later in the same callback (so nothing is added back
        /// after the teardown has cleared the sets). <paramref name="dropped"/>, if given, runs instead.
        /// </summary>
        internal void DeferRegistration(Action register, Action dropped = null)
        {
            if (ShutdownPending)
            {
                dropped?.Invoke();
                return;
            }
            Defer(() =>
            {
                if (ShutdownPending) dropped?.Invoke();
                else register();
            });
        }

        /// <summary>
        /// Unloading: <see cref="ShutdownPending"/> is set at once, and <paramref name="shutdown"/> (which also removes
        /// the hooks) runs now or, from inside a callback, when the outermost callback returns. Requests after the first
        /// (until <see cref="Reopen"/>) are the same teardown and add nothing.
        /// </summary>
        internal void RequestShutdown(Action shutdown)
        {
            if (ShutdownPending) return;
            ShutdownPending = true;
            Defer(shutdown);
        }

        /// <summary>The provider was created again in the same session: decisions may go on again.</summary>
        internal void Reopen() => ShutdownPending = false;

        private void Drain()
        {
            if (_draining) return;
            _draining = true;
            try
            {
                while (_deferred.Count > 0)
                {
                    Action op = _deferred.Dequeue();
                    try
                    {
                        op();
                    }
                    catch (Exception e)
                    {
                        _warn($"Volund: a deferred operation threw {e.GetType().Name}: {e.Message}");
                    }
                }
            }
            finally
            {
                _draining = false;
            }
            RunIdle();
        }
    }

    /// <summary>The one callback guard shared by every Volund service (motion, wind, status), so nothing re-enters any of them.</summary>
    internal static class Callbacks
    {
        /// <summary>Where the shared guard reports deferred operations that threw (set by the plugin).</summary>
        internal static Action<string> Warn;

        internal static readonly CallbackGuard Guard = new CallbackGuard(m => Warn?.Invoke(m));
    }
}

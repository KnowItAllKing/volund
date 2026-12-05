using System;
using System.Collections.Generic;

namespace Volund.Control
{
    internal sealed class CallbackGuard
    {
        private readonly Action<string> _warn;
        private readonly Queue<Action> _deferred = new Queue<Action>();
        private int _depth;
        private bool _draining;
        private readonly Queue<Action> _idle = new();
        private bool _runningIdle;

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

        internal bool InCallback => _depth > 0 || _draining;

        internal bool ShutdownPending { get; private set; }

        internal void Enter() => _depth++;

        internal void Exit()
        {
            _depth--;
            if (_depth == 0) Drain();
        }

        internal bool Decide<TState>(Func<TState, bool> decide, TState state) =>
            !ShutdownPending && (decide == null || decide(state));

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

        internal void Defer(Action operation)
        {
            if (!InCallback)
            {
                operation();
                return;
            }
            _deferred.Enqueue(operation);
        }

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

        internal void RequestShutdown(Action shutdown)
        {
            if (ShutdownPending) return;
            ShutdownPending = true;
            Defer(shutdown);
        }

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

    internal static class Callbacks
    {
        internal static Action<string> Warn;

        internal static readonly CallbackGuard Guard = new CallbackGuard(m => Warn?.Invoke(m));
    }
}

using System;

namespace Volund.Control
{
    /// <summary>
    /// Marks a type that holds consumer-supplied delegates. Only such types (and the closures they create) may invoke
    /// one, and only through <see cref="CallbackGuard"/>: enter, invoke (an exception is caught and described there,
    /// still inside the guard), leave in a finally, then return the decision, unchanged. The one exception is a
    /// terminal notification (<see cref="ConsumerAction{T}.Notify"/>), after which the caller continues with nothing
    /// for that consumer. <c>CallbackDisciplineTests</c> fails on a consumer delegate invoked or stored anywhere else in
    /// Volund, on a wrapper out of that order, and on a caller that discards a returned decision.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    internal sealed class CallbackWrapperAttribute : Attribute
    {
    }

    /// <summary>A consumer callback without arguments (a payment).</summary>
    [CallbackWrapper]
    internal sealed class ConsumerFunc<TResult>
    {
        private readonly Func<TResult> _fn;

        internal ConsumerFunc(Func<TResult> fn) => _fn = fn ?? throw new ArgumentNullException(nameof(fn));

        /// <summary>
        /// Runs the callback inside <paramref name="guard"/>, then returns the single decision. An exception is caught and
        /// described in <paramref name="error"/> while still inside the guard (with <paramref name="result"/> default); the
        /// decision is still taken.
        /// </summary>
        internal bool Call<TState>(CallbackGuard guard, Func<TState, bool> decide, TState state, out TResult result, out string error)
        {
            result = default;
            error = null;
            guard.Enter();
            try
            {
                result = _fn();
            }
            catch (Exception e)
            {
                error = CallbackGuard.Describe(e); // consumer code (a message getter), so inside the guard
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }

    /// <summary>A consumer rule with one argument.</summary>
    [CallbackWrapper]
    internal sealed class ConsumerFunc<T, TResult>
    {
        private readonly Func<T, TResult> fn;
        internal ConsumerFunc(Func<T, TResult> fn) => this.fn = fn ?? throw new ArgumentNullException(nameof(fn));

        internal bool Call(CallbackGuard guard, T arg, out TResult result, out string error)
        {
            result = default;
            error = null;
            guard.Enter();
            try { result = fn(arg); }
            catch (Exception e) { error = CallbackGuard.Describe(e); }
            finally { guard.Exit(); }
            return guard.Decide<object>(null, null);
        }
    }

    /// <summary>A consumer callback with two arguments (a gate: subject and claimant).</summary>
    [CallbackWrapper]
    internal sealed class ConsumerFunc<T1, T2, TResult>
    {
        private readonly Func<T1, T2, TResult> _fn;

        internal static ConsumerFunc<object,float,bool> ForFloor(Predicate<object> applies)
        {
            if (applies == null) throw new ArgumentNullException(nameof(applies));
            return new ConsumerFunc<object,float,bool>((subject, _) => applies(subject));
        }

        internal ConsumerFunc(Func<T1, T2, TResult> fn) => _fn = fn ?? throw new ArgumentNullException(nameof(fn));

        /// <summary>
        /// Adapts a consumer delegate that takes a narrower first argument (the public gate takes a player, the core
        /// passes an opaque subject). The cast happens inside this wrapper's guarded call.
        /// </summary>
        internal static ConsumerFunc<T1, T2, TResult> Narrowed<TSubject>(Func<TSubject, TResult> fn) where TSubject : T1
        {
            if (fn == null) throw new ArgumentNullException(nameof(fn));
            return new ConsumerFunc<T1, T2, TResult>((a, b) => fn((TSubject)a));
        }

        /// <summary>See <see cref="ConsumerFunc{TResult}.Call{TState}"/>.</summary>
        internal bool Call<TState>(CallbackGuard guard, T1 a, T2 b, Func<TState, bool> decide, TState state, out TResult result, out string error)
        {
            result = default;
            error = null;
            guard.Enter();
            try
            {
                result = _fn(a, b);
            }
            catch (Exception e)
            {
                error = CallbackGuard.Describe(e); // consumer code (a message getter), so inside the guard
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }

    /// <summary>A consumer notification with one argument (an end notification, a status subscriber).</summary>
    [CallbackWrapper]
    internal sealed class ConsumerAction<T>
    {
        private readonly Action<T> _fn;

        internal ConsumerAction(Action<T> fn) => _fn = fn ?? throw new ArgumentNullException(nameof(fn));
        internal Action<T> Delegate => _fn;

        /// <summary>True when this wraps <paramref name="fn"/> (unsubscribing by the original delegate).</summary>
        internal bool Wraps(Action<T> fn) => Equals(_fn, fn);

        /// <summary>The wrapped method's name, for diagnostics.</summary>
        internal string Describe() => $"{_fn.Method.DeclaringType?.FullName}.{_fn.Method.Name}";

        /// <summary>
        /// The terminal path: a notification after which the caller does nothing more for this consumer (an end
        /// notification), so no decision is taken here; whoever ended the lease decides what comes next.
        /// </summary>
        internal void Notify(CallbackGuard guard, T arg, out string error)
        {
            error = null;
            guard.Enter();
            try
            {
                _fn(arg);
            }
            catch (Exception e)
            {
                error = CallbackGuard.Describe(e);
            }
            finally
            {
                guard.Exit();
            }
        }

        /// <summary>See <see cref="ConsumerFunc{TResult}.Call{TState}"/>.</summary>
        internal bool Call<TState>(CallbackGuard guard, T arg, Func<TState, bool> decide, TState state, out string error)
        {
            error = null;
            guard.Enter();
            try
            {
                _fn(arg);
            }
            catch (Exception e)
            {
                error = CallbackGuard.Describe(e); // consumer code (a message getter), so inside the guard
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }

    /// <summary>A consumer notification with two arguments (a connection and its identity).</summary>
    [CallbackWrapper]
    internal sealed class ConsumerAction<T1, T2>
    {
        private readonly Action<T1, T2> fn;
        internal ConsumerAction(Action<T1, T2> fn) => this.fn = fn ?? throw new ArgumentNullException(nameof(fn));
        internal bool Wraps(Action<T1, T2> other) => Equals(fn, other);

        /// <summary>See <see cref="ConsumerFunc{TResult}.Call{TState}"/>.</summary>
        internal bool Call(CallbackGuard guard, T1 a, T2 b, out string error)
        {
            error = null;
            guard.Enter();
            try { fn(a, b); }
            catch (Exception e) { error = CallbackGuard.Describe(e); }
            finally { guard.Exit(); }
            return guard.Decide<object>(null, null);
        }
    }
}

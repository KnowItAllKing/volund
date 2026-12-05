using System;

namespace Volund.Control
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    internal sealed class CallbackWrapperAttribute : Attribute
    {
    }

    [CallbackWrapper]
    internal sealed class ConsumerFunc<TResult>
    {
        private readonly Func<TResult> _fn;

        internal ConsumerFunc(Func<TResult> fn) => _fn = fn ?? throw new ArgumentNullException(nameof(fn));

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
                error = CallbackGuard.Describe(e);
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }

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

        internal static ConsumerFunc<T1, T2, TResult> Narrowed<TSubject>(Func<TSubject, TResult> fn) where TSubject : T1
        {
            if (fn == null) throw new ArgumentNullException(nameof(fn));
            return new ConsumerFunc<T1, T2, TResult>((a, b) => fn((TSubject)a));
        }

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
                error = CallbackGuard.Describe(e);
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }

    [CallbackWrapper]
    internal sealed class ConsumerAction<T>
    {
        private readonly Action<T> _fn;

        internal ConsumerAction(Action<T> fn) => _fn = fn ?? throw new ArgumentNullException(nameof(fn));
        internal Action<T> Delegate => _fn;

        internal bool Wraps(Action<T> fn) => Equals(_fn, fn);

        internal string Describe() => $"{_fn.Method.DeclaringType?.FullName}.{_fn.Method.Name}";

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
                error = CallbackGuard.Describe(e);
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }

    [CallbackWrapper]
    internal sealed class ConsumerAction<T1, T2>
    {
        private readonly Action<T1, T2> fn;
        internal ConsumerAction(Action<T1, T2> fn) => this.fn = fn ?? throw new ArgumentNullException(nameof(fn));
        internal bool Wraps(Action<T1, T2> other) => Equals(fn, other);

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

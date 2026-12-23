using System;
using System.Runtime.CompilerServices;
using Volund.Control;

namespace Volund.Bodies
{
    internal sealed class BodySubjects
    {
        private sealed class Loaded
        {
            internal object View, Record;
            internal BodySubject Subject;
        }

        private readonly CallbackGuard _guard;
        private readonly Action<string> _warn;
        private ConditionalWeakTable<object, Loaded> _bodies = new ConditionalWeakTable<object, Loaded>();

        internal BodySubjects(CallbackGuard guard, Action<string> warn)
        {
            _guard = guard;
            _warn = warn;
        }

        internal BodySubject For(object body, object view, object record)
        {
            var loaded = _bodies.GetOrCreateValue(body);
            if (loaded.Subject == null || loaded.Subject.Closed || !ReferenceEquals(loaded.View, view) ||
                !ReferenceEquals(loaded.Record, record))
            {
                loaded.View = view;
                loaded.Record = record;
                loaded.Subject = new BodySubject(_guard, _warn);
            }
            return loaded.Subject;
        }

        internal void Forget() => _bodies = new ConditionalWeakTable<object, Loaded>();
    }
}

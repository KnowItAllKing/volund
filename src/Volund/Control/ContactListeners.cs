using System;

namespace Volund
{
    /// <summary>A new physical contact. Player and Other are character instances in game and opaque subjects in tests.</summary>
    public readonly struct PlayerBodyContact
    {
        /// <summary>The player whose body received the collision.</summary>
        public object Player { get; }
        /// <summary>The character attached to the other rigidbody.</summary>
        public object Other { get; }
        /// <summary>Relative speed at entry, in metres per second: the physics collision's relative velocity for a collision
        /// entry, or the difference of the two characters' velocities for an overlap entry.</summary>
        public float RelativeSpeed { get; }
        internal PlayerBodyContact(object player, object other, float speed)
        { Player = player; Other = other; RelativeSpeed = speed; }
    }
}

namespace Volund.Control
{
    internal sealed class ContactEntries<T>
    {
        private System.Collections.Generic.HashSet<T> _previous = new();
        private System.Collections.Generic.HashSet<T> _current = new();
        internal void BeginStep()
        {
            (_current, _previous) = (_previous, _current);
            _current.Clear();
        }
        internal bool Enter(T body) => _current.Add(body) && !_previous.Contains(body);
        internal void Reset() { _previous.Clear(); _current.Clear(); }
    }

    internal sealed class ContactListeners
    {
        private sealed class Listener : IDisposable
        {
            internal ContactListeners List;
            internal ConsumerAction<PlayerBodyContact> Callback;
            public void Dispose() => List._guard.Defer(() => List._listeners.Remove(this));
        }

        private readonly RankedSet<Listener> _listeners = new RankedSet<Listener>();
        private readonly CallbackGuard _guard;
        private readonly Action<string> _warn;
        internal ContactListeners(CallbackGuard guard, Action<string> warn) { _guard = guard; _warn = warn; }
        internal bool Active => _listeners.Count > 0 && !_guard.ShutdownPending;
        internal void Clear() => _listeners.Clear();

        internal IDisposable Add(Source source, Action<PlayerBodyContact> callback)
        {
            if (!source.IsValid) throw new ArgumentException("A contact listener needs a source.", nameof(source));
            var listener = new Listener { List = this, Callback = new ConsumerAction<PlayerBodyContact>(callback) };
            _guard.DeferRegistration(() => { if (!_listeners.Add(source, listener)) _warn("Duplicate contact listener " + source); });
            return listener;
        }

        internal void Enter(PlayerBodyContact contact, Func<PlayerBodyContact, bool> valid)
        {
            if (!Active || _guard.InCallback || !valid(contact) || !(contact.RelativeSpeed >= 0) ||
                float.IsInfinity(contact.RelativeSpeed)) return;
            foreach (var entry in _listeners.Snapshot)
            {
                bool proceed = entry.Value.Callback.Call(_guard, contact, valid, contact, out string error);
                if (error != null) _warn(entry.Source + ": " + error);
                if (!proceed) return;
            }
        }
    }
}

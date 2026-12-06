using System;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>Feeds collision entries through the same guarded dispatcher as the player's physics receiver.</summary>
    public sealed class ContactKit
    {
        /// <summary>Identity of the scripted local player.</summary>
        public object Player { get; } = new object();
        /// <summary>Whether the simulated local peer owns this object.</summary>
        public bool Owned { get; set; } = true;
        /// <summary>Whether the dispatcher is executing a consumer callback.</summary>
        public bool InCallback => _guard.InCallback;
        private readonly CallbackGuard _guard = new CallbackGuard(null);
        private readonly ContactListeners _listeners;
        /// <summary>Create a contact dispatcher with no listeners.</summary>
        public ContactKit() { _listeners = new ContactListeners(_guard, _ => { }); }
        /// <summary>Register a contact listener. Dispose the handle to stop listening. A second listener with the same
        /// source is ignored, and the first stays installed.</summary>
        public IDisposable Watch(Source source, Action<PlayerBodyContact> callback) => _listeners.Add(source, callback);
        /// <summary>Report the beginning of a contact with the supplied relative speed.</summary>
        public void Enter(object other, float relativeSpeed) =>
            _listeners.Enter(new PlayerBodyContact(Player, other, relativeSpeed),
                c => Owned && c.Other != null && !ReferenceEquals(c.Other, Player));
        private readonly ContactEntries<object> _overlaps = new();
        /// <summary>Compare overlaps with the preceding step and report new contacts.</summary>
        public void OverlapStep(float relativeSpeed, params object[] bodies)
        {
            if (!_listeners.Active || !Owned) { _overlaps.Reset(); return; }
            _overlaps.BeginStep();
            foreach (var body in bodies)
                if (_overlaps.Enter(body)) Enter(body, relativeSpeed);
        }
        /// <summary>Request shutdown through the shared callback guard.</summary>
        public void Shutdown() => _guard.RequestShutdown(_listeners.Clear);
    }
}

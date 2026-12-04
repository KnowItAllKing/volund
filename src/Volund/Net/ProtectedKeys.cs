using System;
using System.Collections.Generic;
using System.Linq;

namespace Volund.Net
{
    internal sealed class ProtectedKeys
    {
        internal bool Incoming { get; private set; }
        // A forwarded envelope contains only IDs supplied by that peer. Looking them up would disclose membership.
        internal bool AllowRoute<T>(T candidate, Func<T, bool> filterLocal) => Incoming || filterLocal(candidate);
        internal bool Enter(bool incoming)
        {
            bool previous = Incoming;
            Incoming = incoming;
            return previous;
        }
        internal void Restore(bool previous) => Incoming = previous;
        private readonly List<Registration> registrations = new List<Registration>();
        private sealed class Registration : IDisposable
        {
            internal ProtectedKeys Owner;
            internal string Prefix;
            public void Dispose() => Owner.registrations.Remove(this);
        }
        internal IDisposable Protect(Source owner, string prefix)
        {
            if (!owner.IsValid || string.IsNullOrWhiteSpace(prefix) || prefix.Contains(" "))
                throw new ArgumentException("Expected a valid source and a nonempty key prefix without spaces.");
            var registration = new Registration { Owner = this, Prefix = prefix.ToLower() };
            registrations.Add(registration);
            return registration;
        }
        internal bool Allows(string key, bool incoming) => !incoming || key == null ||
            !registrations.Any(r => key.ToLower().StartsWith(r.Prefix, StringComparison.Ordinal));
    }
}

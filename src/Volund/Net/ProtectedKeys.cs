using System;
using System.Collections.Generic;
using System.Linq;

namespace Volund.Net
{
    internal sealed class ProtectedKeys
    {
        private readonly Func<string, string> readModifier;
        internal ProtectedKeys(Func<string, string> readModifier = null) => this.readModifier = readModifier ?? (_ => null);
        internal bool Incoming { get; private set; }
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
        internal bool Allows(string key, bool incoming)
        {
            if (!incoming || key == null || registrations.Count == 0) return true;
            string text = key.ToLower();
            if (registrations.Any(r => text.StartsWith(r.Prefix, StringComparison.Ordinal))) return false;
            string modifier = readModifier(key);
            return modifier == null || !registrations.Any(r => modifier.StartsWith(r.Prefix, StringComparison.OrdinalIgnoreCase));
        }
    }
}

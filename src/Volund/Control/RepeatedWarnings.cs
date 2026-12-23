using System;
using System.Collections.Generic;

namespace Volund.Control
{
    internal sealed class RepeatedWarnings
    {
        internal const double Seconds = 60;
        private sealed class Place { internal int Repeats; internal double Due; internal string Last; }
        private readonly Dictionary<string, Place> _places = new Dictionary<string, Place>();
        private readonly Action<string> _warn;
        private readonly Func<double> _now;
        private int _waiting;

        internal RepeatedWarnings(Action<string> warn, Func<double> now)
        {
            _warn = warn;
            _now = now;
        }

        internal void Add(string place, string what)
        {
            double now = _now();
            if (!_places.TryGetValue(place, out var seen))
            {
                _places[place] = new Place { Due = now + Seconds };
                _warn($"Volund: {place} threw {what}. Only that call failed; the service stays on.");
                return;
            }
            if (seen.Repeats++ == 0) _waiting++;
            seen.Last = what;
            WriteIfDue(place, seen, now);
        }

        internal void WriteDue()
        {
            if (_waiting == 0) return;
            double now = _now();
            foreach (var pair in _places) WriteIfDue(pair.Key, pair.Value, now);
        }

        private void WriteIfDue(string place, Place seen, double now)
        {
            if (seen.Repeats == 0 || now < seen.Due) return;
            string line = $"Volund: {place} threw {seen.Repeats} more time{(seen.Repeats == 1 ? "" : "s")}, the last time {seen.Last}. " +
                "Only those calls failed; the service stays on.";
            seen.Repeats = 0;
            seen.Due = now + Seconds;
            _waiting--;
            _warn(line);
        }
    }
}

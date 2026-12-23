using System;

namespace Volund.Control
{
    internal static class WellFormed
    {
        internal static bool Text(string value)
        {
            if (value == null) return true;
            for (int i = 0; i < value.Length; i++)
            {
                if (!char.IsSurrogate(value[i])) continue;
                if (!char.IsHighSurrogate(value[i]) || ++i == value.Length || !char.IsLowSurrogate(value[i])) return false;
            }
            return true;
        }
    }

    internal sealed class LethalMarkers
    {
        private readonly Action<string> warn;
        private bool warned;
        internal LethalMarkers(Action<string> warn) => this.warn = warn;

        internal string Accept(string marker)
        {
            if (WellFormed.Text(marker)) return marker;
            if (!warned)
            {
                warned = true;
                warn?.Invoke("Volund health: a lethal marker that is not well-formed text was replaced by an empty marker.");
            }
            return "";
        }
    }
}

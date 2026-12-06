using System;
using System.Globalization;

namespace Volund
{
    /// <summary>Replicated record of the positive-to-zero HP transition from an admitted hit.</summary>
    public readonly struct LethalHit
    {
        /// <summary>Owner-assigned damage identity.</summary>
        public Guid HitId { get; }
        /// <summary>Vanilla HitType name.</summary>
        public string Kind { get; }
        /// <summary>Serialized attacker ZDOID, including for an unloaded attacker.</summary>
        public string AttackerId { get; }
        /// <summary>Tool tier transported by the game.</summary>
        public short ToolTier { get; }
        /// <summary>Marker supplied for this direct hit, otherwise empty. Null on a default value.</summary>
        public string Marker { get; }

        internal LethalHit(Guid id, string kind, string attacker, short tier, string marker)
        {
            HitId = id;
            Kind = kind;
            AttackerId = attacker;
            ToolTier = tier;
            Marker = marker;
        }

        internal static bool TryRead(string value, out LethalHit hit)
        {
            hit = default;
            if (string.IsNullOrEmpty(value)) return false;
            var parts = value.Split(new[] { '|' }, 5);
            if (parts.Length != 5 || !Guid.TryParseExact(parts[0], "N", out var id) ||
                !short.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tier)) return false;
            hit = new LethalHit(id, parts[1], parts[2], tier, parts[4]);
            return true;
        }
    }
}

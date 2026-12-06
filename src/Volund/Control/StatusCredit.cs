namespace Volund
{
    /// <summary>Game observation at an effect's creation, refresh or split damage application.</summary>
    public enum CreditEffectChange
    {
        /// <summary>A new instance was installed.</summary>
        FreshInstance,
        /// <summary>An explicit hit applied an effect.</summary>
        HitAdd,
        /// <summary>An explicit hit reset an active effect.</summary>
        HitReset,
        /// <summary>The environment refreshed the existing instance.</summary>
        EnvironmentReset,
        /// <summary>The game applied the hit's fire channel.</summary>
        Fire,
        /// <summary>The game applied the hit's spirit channel.</summary>
        Spirit,
        /// <summary>The game processed the hit's poison channel. Attribution moves only when this dose became the poison's
        /// remaining damage; a weaker dose leaves it unchanged.</summary>
        Poison
    }
}
namespace Volund.Control
{
    internal static class StatusCredit
    {
        internal static long? Applier(CreditEffectChange change, bool present, long player, float dose = 0, float remaining = 0)
        {
            if (!present) return null;
            switch (change)
            {
                case CreditEffectChange.FreshInstance: return 0;
                case CreditEffectChange.HitAdd:
                case CreditEffectChange.HitReset: return player;
                case CreditEffectChange.Fire:
                case CreditEffectChange.Spirit: return dose > 0 ? player : (long?)null;
                case CreditEffectChange.Poison: return dose > 0 && dose == remaining ? player : (long?)null;
                default: return null;
            }
        }
        internal static ContributionKind Kind(bool tick, bool fall, bool attacker, bool tagged) =>
            tick ? ContributionKind.StatusTick : fall ? ContributionKind.Fall :
            attacker || tagged ? ContributionKind.Hit : ContributionKind.Environment;
    }
}

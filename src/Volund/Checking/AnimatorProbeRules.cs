using Volund.Registry;

namespace Volund.Checking
{
    internal static class AnimatorProbeRules
    {
        internal static EntryResult Judge(NamedKeyDependency d, string foundType, int parameterCount)
        {
            string want = d.AnimatorType.ToString();
            if (foundType == null)
                return d.CreatureOnly
                    ? new EntryResult(d, EntryOutcome.Ok, found: "absent on the player (creature-only)",
                        detail: $"The local player's animator has no parameter \"{d.Key}\" ({parameterCount} parameters), as in the game itself: only creature controllers carry it, and the game's writes to it on a player do nothing.")
                    : new EntryResult(d, EntryOutcome.Missing,
                        detail: $"The local player's animator has no parameter \"{d.Key}\" ({parameterCount} parameters).");
            if (foundType != want)
                return new EntryResult(d, EntryOutcome.Changed, found: $"{foundType.ToLowerInvariant()} parameter \"{d.Key}\"",
                    detail: $"Animator parameter \"{d.Key}\" is a {foundType}, not a {want}.");
            return new EntryResult(d, EntryOutcome.Ok, found: $"{want.ToLowerInvariant()} parameter \"{d.Key}\"", detail: "Seen on the local player's animator.");
        }
    }
}

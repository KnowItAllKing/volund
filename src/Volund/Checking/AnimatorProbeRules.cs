using Volund.Registry;

namespace Volund.Checking
{
    /// <summary>
    /// How one animator parameter dependency is judged against the local player's animator (game-free; the in-game probe
    /// supplies what it found). A creature-only parameter (<see cref="NamedKeyDependency.CreatureOnly"/>) absent from the
    /// player's controller is the normal state, so it is Ok; any other absence is Missing; a parameter of the wrong
    /// value type is Changed either way.
    /// </summary>
    internal static class AnimatorProbeRules
    {
        /// <param name="d">Animator parameter declared in the registry.</param>
        /// <param name="foundType">The value type of the parameter the animator has under the dependency's key (Float, Int,
        /// Bool, Trigger, as Unity names them), or null when it has none.</param>
        /// <param name="parameterCount">How many parameters the animator has (for the report).</param>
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

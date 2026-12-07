using System.Numerics;

namespace Volund.Bodies
{
    internal static class DepartureExemption
    {
        internal static bool Exempts(in BodyDeparture departure, long player, Vector3 playerPosition, Vector3 closestAtLaunch,
            Vector3 closestNow, Vector3 closestOnColumn, Vector3 position, Vector3 landing, float radius, float footprint) =>
            departure.Player != 0 && player == departure.Player &&
            (departure.ClearsPlayer(closestNow, position, landing) || departure.ClearsPlayer(closestOnColumn, position, landing) ||
                departure.Allows(player, playerPosition, closestAtLaunch, closestNow, landing, radius, closestOnColumn, footprint));
    }
}

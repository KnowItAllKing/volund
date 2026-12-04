using System.Globalization;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Game state read the game's own way, independently of Volund, for comparing with what Volund reports. Every member
    /// exists in the dedicated server's build too and is safe with no player, camera or environment.
    /// </summary>
    public static class Observe
    {
        /// <summary>The network session: the local server on a host or dedicated server, the connection on a client.</summary>
        public static ZNet Net => ZNet.instance;

        /// <summary>The game's world time in seconds (ZNet.GetTimeSeconds, ZNet.cs:2814), or null outside a session.</summary>
        public static double? WorldTime => ZNet.instance != null ? ZNet.instance.GetTimeSeconds() : (double?)null;

        /// <summary>This process runs the world: a host (single player) or a dedicated server (ZNet.IsServer, ZNet.cs:2347).</summary>
        public static bool IsServer => ZNet.instance != null && ZNet.instance.IsServer();

        /// <summary>This process is a dedicated server (ZNet.IsDedicated, ZNet.cs:2357).</summary>
        public static bool IsDedicated => ZNet.instance != null && ZNet.instance.IsDedicated();

        /// <summary>
        /// The role as Volund's self-check names it: "dedicated server", "host" or "client"; null outside a session. Read
        /// from the game, not from Volund, so the two can be compared.
        /// </summary>
        public static string Role => ZNet.instance == null ? null : IsDedicated ? "dedicated server" : IsServer ? "host" : "client";

        /// <summary>The local player, or null (always null on a dedicated server).</summary>
        public static Player LocalPlayer => Player.m_localPlayer;

        /// <summary>A number as the scenarios log and send it: invariant, round-trip for doubles.</summary>
        public static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        /// <summary>A number as the scenarios log and send it: invariant.</summary>
        public static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}

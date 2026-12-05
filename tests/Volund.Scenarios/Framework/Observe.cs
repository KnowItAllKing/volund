using System.Globalization;

namespace Volund.Scenarios.Framework
{
    public static class Observe
    {
        public static ZNet Net => ZNet.instance;

        public static double? WorldTime => ZNet.instance != null ? ZNet.instance.GetTimeSeconds() : (double?)null;

        public static bool IsServer => ZNet.instance != null && ZNet.instance.IsServer();

        public static bool IsDedicated => ZNet.instance != null && ZNet.instance.IsDedicated();

        public static string Role => ZNet.instance == null ? null : IsDedicated ? "dedicated server" : IsServer ? "host" : "client";

        public static Player LocalPlayer => Player.m_localPlayer;

        public static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        public static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}

// A stand-in for a Volund build, compiled against the fake game, for the coverage and release-guard tests.
//   GUID_PLACEHOLDER   the plugin GUID is the placeholder (otherwise a real-looking one)
//   VIOLATIONS         touches game members directly and uses attribute patches
namespace BepInEx
{
    [System.AttributeUsage(System.AttributeTargets.Class)]
    public sealed class BepInPlugin : System.Attribute
    {
        public BepInPlugin(string guid, string name, string version) { }
    }
}

namespace HarmonyLib
{
    [System.AttributeUsage(System.AttributeTargets.All, AllowMultiple = true)]
    public sealed class HarmonyPatch : System.Attribute
    {
        public HarmonyPatch(System.Type type, string method) { }
    }
}

namespace FakeVolund
{
#if GUID_PLACEHOLDER
    [BepInEx.BepInPlugin("placeholder.fixture", "Volund", "0.1.0")]
#else
    [BepInEx.BepInPlugin("someone.volund", "Volund", "1.0.0")]
#endif
    public sealed class Plugin
    {
        public static int Clean(Character c) => c == null ? 0 : 1; // a type reference only: allowed

#if VIOLATIONS
        public static bool Direct() => Character.IsReady();
        public static int Count(Character c) => c.Count;

        [HarmonyLib.HarmonyPatch(typeof(Character), "UpdateWalking")]
        public static class Patch { }
#endif
    }
}

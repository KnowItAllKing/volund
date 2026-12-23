using System.Reflection;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class WorldKeyReadingTests
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static string Output => Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration);

    [Theory]
    [InlineData("35", "TeleportAll", false)]
    [InlineData(" teleportall", "TeleportAll", false)]
    [InlineData("\tteleportall 1", "TeleportAll", false)]
    [InlineData("noportals,eventrate", "TeleportAll", false)]
    [InlineData("TeleportAll", "TeleportAll", false)]
    [InlineData("nomap", "NoMap", true)]
    [InlineData("volundtest.a 1", null, true)]
    [InlineData("nonserveroption", null, true)]
    [InlineData("99", null, true)]
    [InlineData("defeated_bonemass", "defeated_bonemass", true)]
    public void TheGameReadsTheModifierThatProtectionJudges(string key, string modifier, bool allowed)
    {
        string bepinex = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RegistryTests.Managed)), "bepinex");
        var context = new AssemblyLoadContext("world-key-reading", isCollectible: true);
        context.Resolving += (loader, name) => new[] { Output, RegistryTests.Managed, bepinex }
            .Select(folder => Path.Combine(folder, name.Name + ".dll")).Where(File.Exists)
            .Select(loader.LoadFromAssemblyPath).FirstOrDefault();
        try
        {
            var volund = context.LoadFromAssemblyPath(Path.Combine(Output, "Volund.dll"));
            var game = context.LoadFromAssemblyPath(Path.Combine(RegistryTests.Managed, "assembly_valheim.dll"));
            var entry = volund.GetType("Volund.Registry.Dependencies.RecordDependencies", throwOnError: true)
                .GetField("KeyValue", Hidden).GetValue(null);
            entry.GetType().GetProperty("Resolved", Hidden).SetValue(entry,
                game.GetType("ZoneSystem", throwOnError: true).GetMethod("GetKeyValue", Hidden));
            var service = volund.GetType("Volund.Game.RecordService", throwOnError: true);
            Assert.Equal(modifier, service.GetMethod("ModifierName", Hidden).Invoke(null, new object[] { key }));

            var keys = service.GetField("Keys", Hidden).GetValue(service.GetProperty("Current", Hidden).GetValue(null));
            var protect = keys.GetType().GetMethod("Protect", Hidden);
            var source = Activator.CreateInstance(protect.GetParameters()[0].ParameterType, "test", "keys", 0);
            using var protection = (IDisposable)protect.Invoke(keys, new[] { source, "teleportall" });
            var allows = keys.GetType().GetMethod("Allows", Hidden);
            Assert.Equal(allowed, allows.Invoke(keys, new object[] { key, true }));
            Assert.Equal(true, allows.Invoke(keys, new object[] { key, false }));
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void SetAndRemoveShareTheProtectionHook()
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(Output, "Volund.dll"));
        var code = module.GetType("Volund.Game.RecordService").Methods.Single(m => m.Name == "Install").Body.Instructions;
        foreach (string entry in new[] { "SetKey", "RemoveKey" })
        {
            var load = code.Single(i => i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).Name == entry);
            Assert.Equal("AllowKey", load.Next.Operand);
        }
    }
}

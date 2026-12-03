using Volund.Check;

namespace Volund.Tests;

/// <summary>
/// The in-game scenario plugin and the test harness it builds against never ship: the release guard that
/// scripts/package.sh runs over everything it stages refuses them, and refuses a shipped assembly that references them.
/// </summary>
public class TestAssemblyGuardTests
{
    private const string HarnessSource = "namespace Bench.Harness { public static class TestRegistry { public static void Register(string name) { } } }";

    private static (int Exit, string Error) Guard(string plugin, string testing = null, string root = null)
    {
        var args = new List<string> { "release-guard", "--volund", plugin };
        if (testing != null) args.AddRange(new[] { "--testing", testing });
        if (root != null) args.AddRange(new[] { "--scan", root, "--json", Path.Combine(root, "scanned.json") });
        var error = new StringWriter();
        int exit = Program.Run(args.ToArray(), new StringWriter(), error);
        return (exit, error.ToString());
    }

    [Theory]
    [InlineData("plugins/Volund.Scenarios/Volund.Scenarios.dll", "Volund.Scenarios")]
    [InlineData("plugins/Volund/Volund.Scenarios.dll", "Volund.Scenarios")]
    [InlineData("plugins/Bench.Harness/Bench.Harness.dll", "Bench.Harness")]
    [InlineData("plugins/Volund/Bench.Harness.Logic.dll", "Bench.Harness.Logic")]
    [InlineData("extra/Helper.dll", "Example.Scenarios")]
    [InlineData("extra/Helper.dll", "Bench")]
    public void AStagedScenarioOrHarnessAssemblyIsRefused(string relative, string assemblyName)
    {
        string plugin = Fixture.FakeVolund();
        string root = Path.GetDirectoryName(plugin);
        Assert.Equal(0, Guard(plugin, root: root).Exit);
        File.Delete(Path.Combine(root, "scanned.json"));

        string staged = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(staged));
        File.WriteAllBytes(staged, Fixture.CompileSource(assemblyName, "public class Placeholder { }", Array.Empty<string>()));

        var (exit, error) = Guard(plugin, root: root);
        Assert.Equal(Volund.Checking.CheckReport.ExitBroken, exit);
        Assert.Contains(staged + " | test-only assembly " + assemblyName, error);
        Assert.False(File.Exists(Path.Combine(root, "scanned.json")));
    }

    [Theory]
    [InlineData("Volund.Scenarios.pdb")]
    [InlineData("Volund.Scenarios.deps.json")]
    [InlineData("Bench.Harness.xml")]
    public void AStagedFileOfATestAssemblyIsRefusedByName(string name)
    {
        string plugin = Fixture.FakeVolund();
        string root = Path.GetDirectoryName(plugin);
        string staged = Path.Combine(root, "plugins", "Volund", name);
        Directory.CreateDirectory(Path.GetDirectoryName(staged));
        File.WriteAllText(staged, "");

        var (exit, error) = Guard(plugin, root: root);
        Assert.Equal(Volund.Checking.CheckReport.ExitBroken, exit);
        Assert.Contains(staged + " | a test-only file is staged for release", error);
    }

    [Theory]
    [InlineData("Volund")]
    [InlineData("Volund.Contracts")]
    [InlineData("Volund.Testing")]
    public void AShippedAssemblyReferencingTheHarnessIsRefused(string shipped)
    {
        string plugin = Fixture.FakeVolund();
        string kitInput = Fixture.FakeVolund();
        string kit = Path.Combine(Path.GetDirectoryName(kitInput), "Volund.Testing.dll");
        File.Move(kitInput, kit);
        string harness = Path.Combine(Path.GetDirectoryName(plugin), "harness", "Bench.Harness.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(harness));
        File.WriteAllBytes(harness, Fixture.CompileSource("Bench.Harness", HarnessSource, Array.Empty<string>()));

        // Keeps the attribute the guard reads the plugin GUID from, and uses the harness so the reference is emitted.
        string source = """
            namespace BepInEx { public sealed class BepInPlugin : System.Attribute { public BepInPlugin(string guid, string name, string version) { } } }
            [BepInEx.BepInPlugin("example.shipped", "Shipped", "0.0.0")]
            public sealed class Shipped { public static void Use() => Bench.Harness.TestRegistry.Register("volund.example"); }
            """;
        string target = shipped switch
        {
            "Volund" => plugin,
            "Volund.Contracts" => Path.Combine(Path.GetDirectoryName(plugin), "Volund.Contracts.dll"),
            _ => kit,
        };
        File.WriteAllBytes(target, Fixture.CompileSource(shipped, source, Array.Empty<string>(), harness));

        var (exit, error) = Guard(plugin, testing: kit);
        Assert.Equal(Volund.Checking.CheckReport.ExitBroken, exit);
        Assert.Contains(target + " | references test-only assembly Bench.Harness", error);
    }

    [Theory]
    [InlineData("Volund")]
    [InlineData("Volund.Contracts")]
    [InlineData("Volund.Testing")]
    public void DistributedLibrariesDoNotReferenceTestAssemblies(string name)
    {
        string project = name == "Volund.Testing" ? name : "Volund";
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", project, "bin", RegistryTests.Configuration, name + ".dll");
        Assert.Empty(TestAssemblyGuard.Scan(File.ReadAllBytes(dll)));
    }

    [Theory]
    [InlineData("Volund.dll", false)]
    [InlineData("Volund.Contracts.xml", false)]
    [InlineData("Volund.Testing.dll", false)]
    [InlineData("manifest.json", false)]
    [InlineData("Volund.Scenarios.dll", true)]
    [InlineData("Bench.Harness.dll", true)]
    [InlineData("bench.harness.logic.pdb", true)]
    public void TestOnlyNames(string file, bool testOnly) => Assert.Equal(testOnly, TestAssemblyGuard.StagedFile(file) != null);
}

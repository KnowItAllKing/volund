using Mono.Cecil;
using Volund.Check;

namespace Volund.Tests;

public class AssemblyLoadGuardTests
{
    [Fact]
    public void StagingScanFindsAnUnlistedNestedDll()
    {
        string plugin = Fixture.FakeVolund();
        string root = Path.GetDirectoryName(plugin);
        string nested = Directory.CreateDirectory(Path.Combine(root, "extra", "nested")).FullName;
        string stray = Path.Combine(nested, "Helper.DLL");
        File.WriteAllBytes(stray, Fixture.CompileSource("Helper",
            "public class Helper { public static object Lookup(string name) => System.Type.GetType(name); }", Array.Empty<string>()));
        var error = new StringWriter();
        string manifest = Path.Combine(root, "scanned.json");
        Assert.Equal(Volund.Checking.CheckReport.ExitBroken, Program.Run(
            new[] { "release-guard", "--volund", plugin, "--scan", root, "--json", manifest }, new StringWriter(), error));
        Assert.Contains(stray, error.ToString());
        Assert.False(File.Exists(manifest));
    }

    [Theory]
    [InlineData("Volund")]
    [InlineData("Volund.Contracts")]
    [InlineData("Volund.Testing")]
    public void DistributedLibrariesPass(string name)
    {
        string project = name == "Volund.Testing" ? name : "Volund";
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", project, "bin", RegistryTests.Configuration, name + ".dll");
        Assert.Empty(AssemblyLoadGuard.Scan(dll));
    }

    [Fact]
    public void ReleaseGuardRefusesEveryFixtureMethodInEachPackageInput()
    {
        string refs = Path.Combine(RegistryTests.Managed, "..", "bepinex");
        byte[] fixture = Fixture.Compile("Volund", "LoadSites.cs", Array.Empty<string>(),
            Path.Combine(refs, "BepInEx.dll"), Path.Combine(refs, "0Harmony.dll"), Path.Combine(refs, "Mono.Cecil.dll"));
        using var image = new MemoryStream(fixture);
        using var module = ModuleDefinition.ReadModule(image);
        var sites = module.GetType("LoadSites").Methods.Select(m => m.FullName).ToList();
        Assert.NotEmpty(sites);

        string plugin = Fixture.FakeVolund();
        string kitInput = Fixture.FakeVolund();
        string kit = Path.Combine(Path.GetDirectoryName(kitInput), "Volund.Testing.dll");
        File.Move(kitInput, kit);
        string Contracts(string path) => Path.Combine(Path.GetDirectoryName(path), "Volund.Contracts.dll");
        foreach (string path in new[] { plugin, Contracts(plugin), kit, Contracts(kit) })
        {
            byte[] original = File.ReadAllBytes(path);
            File.WriteAllBytes(path, fixture);
            try
            {
                var error = new StringWriter();
                Assert.Equal(Volund.Checking.CheckReport.ExitBroken, Program.Run(
                    new[] { "release-guard", "--volund", plugin, "--testing", kit }, new StringWriter(), error));
                Assert.Contains("native module reference: fixture-native", error.ToString());
                foreach (string site in sites) Assert.Contains(path + " | " + site, error.ToString());
            }
            finally { File.WriteAllBytes(path, original); }
        }
    }
}

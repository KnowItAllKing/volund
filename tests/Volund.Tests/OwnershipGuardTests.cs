using Volund.Check;
using Volund.Registry;

namespace Volund.Tests;

public class OwnershipGuardTests
{
    [Fact]
    public void CoverageNamesAllThreeOwnershipTakingCallsAndKeepsQueriesLegal()
    {
        string dir = Directory.CreateTempSubdirectory("volund-ownership-").FullName;
        string game = Path.Combine(dir, "assembly_fakegame.dll");
        File.WriteAllBytes(game, Fixture.CompileSource("assembly_fakegame",
            "public class ZDO { public void SetOwner(long p) {} public void SetOwnerInternal(long p) {} public long GetOwner() => 0; }" +
            "public class ZNetView { public void ClaimOwnership() {} }", Array.Empty<string>()));
        string dll = Path.Combine(dir, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund",
            "class Caller { public long Run(ZDO o, ZNetView v) { o.SetOwner(2); o.SetOwnerInternal(2); v.ClaimOwnership(); return o.GetOwner(); } }",
            Array.Empty<string>(), game));
        var violations = Coverage.Scan(dll, FixtureDependencies.Catalog()).Where(v => v.Rule == "ownership-taking member").ToList();
        Assert.Equal(3, violations.Count);
        Assert.All(violations, v => Assert.Equal("Caller::Run", v.Where));
        Assert.Contains(violations, v => v.What.Contains("::SetOwner("));
        Assert.Contains(violations, v => v.What.Contains("::SetOwnerInternal("));
        Assert.Contains(violations, v => v.What.Contains("::ClaimOwnership("));
    }

    [Fact]
    public void BoundRecordOwnerCanOnlyBeReadByReown()
    {
        string dll = Path.Combine(Directory.CreateTempSubdirectory("volund-record-owner-").FullName, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund",
            "namespace Volund.Game { class RecordService { static readonly System.Action<object> Owner; " +
            "public void Reown(object handle) => Owner(handle); public void Elsewhere(object handle) => Owner(handle); } }",
            Array.Empty<string>()));
        var violation = Assert.Single(Coverage.Scan(dll, FixtureDependencies.Catalog()));
        Assert.Equal("Volund.Game.RecordService::Elsewhere", violation.Where);
        Assert.Equal("ownership-taking member", violation.Rule);
    }

    private static class OwnershipFixture
    {
        internal static readonly MethodDependency Write = Declare.Method("fixture.write", "Fixture for the ownership scan.",
            Fixture.GameAssembly, "ZDO", "SetOwner", Scope.Instance, "void", new[] { "long" },
            new[] { Need.Required(FixtureServices.Walk) });
    }

    [Fact]
    public void CoverageFindsARegistryBindingWithoutADirectGameCall()
    {
        var catalog = Catalog.Build(FixtureServices.All, typeof(OwnershipFixture));
        string dll = Path.Combine(Directory.CreateTempSubdirectory("volund-binding-").FullName, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund",
            "class OwnershipFixture { internal static readonly object Write = new object(); }" +
            "class Adapter { public object Bind() => OwnershipFixture.Write; }", Array.Empty<string>()));
        var violation = Assert.Single(Coverage.Scan(dll, catalog));
        Assert.Equal("Adapter::Bind", violation.Where);
        Assert.Equal("ownership-taking member", violation.Rule);
    }

    private static class RecordDependencies
    {
        internal static readonly MethodDependency Reown = Declare.Method("fixture.reown", "Fixture for the single allowed caller.",
            Fixture.GameAssembly, "ZDO", "SetOwner", Scope.Instance, "void", new[] { "long" },
            new[] { Need.Required(FixtureServices.Walk) });
    }

    [Fact]
    public void OnlyTheRecordServiceStaticConstructorMayLoadTheOwnershipBinding()
    {
        var catalog = Catalog.Build(FixtureServices.All, typeof(RecordDependencies));
        string dll = Path.Combine(Directory.CreateTempSubdirectory("volund-reown-").FullName, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund",
            "namespace Volund.Registry.Dependencies { class RecordDependencies { internal static readonly object Reown = new object(); } }" +
            "namespace Volund.Game { class RecordService { static readonly object Owner = Volund.Registry.Dependencies.RecordDependencies.Reown; " +
            "public object Again() => Volund.Registry.Dependencies.RecordDependencies.Reown; } " +
            "class Elsewhere { static readonly object Copy = Volund.Registry.Dependencies.RecordDependencies.Reown; } }",
            Array.Empty<string>()));
        var violations = Coverage.Scan(dll, catalog);
        Assert.Equal(new[] { "Volund.Game.Elsewhere::.cctor", "Volund.Game.RecordService::Again" }, violations.Select(v => v.Where).OrderBy(w => w, StringComparer.Ordinal));
        Assert.All(violations, v => Assert.Equal("ownership-taking member", v.Rule));
    }

    [Fact]
    public void TheBuiltLibraryHasExactlyOneOwnershipBindingAndOneReaderOfIt()
    {
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
        Assert.True(File.Exists(dll), $"{dll} is missing: build src/Volund first.");
        Assert.DoesNotContain(Coverage.Scan(dll, Catalog.Main), v => v.Rule == "ownership-taking member");
        var ownership = Catalog.Main.Entries.OfType<MethodDependency>()
            .Where(d => d.DeclaringType == "ZDO" && (d.Name == "SetOwner" || d.Name == "SetOwnerInternal") || d.DeclaringType == "ZNetView" && d.Name == "ClaimOwnership")
            .Select(d => d.Handle).ToList();
        Assert.Equal(new[] { "RecordDependencies.Reown" }, ownership);
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(dll);
        var loads = new List<(string Method, string Field)>();
        foreach (var type in module.GetTypes())
        foreach (var method in type.Methods.Where(m => m.HasBody))
        foreach (var i in method.Body.Instructions)
            if ((i.OpCode == Mono.Cecil.Cil.OpCodes.Ldsfld || i.OpCode == Mono.Cecil.Cil.OpCodes.Ldsflda) &&
                i.Operand is Mono.Cecil.FieldReference f && (f.Name == "Reown" && f.DeclaringType.Name == "RecordDependencies" ||
                f.Name == "Owner" && f.DeclaringType.FullName == "Volund.Game.RecordService"))
                loads.Add((method.FullName, f.DeclaringType.Name + "." + f.Name));
        Assert.Equal(new[]
        {
            ("System.Void Volund.Game.RecordService::.cctor()", "RecordDependencies.Reown"),
            ("System.Void Volund.Game.RecordService::Reown(System.Object)", "RecordService.Owner"),
        }, loads.OrderBy(l => l.Method, StringComparer.Ordinal).ThenBy(l => l.Field, StringComparer.Ordinal));
    }
}

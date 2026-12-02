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
    private static class SetterFixtures
    {
        private static Need[] Required => new[] { Need.Required(FixtureServices.Walk) };
        internal static readonly MethodDependency Storage = Declare.Method("fixture.storage", "Storage mutation.",
            "assembly_valheim", "ZDOExtraData", "ReleaseOwner", Scope.Static, "void", Array.Empty<string>(), Required);
        internal static readonly PropertyDependency Flag = Declare.Property("fixture.flag", "Writable property.",
            "assembly_valheim", "ZDO", "Owner", Scope.Instance, "bool", true, true, Required);
        internal static readonly MethodDependency Helper = Declare.Method("fixture.helper", "Indirect ownership helper.",
            "assembly_valheim", "Container", "Use", Scope.Instance, "void", Array.Empty<string>(), Required);
    }

    [Fact]
    public void ChecksUnusedSettersTwoLevelsOfHelpersOnEitherBuildAndNamedLookups()
    {
        string client = Directory.CreateTempSubdirectory("volund-coverage-client-").FullName;
        string server = Directory.CreateTempSubdirectory("volund-coverage-server-").FullName;
        string game = Path.Combine(server, "assembly_valheim.dll");
        const string setters = "public class ZDO { public bool Owner {get;set;} } " +
            "public class ZDOExtraData { public static void ReleaseOwner() {} } ";
        File.WriteAllBytes(Path.Combine(client, "assembly_valheim.dll"), Fixture.CompileSource("assembly_valheim", setters, Array.Empty<string>()));
        File.WriteAllBytes(game, Fixture.CompileSource("assembly_valheim", setters +
            "class Container { void Use() => Claim(); void Claim() => ZDOExtraData.ReleaseOwner(); }", Array.Empty<string>()));
        string dll = Path.Combine(server, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund",
            "class Reader { public object Find(string name) => typeof(ZDO).GetProperty(name); }", Array.Empty<string>(), game));
        var violations = Coverage.Scan(dll, Catalog.Build(FixtureServices.All, typeof(SetterFixtures)), client, server);
        Assert.Equal(new[] { "fixture.flag", "fixture.helper", "fixture.storage" },
            violations.Where(v => v.Rule == "ownership-taking declaration").Select(v => v.Declared).Order());
        Assert.Contains(violations, v => v.Where == "Reader::Find" && v.Rule.Contains("named lookup"));
    }
}

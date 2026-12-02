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
}

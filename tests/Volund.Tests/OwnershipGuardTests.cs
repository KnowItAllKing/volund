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
        var violations = Coverage.Scan(dll, FixtureDependencies.Catalog(), Fixture.CoverageGame, Fixture.CoverageGame).Where(v => v.Rule == "ownership-taking member").ToList();
        Assert.Equal(3, violations.Count);
        Assert.All(violations, v => Assert.Equal("Caller::Run", v.Where));
        Assert.Contains(violations, v => v.What.Contains("::SetOwner("));
        Assert.Contains(violations, v => v.What.Contains("::SetOwnerInternal("));
        Assert.Contains(violations, v => v.What.Contains("::ClaimOwnership("));
    }

    [Fact]
    public void EachBoundRecordOwnershipDelegateCanOnlyBeReadByItsOwnMethod()
    {
        string dll = Path.Combine(Directory.CreateTempSubdirectory("volund-record-owner-").FullName, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund",
            "namespace Volund.Game { class RecordService { static readonly System.Action<object> Owner, ReleaseFields; static readonly System.Func<object> NewObject; " +
            "public void Reown(object handle) => Owner(handle); public void ClearFields(object handle) => ReleaseFields(handle); public object Create() => NewObject(); " +
            "public void Elsewhere(object handle) => Owner(handle); public void Swapped(object handle) => ReleaseFields(handle); public object Copy() => NewObject(); } }",
            Array.Empty<string>()));
        var violations = Coverage.Scan(dll, FixtureDependencies.Catalog(), Fixture.CoverageGame, Fixture.CoverageGame);
        Assert.Equal(new[] { "Volund.Game.RecordService::Copy", "Volund.Game.RecordService::Elsewhere", "Volund.Game.RecordService::Swapped" },
            violations.Select(v => v.Where).OrderBy(w => w, StringComparer.Ordinal));
        Assert.All(violations, v => Assert.Equal("ownership-taking member", v.Rule));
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
        var violation = Assert.Single(Coverage.Scan(dll, catalog, Fixture.CoverageGame, Fixture.CoverageGame));
        Assert.Equal("Adapter::Bind", violation.Where);
        Assert.Equal("ownership-taking member", violation.Rule);
    }

    private static class RecordDependencies
    {
        internal static readonly MethodDependency Reown = Declare.Method("fixture.reown", "Fixture for the single allowed caller.",
            Fixture.GameAssembly, "ZDO", "SetOwner", Scope.Instance, "void", new[] { "long" },
            new[] { Need.Required(FixtureServices.Walk) });
        internal static readonly MethodDependency Other = Declare.Method("fixture.other-owner", "A second ownership binding.",
            Fixture.GameAssembly, "ZDO", "SetOwnerInternal", Scope.Instance, "void", new[] { "long" },
            new[] { Need.Required(FixtureServices.Walk) });
    }

    [Fact]
    public void OnlyTheRecordServiceStaticConstructorMayLoadOnlyItsOwnershipBinding()
    {
        var catalog = Catalog.Build(FixtureServices.All, typeof(RecordDependencies));
        string dll = Path.Combine(Directory.CreateTempSubdirectory("volund-reown-").FullName, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund",
            "namespace Volund.Registry.Dependencies { class RecordDependencies { internal static readonly object Reown = new object(), Other = new object(); } }" +
            "namespace Volund.Game { class RecordService { static readonly object Owner = Volund.Registry.Dependencies.RecordDependencies.Reown; " +
            "static readonly object Second = Volund.Registry.Dependencies.RecordDependencies.Other; " +
            "public object Again() => Volund.Registry.Dependencies.RecordDependencies.Reown; } " +
            "class Elsewhere { static readonly object Copy = Volund.Registry.Dependencies.RecordDependencies.Reown; } }",
            Array.Empty<string>()));
        var violations = Coverage.Scan(dll, catalog, Fixture.CoverageGame, Fixture.CoverageGame);
        Assert.Equal(new[]
        {
            ("Volund.Game.Elsewhere::.cctor", "RecordDependencies.Reown"),
            ("Volund.Game.RecordService::.cctor", "RecordDependencies.Other"),
            ("Volund.Game.RecordService::Again", "RecordDependencies.Reown"),
        }, violations.Select(v => (v.Where, v.What.Substring(v.What.LastIndexOf(' ') + 1).Replace("Volund.Registry.Dependencies.", "").Replace("::", ".")))
            .OrderBy(v => v.Item1, StringComparer.Ordinal));
        Assert.All(violations, v => Assert.Equal("ownership-taking member", v.Rule));
    }

    [Fact]
    public void TheBuiltLibraryHasExactlyOneOwnershipBindingAndOneReaderOfIt()
    {
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
        Assert.True(File.Exists(dll), $"{dll} is missing: build src/Volund first.");
        string server = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RegistryTests.Managed)), "server");
        Assert.DoesNotContain(Coverage.Scan(dll, Catalog.Main, RegistryTests.Managed, server), v => v.Rule.StartsWith("ownership-taking"));
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(dll);
        var loads = new List<(string Method, string Field)>();
        foreach (var type in module.GetTypes())
        foreach (var method in type.Methods.Where(m => m.HasBody))
        foreach (var i in method.Body.Instructions)
            if ((i.OpCode == Mono.Cecil.Cil.OpCodes.Ldsfld || i.OpCode == Mono.Cecil.Cil.OpCodes.Ldsflda) &&
                i.Operand is Mono.Cecil.FieldReference f &&
                (f.DeclaringType.Name == "RecordDependencies" && f.Name is "Reown" or "Create" or "ClearFields" ||
                f.DeclaringType.FullName == "Volund.Game.RecordService" && f.Name is "Owner" or "NewObject" or "ReleaseFields"))
                loads.Add((method.FullName, f.DeclaringType.Name + "." + f.Name));
        Assert.Equal(new[]
        {
            ("System.Object Volund.Game.RecordService::Create()", "RecordService.NewObject"),
            ("System.Void Volund.Game.RecordService::.cctor()", "RecordDependencies.ClearFields"),
            ("System.Void Volund.Game.RecordService::.cctor()", "RecordDependencies.Create"),
            ("System.Void Volund.Game.RecordService::.cctor()", "RecordDependencies.Reown"),
            ("System.Void Volund.Game.RecordService::ClearFields(System.Object)", "RecordService.ReleaseFields"),
            ("System.Void Volund.Game.RecordService::Reown(System.Object)", "RecordService.Owner"),
        }, loads.OrderBy(l => l.Method, StringComparer.Ordinal).ThenBy(l => l.Field, StringComparer.Ordinal));
    }

    private static class SetterFixtures
    {
        private static Need[] Required => new[] { Need.Required(FixtureServices.Walk) };
        internal static readonly MethodDependency RequestOwn = Declare.Method("fixture.request", "Claim helper.",
            "assembly_valheim", "ItemDrop", "RequestOwn", Scope.Instance, "void", Array.Empty<string>(), Required);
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
        Assert.Equal(new[] { "fixture.flag", "fixture.helper", "fixture.request", "fixture.storage" },
            violations.Where(v => v.Rule == "ownership-taking declaration").Select(v => v.Declared).Order());
        Assert.Contains(violations, v => v.Where == "Reader::Find" && v.Rule.Contains("named lookup"));
    }
    [Fact]
    public void NamedHarmonyAndExpressionLookupsAreInspectedWithoutInvokingTheMember()
    {
        string dir = Directory.CreateTempSubdirectory("volund-named-lookups-").FullName;
        string game = Path.Combine(dir, "assembly_valheim.dll");
        File.WriteAllBytes(game, Fixture.CompileSource("assembly_valheim", "public class ZDO {}", Array.Empty<string>()));
        string dll = Path.Combine(dir, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund", """
            using System;
            using System.Linq.Expressions;
            namespace HarmonyLib {
                public class AccessTools { public static object DeclaredMethod(Type t, string name) => null; }
                public class Traverse { public object Method(string name) => null; }
            }
            class Reader {
                public object Typed() => HarmonyLib.AccessTools.DeclaredMethod(typeof(ZDO), "SetOwner");
                public object Instance(HarmonyLib.Traverse target) => target.Method("ClaimOwnership");
                public object ExpressionOnly() => Expression.Property(Expression.Parameter(typeof(ZDO)), "Owner");
                public object Other(HarmonyLib.Traverse target) => target.Method("GetCount");
            }
            """, Array.Empty<string>(), game));
        var locations = Coverage.Scan(dll, FixtureDependencies.Catalog(), dir, dir).Select(v => v.Where).Order().ToArray();
        Assert.Equal(new[] { "Reader::ExpressionOnly", "Reader::Instance", "Reader::Typed" }, locations);
    }

    [Fact]
    public void PassingAnOwnershipBindingToAnOrdinaryMethodIsStillAUse()
    {
        string dll = Path.Combine(Directory.CreateTempSubdirectory("volund-binding-call-").FullName, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund", """
            class OwnershipFixture { internal static readonly object Write = new object(); }
            class Adapter { static object Hook(object item) => item; public object Bind() => Hook(OwnershipFixture.Write); }
            """, Array.Empty<string>()));
        var found = Coverage.Scan(dll, Catalog.Build(FixtureServices.All, typeof(OwnershipFixture)), Fixture.CoverageGame, Fixture.CoverageGame);
        Assert.Equal("ownership-taking member", Assert.Single(found).Rule);
    }

    [Fact]
    public void RegisteredPatchTargetDoesNotExcuseCallingTheSameBinding()
    {
        string dll = Path.Combine(Directory.CreateTempSubdirectory("volund-hook-target-").FullName, "Volund.dll");
        File.WriteAllBytes(dll, Fixture.CompileSource("Volund", """
            using System;
            using System.Reflection;
            namespace Volund.Registry { class Service {} class MethodDependency { public void Invoke() {} } }
            namespace Volund.Game {
                using Volund.Registry;
                class Hook {}
                static class Hooks { public static Hook Postfix(Service s, MethodDependency target, MethodInfo patch, int priority) => null; }
                class OwnershipFixture { internal static readonly MethodDependency Write = new MethodDependency(); }
                static class Lookalike { public static Hook Postfix(Service s, MethodDependency t, MethodInfo m, int p) => null; }
                static class Helper { public static void Run(Service s, MethodDependency t, MethodInfo m, int p) {} }
                class Reader {
                    public void OtherInstaller(Service s) {
                        MethodInfo method = typeof(Reader).GetMethod("Install");
                        Lookalike.Postfix(s, OwnershipFixture.Write, method, 400);
                    }
                    public void OtherCall(Service s) {
                        MethodInfo method = typeof(Reader).GetMethod("Install");
                        Helper.Run(s, OwnershipFixture.Write, method, 400);
                    }
                    public void Install(Service s) {
                        MethodInfo method = typeof(Reader).GetMethod("Install");
                        Hooks.Postfix(s, OwnershipFixture.Write, method, 400);
                    }
                    public void Call() { OwnershipFixture.Write.Invoke(); }
                    public Action Delegate() => OwnershipFixture.Write.Invoke;
                }
            }
            """, Array.Empty<string>()));
        var hits = Coverage.Scan(dll, Catalog.Build(FixtureServices.All, typeof(OwnershipFixture)), Fixture.CoverageGame, Fixture.CoverageGame);
        Assert.Equal(new[] { "Volund.Game.Reader::Call", "Volund.Game.Reader::Delegate",
            "Volund.Game.Reader::OtherCall", "Volund.Game.Reader::OtherInstaller" }, hits.Select(h => h.Where).Order());
    }

    [Theory]
    [InlineData("--assemblies")]
    [InlineData("--server-assemblies")]
    public void CoverageRequiresEachRoleAndItsGameAssembly(string missing)
    {
        var args = new List<string> { "coverage", "--volund", Fixture.FakeVolund(),
            missing == "--assemblies" ? "--server-assemblies" : "--assemblies", Fixture.CoverageGame };
        var error = new StringWriter();
        Assert.NotEqual(0, Program.Run(args.ToArray(), new StringWriter(), error, FixtureDependencies.Catalog()));
        Assert.Contains(missing + " <Managed dir> is required", error.ToString());
        args.Add(missing); args.Add(Directory.CreateTempSubdirectory("volund-empty-game-").FullName);
        error = new StringWriter();
        Assert.NotEqual(0, Program.Run(args.ToArray(), new StringWriter(), error, FixtureDependencies.Catalog()));
        Assert.Contains(missing + " needs assembly_valheim.dll", error.ToString());
    }
}

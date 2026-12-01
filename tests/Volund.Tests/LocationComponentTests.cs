using System.Reflection;
using Mono.Cecil;
using Volund.Check;
using Volund.Checking;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Tests;

[Collection(SerialState.Name)]
public class LocationComponentTests
{
    [Theory]
    [InlineData("LodFadeInOut", false)]
    [InlineData("SoftReferenceableAssets.ReferenceHolder", false)]
    [InlineData("SoftReferenceableAssets.ReferenceHolder", true)]
    public void LosingAnOptionalComponentDisablesOnlyItsAllowance(string missingType, bool missingAssembly)
    {
        var services = new[] { ServiceCatalog.Bodies, ServiceCatalog.LooseBodies, ServiceCatalog.SurfaceFootprints };
        var catalog = Catalog.Build(services, typeof(LocationComponents));
        var entries = catalog.Entries.Cast<TypeDependency>().ToArray();
        var missing = entries.Single(t => t.DeclaringType == missingType);
        var other = entries.Single(t => t != missing);
        var warnings = new List<string>();
        var info = new List<string>();
        var check = new SelfCheck(catalog, info.Add, warnings.Add);
        var dir = Directory.CreateTempSubdirectory("volund-location-");
        try
        {
            var loaded = new Dictionary<TypeDependency, Assembly>();
            Assembly Build(TypeDependency entry, string source)
            {
                var bytes = Fixture.CompileSource(entry.Assembly, source, Array.Empty<string>());
                File.WriteAllBytes(Path.Combine(dir.FullName, entry.Assembly + ".dll"), bytes);
                return Assembly.Load(bytes);
            }
            loaded[LocationComponents.LodFade] = Build(LocationComponents.LodFade,
                "public class LodFadeInOut {} public class MovingPart : LodFadeInOut {}");
            loaded[LocationComponents.AssetHolder] = Build(LocationComponents.AssetHolder,
                "namespace SoftReferenceableAssets { public class ReferenceHolder {} }");
            var original = loaded[missing].GetType(missingType, true);
            var stillPresent = loaded[other].GetType(other.DeclaringType, true);
            check.Run(new ReflectionView(new[] { loaded[LocationComponents.LodFade] }), new GameIdentity());
            Assert.Equal(EntryOutcome.Deferred, check.ResultFor(LocationComponents.AssetHolder).Outcome);
            Assert.True(LocationComponents.Allows(loaded[LocationComponents.LodFade].GetType(LocationComponents.LodFade.DeclaringType, true)));
            Assert.All(check.Report.Services, s => Assert.Equal(ServiceState.Available, s.State));
            check.Log("plugin start");
            check.CompleteWorldTypes(new ReflectionView(loaded.Values), inspectingLocation: true);
            check.CompleteWorldTypes(new ReflectionView(loaded.Values), inspectingLocation: false);
            check.Log();
            Assert.Equal(new[]
            {
                "Volund: body.location-lod-fade resolved at plugin start (LodFadeInOut).",
                "Volund: body.location-asset-holder resolved at first location inspection (SoftReferenceableAssets.ReferenceHolder)."
            }, info.Where(line => line.Contains(" resolved at ")));
            Assert.True(LocationComponents.Allows(original));
            Assert.True(LocationComponents.Allows(stillPresent));
            Assert.False(LocationComponents.Allows(loaded[LocationComponents.LodFade].GetType("MovingPart", true)));

            if (missingAssembly)
            {
                loaded.Remove(missing);
                File.Delete(Path.Combine(dir.FullName, missing.Assembly + ".dll"));
            }
            else loaded[missing] = Build(missing, $"namespace Moved {{ public class {missingType.Split('.').Last()} {{}} }}");

            // The asset assembly can arrive at world load even if the type inside it has been renamed.
            check.Run(new ReflectionView(new[] { loaded[LocationComponents.LodFade] }), new GameIdentity());
            Assert.Equal(EntryOutcome.Deferred, check.ResultFor(LocationComponents.AssetHolder).Outcome);
            info.Clear();
            check.Log("plugin start");
            check.CompleteWorldTypes(new ReflectionView(loaded.Values), inspectingLocation: false);
            string point = other == LocationComponents.AssetHolder ? "first world probe" : "plugin start";
            Assert.Equal($"Volund: {other.Id} resolved at {point} ({other.DeclaringType}).",
                Assert.Single(info, line => line.Contains(" resolved at ")));
            Assert.Empty(check.PendingTypes);
            check.Log();
            Assert.False(LocationComponents.Allows(original));
            Assert.True(LocationComponents.Allows(stillPresent));
            Assert.Contains(warnings, w => w.Contains(missing.Id) && w.Contains(missingType));
            using var files = new CecilView(dir.FullName);
            var offline = OfflineChecker.Run(catalog, files, null, null);
            Assert.Empty(check.ResultFor(missing).Candidates);
            if (!missingAssembly)
                Assert.Contains("type Moved." + missingType.Split('.').Last(), offline.Results.Single(r => r.Entry == missing).Candidates);
            foreach (var report in new[] { check.Report, offline })
            {
                var failure = Assert.Single(report.Results, r => r.IsFailure);
                Assert.Equal(EntryOutcome.Missing, failure.Outcome);
                Assert.Same(missing, failure.Entry);
                Assert.Equal(EntryOutcome.Ok, report.Results.Single(r => r.Entry == other).Outcome);
                Assert.All(report.Services, s => Assert.Equal(ServiceState.Degraded, s.State));
            }
        }
        finally
        {
            foreach (var t in entries) t.Resolved = null;
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void MissingTypeAtFirstInspectionReportsOnceAndNotifiesOnlyOnTheNextFrame()
    {
        var services = new[] { ServiceCatalog.Bodies, ServiceCatalog.LooseBodies, ServiceCatalog.SurfaceFootprints };
        var catalog = Catalog.Build(services, typeof(LocationComponents));
        ServiceStates.Reset(services.Select(s => s.Id));
        var warnings = new List<string>();
        var check = new SelfCheck(catalog, _ => { }, warnings.Add);
        var game = Assembly.Load(Fixture.CompileSource(LocationComponents.LodFade.Assembly, "public class LodFadeInOut {}", Array.Empty<string>()));
        var view = new ReflectionView(new[] { game });
        check.Run(view, null);
        var seen = new List<ServiceStatus>();
        Api.StatusChanged += seen.Add;
        try
        {
            var guard = Volund.Control.Callbacks.Guard;
            guard.Enter();
            try
            {
                check.CompleteWorldTypes(view, inspectingLocation: true);
                Assert.Empty(seen);
            }
            finally { guard.Exit(); }
            Assert.Empty(seen);
            Assert.All(services, s => Assert.Equal(ServiceState.Degraded, Api.GetState(s.Id)));
            Assert.Null(LocationComponents.AssetHolder.Resolved);
            Assert.Single(warnings, line => line.StartsWith("Volund: body.location-asset-holder missing "));
            var firstWarnings = warnings.ToArray();
            check.Log();
            Assert.Equal(firstWarnings, warnings);

            ServiceStates.Deliver();
            Assert.Equal(services.Select(s => s.Id).Order(), seen.Select(s => s.Service).Order());
            ServiceStates.Deliver();
            Assert.Equal(services.Length, seen.Count);

            // A later probe failure in the same services must not repeat the earlier entry in their warnings.
            warnings.Clear();
            check.ApplyProbe(new[] { new EntryResult(LocationComponents.LodFade, EntryOutcome.Missing) });
            check.Log();
            Assert.Contains(warnings, line => line.Contains(LocationComponents.LodFade.Id));
            Assert.DoesNotContain(warnings, line => line.Contains(LocationComponents.AssetHolder.Id));
            ServiceStates.Deliver();
        }
        finally
        {
            Api.StatusChanged -= seen.Add;
            LocationComponents.LodFade.Resolved = null;
        }
    }

    private static class OtherTypes
    {
        internal static readonly TypeDependency Optional = Declare.Type("test.other-type", "Test a non-location optional type.",
            "OtherAssembly", "OtherType", new[] { Need.Optional(ServiceCatalog.Bodies) });
    }

    [Fact]
    public void AnUnrelatedOptionalTypeDoesNotWaitForWorldGeometry()
    {
        var catalog = Catalog.Build(new[] { ServiceCatalog.Bodies }, typeof(OtherTypes));
        var check = new SelfCheck(catalog, null, null);
        check.Run(new ReflectionView(Array.Empty<Assembly>()), null);
        Assert.Equal(EntryOutcome.Missing, check.ResultFor(OtherTypes.Optional).Outcome);
        Assert.Empty(check.PendingTypes);
    }

    [Fact]
    public void FirstInspectionLeavesTheFileAloneUntilUpdateOrShutdownFlushesOnce()
    {
        var services = new[] { ServiceCatalog.Bodies, ServiceCatalog.LooseBodies, ServiceCatalog.SurfaceFootprints };
        var catalog = Catalog.Build(services, typeof(LocationComponents));
        var dir = Directory.CreateTempSubdirectory();
        string path = Path.Combine(dir.FullName, "selfcheck.json");
        try
        {
            var check = new SelfCheck(catalog, null, null) { ReportPath = path };
            var view = new ReflectionView(Array.Empty<Assembly>());
            check.Run(view, null);
            string pending = File.ReadAllText(path);
            check.CompleteWorldTypes(view, inspectingLocation: true);
            Assert.Equal(EntryOutcome.Missing, check.ResultFor(LocationComponents.AssetHolder).Outcome);
            Assert.Equal(pending, File.ReadAllText(path));
            check.FlushPendingWrite();
            Assert.NotEqual(pending, File.ReadAllText(path));
            Assert.Equal(check.Report.ToJson(), File.ReadAllText(path));

            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
            var written = File.GetLastWriteTimeUtc(path);
            check.FlushPendingWrite();
            Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FixedSurfaceHasNoCompiledReferenceToEitherOptionalType()
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll"));
        Assert.DoesNotContain(module.AssemblyReferences, a => a.Name == LocationComponents.AssetHolder.Assembly);
        Assert.DoesNotContain(module.GetTypeReferences(), t =>
            t.FullName == LocationComponents.LodFade.DeclaringType || t.FullName == LocationComponents.AssetHolder.DeclaringType);
    }
}

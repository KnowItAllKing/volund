using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Volund.Registry;

namespace Volund.Tests
{
    /// <summary>Compiles the fixture sources into assemblies on disk (for Cecil) and in memory (for reflection).</summary>
    internal static class Fixture
    {
        /// <summary>The fake game's assembly name. Starts with "assembly_" so the coverage check treats it as game code.</summary>
        internal const string GameAssembly = "assembly_fakegame";

        private static readonly ConcurrentDictionary<string, string> s_dirs = new ConcurrentDictionary<string, string>();

        private static IEnumerable<MetadataReference> Framework() =>
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) == "netstandard.dll" || Path.GetFileName(p) == "mscorlib.dll")
            .Select(p => MetadataReference.CreateFromFile(p));

        internal static byte[] Compile(string assemblyName, string sourceFile, IEnumerable<string> symbols, params string[] referencePaths) =>
            CompileSource(assemblyName, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", sourceFile)), symbols, referencePaths);

        /// <summary>Compiles C# source text into an assembly image.</summary>
        internal static byte[] CompileSource(string assemblyName, string source, IEnumerable<string> symbols, params string[] referencePaths)
        {
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: symbols));
            var compilation = CSharpCompilation.Create(assemblyName, new[] { tree },
                Framework().Concat(referencePaths.Select(p => MetadataReference.CreateFromFile(p))),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
            using var ms = new MemoryStream();
            var result = compilation.Emit(ms);
            if (!result.Success)
                throw new InvalidOperationException("Fixture compile failed:\n" + string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
            return ms.ToArray();
        }

        /// <summary>
        /// A folder holding the fake game compiled with the given symbols, as <c>assembly_fakegame.dll</c>, the way a
        /// game's Managed folder holds the real one. Cached per symbol set.
        /// </summary>
        internal static string GameDir(params string[] symbols)
        {
            string key = string.Join(",", symbols.OrderBy(s => s));
            return s_dirs.GetOrAdd(key, _ =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, GameAssembly + ".dll"), Compile(GameAssembly, "FakeGame.cs", symbols));
                return dir;
            });
        }

        private static readonly Lazy<string> coverageGame = new(() =>
        {
            string folder = Directory.CreateTempSubdirectory("volund-coverage-").FullName;
            File.WriteAllBytes(Path.Combine(folder, "assembly_valheim.dll"), CompileSource("assembly_valheim", "", Array.Empty<string>()));
            return folder;
        });
        internal static string CoverageGame => coverageGame.Value;

        internal static string GamePath(params string[] symbols) => Path.Combine(GameDir(symbols), GameAssembly + ".dll");

        /// <summary>The fake game loaded for reflection in its own load context, as the running game would be.</summary>
        internal static Assembly LoadGame(params string[] symbols)
        {
            var context = new AssemblyLoadContext("fakegame-" + Guid.NewGuid().ToString("N"), isCollectible: true);
            using var fs = File.OpenRead(GamePath(symbols));
            return context.LoadFromStream(fs);
        }

        /// <summary>A fake Volund build referencing the fake game, written to disk.</summary>
        internal static string FakeVolund(params string[] symbols)
        {
            string dir = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "Volund.dll");
            File.WriteAllBytes(Path.Combine(dir, "Volund.Contracts.dll"), CompileSource("Volund.Contracts", "", Array.Empty<string>()));
            File.WriteAllBytes(path, Compile("Volund", "FakeVolund.cs", symbols, GamePath()));
            return path;
        }
    }

    /// <summary>Services of the fixture registry.</summary>
    internal static class FixtureServices
    {
        internal static readonly Service Walk = new Service("walk", "Walking replacement.");
        internal static readonly Service Push = new Service("push", "Pushing.");
        internal static readonly Service Extra = new Service("extra", "Something unrelated.");
        internal static readonly IReadOnlyList<Service> All = new[] { Walk, Push, Extra };
    }

    /// <summary>The fixture registry: what a library built on the fake game would declare.</summary>
    internal static class FixtureDependencies
    {
        private const string Game = Fixture.GameAssembly;

        internal static readonly MethodDependency UpdateWalking = Declare.Method("character.update-walking", "Replaced for walking.",
            Game, "Character", "UpdateWalking", Scope.Instance, "void", new[] { "float" }, new[] { Need.Required(FixtureServices.Walk) });

        internal static readonly MethodDependency ApplyGroundForce = Declare.Method("character.apply-ground-force", "Drift is added here.",
            Game, "Character", "ApplyGroundForce", Scope.Instance, "void", new[] { "ref UnityEngine.Vector3", "UnityEngine.Vector3" },
            new[] { Need.Required(FixtureServices.Walk), Need.Required(FixtureServices.Push) });

        internal static readonly FieldDependency Speed = Declare.Field("character.speed", "Read by the pusher.",
            Game, "Character", "m_speed", Scope.Instance, "float", new[] { Need.Required(FixtureServices.Push) });

        internal static readonly FieldDependency MoveDir = Declare.Field("character.move-dir", "Steering input.",
            Game, "Character", "m_moveDir", Scope.Instance, "UnityEngine.Vector3", new[] { Need.Optional(FixtureServices.Walk) });

        internal static readonly PropertyDependency Count = Declare.Property("character.count", "Counted.",
            Game, "Character", "Count", Scope.Instance, "int", get: true, set: true, new[] { Need.Required(FixtureServices.Extra) });

        internal static readonly MethodDependency IsReady = Declare.Method("character.is-ready", "Gate.",
            Game, "Character", "IsReady", Scope.Static, "bool", new string[0], new[] { Need.Required(FixtureServices.Extra) });

        internal static readonly NamedKeyDependency Forward = Declare.AnimatorParameter("animator.forward-speed", "Pose.",
            "forward_speed", AnimatorParameterType.Float, Game, "Character", new[] { Need.Optional(FixtureServices.Walk) });

        internal static readonly NamedKeyDependency Rock = Declare.Prefab("prefab.rock", "Spawned.",
            "Rock", new[] { Need.Optional(FixtureServices.Extra) });

        internal static readonly AssumptionDependency WalkOnce = Declare.Assumption("walk.assume.once", "Drift once.",
            "UpdateWalking runs once per tick.", "fixture.walk-once", new Dependency[] { UpdateWalking }, new[] { Need.Required(FixtureServices.Walk) });

        internal static Catalog Catalog() => Registry.Catalog.Build(FixtureServices.All, typeof(FixtureDependencies));
    }
}

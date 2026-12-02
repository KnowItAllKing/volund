using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json.Nodes;
using Xunit.Sdk;

namespace Volund.Tests;

/// <summary>
/// Whether the client references in <c>VolundRefs/game</c> are the dedicated server's build. CI can download only the
/// server, so it puts the server build in both <c>game</c> and <c>server</c>. A test that needs the genuine client build
/// skips in that one situation, identified by module identity: the MVID of <c>game/assembly_valheim.dll</c> equals the
/// one the committed server baseline records. Any other client build runs the test, so a missing or wrong client build
/// fails instead of skipping. The server references are never optional: tests that need them fail when they are missing.
/// </summary>
internal static class ClientBuild
{
    private static readonly Lazy<string> s_skipReason = new(Detect);

    /// <summary>Null when <c>game/</c> is not the server build; otherwise why the test cannot run and what to configure.</summary>
    internal static string SkipReason => s_skipReason.Value;

    internal static string GameModule => Path.Combine(RegistryTests.Managed, "assembly_valheim.dll");
    internal static string Registry => Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "Registry");

    private static string Detect() => Decide(GameModule, ModuleId(GameModule),
        RecordedId(Path.Combine(Registry, "baseline.server.json")), RecordedId(Path.Combine(Registry, "baseline.json")));

    /// <summary>The skip decision: skip only when <paramref name="current"/> is the recorded server build.</summary>
    internal static string Decide(string game, Guid? current, Guid? server, Guid? client)
    {
        if (current == null || current != server) return null;
        return $"Needs the Valheim client build, but {game} is the dedicated server build (MVID {server}, recorded in " +
            $"baseline.server.json). Point VolundRefs/game at the client's valheim_Data/Managed (the build recorded in " +
            $"baseline.json, MVID {client}) to run this test.";
    }

    internal static Guid? ModuleId(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
    }

    internal static Guid? RecordedId(string baseline)
    {
        if (!File.Exists(baseline)) return null;
        var module = JsonNode.Parse(File.ReadAllText(baseline))?["game"]?["assemblies"]?.AsArray()
            .FirstOrDefault(a => (string)a?["name"] == "assembly_valheim");
        return Guid.TryParse((string)module?["mvid"], out Guid id) ? id : null;
    }
}

/// <summary>A fact that needs the genuine client build in <c>VolundRefs/game</c>; it skips when that is the server build.</summary>
public sealed class ClientBuildFactAttribute : FactAttribute
{
    public ClientBuildFactAttribute() => Skip = ClientBuild.SkipReason;
}

/// <summary>
/// One theory row that reads <c>VolundRefs/game</c> as the client build, like <see cref="InlineDataAttribute"/>; the row
/// skips when that folder is the server build. Rows for the server build stay <see cref="InlineDataAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class ClientBuildDataAttribute : DataAttribute
{
    private readonly object[] _data;

    public ClientBuildDataAttribute(params object[] data)
    {
        _data = data;
        Skip = ClientBuild.SkipReason;
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => new[] { _data };
}

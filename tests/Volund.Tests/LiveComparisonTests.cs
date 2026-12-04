using System.Text.Json.Nodes;
using Volund.Check;

namespace Volund.Tests;

public class LiveComparisonTests
{
    [Theory]
    [InlineData("client", "client", true)]
    [InlineData("host", "client", true)]
    [InlineData("dedicated server", "server", true)]
    [InlineData("client", "server", false)]
    [InlineData("dedicated server", "client", false)]
    [InlineData("unrecognized", "client", false)]
    [InlineData("client", "missing", false)]
    [InlineData("client", "changed", false)]
    [InlineData("client", "duplicate", false)]
    public void ComparesExactModuleSetForReportedRole(string role, string build, bool matches)
    {
        var baseline = JsonNode.Parse(File.ReadAllText(Program.DefaultBaseline(build == "server" ? "server" : "client")));
        var assemblies = baseline["game"]["assemblies"].AsArray();
        if (build == "missing") assemblies.RemoveAt(0);
        if (build == "changed") assemblies[0]["mvid"] = Guid.NewGuid().ToString();
        if (build == "duplicate") assemblies.Add(assemblies[0].DeepClone());
        var report = new JsonObject { ["mode"] = "runtime", ["role"] = role, ["game"] = baseline["game"].DeepClone() };
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, report.ToJsonString());
            Assert.Equal(matches ? 0 : 1, Program.Run(new[] { "compare-live", "--report", path }, new StringWriter(), new StringWriter()));
        }
        finally { File.Delete(path); }
    }
}

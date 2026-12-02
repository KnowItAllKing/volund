using System.Text.Json;
using Volund.Check;
using Volund.Checking;

namespace Volund.Tests
{
    /// <summary>The offline checker against the fixture game variants: classification, JSON and exit code.</summary>
    [Collection(SerialState.Name)]
    public class OfflineCheckerTests
    {
        private sealed class Outcome
        {
            public int Exit;
            public string Text;
            public string Error;
            public JsonElement Json;

            public JsonElement Entry(string id) => Json.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
            public string Status(string id) => Entry(id).GetProperty("status").GetString();

            public string ServiceState(string id) =>
                Json.GetProperty("services").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id).GetProperty("state").GetString();

            public string[] Strings(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()).ToArray();
        }

        /// <summary>A baseline blessed from the matching fixture, shared by all variant runs.</summary>
        private static readonly Lazy<string> s_baseline = new Lazy<string>(() =>
        {
            string path = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "baseline.json");
            int exit = Program.Run(new[] { "check", "--assemblies", Fixture.GameDir(), "--baseline", path, "--update-baseline", "--quiet" },
                new StringWriter(), new StringWriter(), FixtureDependencies.Catalog());
            Assert.Equal(0, exit);
            return path;
        });

        private static Outcome Check(params string[] symbols) => CheckWith(s_baseline.Value, symbols);

        private static Outcome CheckWith(string baseline, params string[] symbols)
        {
            string json = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "report.json");
            var output = new StringWriter();
            var error = new StringWriter();
            int exit = Program.Run(new[] { "check", "--assemblies", Fixture.GameDir(symbols), "--baseline", baseline, "--json", json },
                output, error, FixtureDependencies.Catalog());
            return new Outcome { Exit = exit, Text = output.ToString(), Error = error.ToString(), Json = JsonDocument.Parse(File.ReadAllText(json)).RootElement };
        }

        internal static string FixtureBaseline => s_baseline.Value;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BodyPresenceChangesRequireReview(bool previouslyNative)
        {
            string path = s_baseline.Value;
            if (previouslyNative)
            {
                path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "baseline.json");
                Assert.Equal(0, Program.Run(new[] { "check", "--assemblies", Fixture.GameDir("NO_BODY"),
                    "--baseline", path, "--update-baseline" }, new StringWriter(), new StringWriter(), FixtureDependencies.Catalog()));
                Assert.Null(Baseline.Load(path).Methods["character.update-walking"]);
            }
            var check = CheckWith(path, previouslyNative ? Array.Empty<string>() : new[] { "NO_BODY" });
            Assert.Equal(CheckReport.ExitBodyChanged, check.Exit);
            Assert.Equal("changed", check.Entry("character.update-walking").GetProperty("body").GetProperty("status").GetString());
        }

        [Fact]
        public void RoleSelectsItsOwnBaseline()
        {
            Assert.EndsWith("/baseline.json", Program.DefaultBaseline());
            Assert.EndsWith("/baseline.server.json", Program.DefaultBaseline("server"));
            Assert.Equal(Program.DefaultBaseline(), Program.DefaultBaseline("client"));
        }

        [Theory]
        [InlineData("reviewed", 0)]
        [InlineData("unknown", 3)]
        [InlineData("stale-hash", 3)]
        [InlineData("vanished", 0)]
        public void ServerChecksReviewedPairsEvenAgainstABlessedServer(string scenario, int expected)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            File.Copy(FixtureBaseline, Path.Combine(dir, "baseline.json"));
            string server = Path.Combine(dir, "baseline.server.json");
            string managed = scenario == "vanished" ? Fixture.GameDir() : Fixture.GameDir("BODY_CHANGED");
            using var view = new CecilView(managed);
            var catalog = FixtureDependencies.Catalog();
            var actual = OfflineChecker.MakeBaseline(OfflineChecker.Run(catalog, view, null, null));
            actual.Save(server);
            const string id = "character.update-walking";
            var row = new { id, client = Baseline.Load(FixtureBaseline).Methods[id].Hash,
                server = scenario is "stale-hash" or "vanished" ? new string('0', 64) : actual.Methods[id].Hash,
                reason = "Fixture compile", reviewDate = "2026-12-01" };
            File.WriteAllText(Path.Combine(dir, "baseline.divergence.json"),
                scenario == "unknown" ? "[]" : JsonSerializer.Serialize(new[] { row }));
            var output = new StringWriter();
            Assert.Equal(expected, Program.Run(new[] { "check", "--role", "server", "--baseline", server,
                "--assemblies", managed }, output, new StringWriter(), catalog));
            if (scenario == "vanished") Assert.Contains("Remove vanished divergence " + id, output.ToString());
        }

        [Fact]
        public void MatchingGameIsOkWithExitZero()
        {
            Outcome o = Check();
            Assert.Equal(CheckReport.ExitOk, o.Exit);
            Assert.Equal("ok", o.Json.GetProperty("verdict").GetString());
            Assert.Equal(0, o.Json.GetProperty("exitCode").GetInt32());
            foreach (string id in new[] { "character.update-walking", "character.apply-ground-force", "character.speed", "character.move-dir", "character.count", "character.is-ready", "animator.forward-speed" })
                Assert.Equal("ok", o.Status(id));
            Assert.Equal("unverifiable-offline", o.Status("prefab.rock"));
            Assert.Equal("unverifiable-offline", o.Status("walk.assume.once"));
            Assert.Equal("fixture.walk-once", o.Entry("walk.assume.once").GetProperty("scenario").GetString());
            Assert.Equal("unchanged", o.Entry("character.update-walking").GetProperty("body").GetProperty("status").GetString());
            foreach (string s in new[] { "walk", "push", "extra" }) Assert.Equal("available", o.ServiceState(s));
            Assert.Equal("9.8.7", o.Json.GetProperty("game").GetProperty("version").GetString());
            Assert.Empty(o.Json.GetProperty("rechecks").EnumerateArray());
            Assert.StartsWith("volund-check ok", o.Text);
        }

        [Fact]
        public void RemovedMethodIsMissingAndDisablesOnlyItsService()
        {
            Outcome o = Check("METHOD_REMOVED");
            Assert.Equal(CheckReport.ExitBroken, o.Exit);
            JsonElement e = o.Entry("character.update-walking");
            Assert.Equal("missing", e.GetProperty("status").GetString());
            Assert.Contains("No method named 'UpdateWalking'", e.GetProperty("detail").GetString());
            Assert.Equal(JsonValueKind.Null, e.GetProperty("found").ValueKind);
            Assert.Contains("FixtureDependencies.UpdateWalking", e.GetProperty("handle").GetString());
            Assert.Matches(@"^tests/Volund\.Tests/Fixture\.cs:\d+$", e.GetProperty("declaredAt").GetString());
            Assert.NotNull(e.GetProperty("fix").GetString());
            Assert.Equal("disabled", o.ServiceState("walk"));
            Assert.Equal("available", o.ServiceState("push"));
            Assert.Equal("available", o.ServiceState("extra"));
            Assert.Equal(new[] { "walk" }, o.Strings(o.Json.GetProperty("summary"), "disabledServices"));
            JsonElement recheck = Assert.Single(o.Json.GetProperty("rechecks").EnumerateArray());
            Assert.Equal("fixture.walk-once", recheck.GetProperty("scenario").GetString());
            Assert.Contains("MISSING character.update-walking", o.Text);
        }

        [Fact]
        public void ChangedParameterListIsChangedWithExpectedAndFound()
        {
            Outcome o = Check("PARAMS_CHANGED");
            Assert.Equal(CheckReport.ExitBroken, o.Exit);
            JsonElement e = o.Entry("character.apply-ground-force");
            Assert.Equal("changed", e.GetProperty("status").GetString());
            Assert.Equal("instance void ApplyGroundForce(ref UnityEngine.Vector3, UnityEngine.Vector3)", e.GetProperty("expected").GetString());
            Assert.Equal("instance void ApplyGroundForce(ref UnityEngine.Vector3, UnityEngine.Vector3, float)", e.GetProperty("found").GetString());
            Assert.Single(o.Strings(e, "candidates"));
            // Required by both walk and push: both disabled; extra untouched.
            Assert.Equal("disabled", o.ServiceState("walk"));
            Assert.Equal("disabled", o.ServiceState("push"));
            Assert.Equal("available", o.ServiceState("extra"));
            Assert.Equal("ok", o.Status("character.update-walking"));
        }

        [Fact]
        public void ChangedFieldTypeIsChanged()
        {
            Outcome o = Check("FIELD_TYPE_CHANGED");
            Assert.Equal(CheckReport.ExitBroken, o.Exit);
            JsonElement e = o.Entry("character.speed");
            Assert.Equal("changed", e.GetProperty("status").GetString());
            Assert.Equal("instance float m_speed", e.GetProperty("expected").GetString());
            Assert.Equal("instance double m_speed", e.GetProperty("found").GetString());
            Assert.Contains("changed type", e.GetProperty("detail").GetString());
            Assert.Equal("disabled", o.ServiceState("push"));
            Assert.Equal("available", o.ServiceState("walk"));
            Assert.Equal("available", o.ServiceState("extra"));
        }

        [Fact]
        public void ChangedBodyOnlyIsAWarningWithItsOwnExitCode()
        {
            Outcome o = Check("BODY_CHANGED");
            Assert.Equal(CheckReport.ExitBodyChanged, o.Exit);
            Assert.Equal("review", o.Json.GetProperty("verdict").GetString());
            JsonElement e = o.Entry("character.update-walking");
            Assert.Equal("ok", e.GetProperty("status").GetString());
            JsonElement body = e.GetProperty("body");
            Assert.Equal("changed", body.GetProperty("status").GetString());
            Assert.NotEqual(body.GetProperty("baselineHash").GetString(), body.GetProperty("currentHash").GetString());
            Assert.Contains("call Character.IsReady()", o.Strings(body, "referencesAdded"));
            Assert.Equal("unchanged", o.Entry("character.apply-ground-force").GetProperty("body").GetProperty("status").GetString());
            Assert.Equal(1, o.Json.GetProperty("summary").GetProperty("bodyChanged").GetInt32());
            Assert.Equal(new[] { "walk" }, o.Strings(o.Json.GetProperty("summary"), "servicesToReview"));
            foreach (string s in new[] { "walk", "push", "extra" }) Assert.Equal("available", o.ServiceState(s));
            JsonElement recheck = Assert.Single(o.Json.GetProperty("rechecks").EnumerateArray());
            Assert.Contains("character.update-walking body changed", o.Strings(recheck, "because"));
            Assert.Contains("BODY CHANGED character.update-walking", o.Text);
        }

        [Fact]
        public void RemovedLandmarkStringDegradesTheOptionalUser()
        {
            Outcome o = Check("LANDMARK_REMOVED");
            Assert.Equal(CheckReport.ExitBroken, o.Exit);
            Assert.Equal("missing", o.Status("animator.forward-speed"));
            Assert.Equal("degraded", o.ServiceState("walk"));
            Assert.Equal(new[] { "walk" }, o.Strings(o.Json.GetProperty("summary"), "degradedServices"));
        }

        [Fact]
        public void MissingBaselineReportsNoBaselineButExitsZero()
        {
            Outcome o = CheckWith(Path.Combine(Path.GetTempPath(), "volund-tests", "does-not-exist.json"));
            Assert.Equal(CheckReport.ExitOk, o.Exit);
            Assert.Equal("no-baseline", o.Entry("character.update-walking").GetProperty("body").GetProperty("status").GetString());
            Assert.False(o.Json.GetProperty("baseline").GetProperty("present").GetBoolean());
        }

        [Fact]
        public void UpdateBaselineIsRefusedWhileBroken()
        {
            string path = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "baseline.json");
            var error = new StringWriter();
            int exit = Program.Run(new[] { "check", "--assemblies", Fixture.GameDir("METHOD_REMOVED"), "--baseline", path, "--update-baseline", "--quiet" },
                new StringWriter(), error, FixtureDependencies.Catalog());
            Assert.Equal(CheckReport.ExitBroken, exit);
            Assert.False(File.Exists(path));
            Assert.Contains("refusing to update the baseline", error.ToString());
        }

        [Fact]
        public void UsageErrorsExitTwo()
        {
            Assert.Equal(CheckReport.ExitUsage, Program.Run(new[] { "check" }, new StringWriter(), new StringWriter(), FixtureDependencies.Catalog()));
            Assert.Equal(CheckReport.ExitUsage, Program.Run(new[] { "check", "--assemblies", "/nonexistent/dir" }, new StringWriter(), new StringWriter(), FixtureDependencies.Catalog()));
            Assert.Equal(CheckReport.ExitUsage, Program.Run(new[] { "frobnicate" }, new StringWriter(), new StringWriter(), FixtureDependencies.Catalog()));
            Assert.Equal(CheckReport.ExitUsage, Program.Run(new[] { "check", "--bogus" }, new StringWriter(), new StringWriter(), FixtureDependencies.Catalog()));
        }

        [Fact]
        public void AMissingAssemblyMakesEveryMemberEntryMissing()
        {
            string empty = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(empty);
            string json = Path.Combine(empty, "r.json");
            int exit = Program.Run(new[] { "check", "--assemblies", empty, "--baseline", s_baseline.Value, "--json", json }, new StringWriter(), new StringWriter(), FixtureDependencies.Catalog());
            Assert.Equal(CheckReport.ExitBroken, exit);
            JsonElement e = JsonDocument.Parse(File.ReadAllText(json)).RootElement.GetProperty("entries").EnumerateArray().First();
            Assert.Equal("missing", e.GetProperty("status").GetString());
            Assert.Contains("is not present", e.GetProperty("detail").GetString());
        }
    }
}

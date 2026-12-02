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
        [InlineData("stale-client-hash", 3)]
        [InlineData("client-missing", 3)]
        [InlineData("update-unreviewed", 3)]
        [InlineData("blank-reason", 2)]
        [InlineData("bad-date", 2)]
        [InlineData("obsolete", 0)]
        [InlineData("update-vanished", 2)]
        [InlineData("vanished", 3)]
        public void ServerChecksReviewedPairsEvenAgainstABlessedServer(string scenario, int expected)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            File.Copy(FixtureBaseline, Path.Combine(dir, "baseline.json"));
            string server = Path.Combine(dir, "baseline.server.json");
            string managed = scenario is "vanished" or "update-vanished" or "obsolete" ? Fixture.GameDir() : Fixture.GameDir("BODY_CHANGED");
            using var view = new CecilView(managed);
            var catalog = FixtureDependencies.Catalog();
            var actual = OfflineChecker.MakeBaseline(OfflineChecker.Run(catalog, view, null, null));
            actual.Save(server);
            const string id = "character.update-walking";
            var client = Baseline.Load(FixtureBaseline);
            string reviewedClient = client.Methods[id].Hash;
            if (scenario == "client-missing")
            {
                client.Methods.Remove(id);
                client.Save(Path.Combine(dir, "baseline.json"));
                reviewedClient = "no-body"; // The value a missing record would otherwise compare as.
            }
            var row = new { id = scenario == "obsolete" ? "removed-entry" : id,
                client = scenario == "stale-client-hash" ? new string('0', 64) : reviewedClient,
                server = scenario is "stale-hash" or "vanished" ? new string('0', 64) : actual.Methods[id].Hash,
                reason = scenario == "blank-reason" ? "" : "Fixture compile", reviewDate = scenario == "bad-date" ? "yesterday" : "2026-12-01" };
            File.WriteAllText(Path.Combine(dir, "baseline.divergence.json"),
                scenario is "unknown" or "update-unreviewed" ? "[]" : JsonSerializer.Serialize(new[] { row }));
            var output = new StringWriter();
            string json = Path.Combine(dir, "report.json");
            var args = new List<string> { "check", "--role", "server", "--baseline", server, "--assemblies", managed, "--json", json };
            if (scenario.StartsWith("update-"))
            {
                args.Add("--update-baseline");
                File.AppendAllText(server, " "); // A rewrite changes the bytes even if the fingerprints match.
            }
            byte[] before = File.ReadAllBytes(server);
            Assert.Equal(expected, Program.Run(args.ToArray(), output, new StringWriter(), catalog));
            Assert.Equal(before, File.ReadAllBytes(server));
            if (scenario == "obsolete") Assert.Contains("Review obsolete divergence removed-entry", output.ToString());
            if (expected != 2)
            {
                var report = JsonDocument.Parse(File.ReadAllText(json)).RootElement;
                Assert.Equal("server", report.GetProperty("role").GetString());
                Assert.Contains("role server", output.ToString());
            }
            if (scenario == "vanished") Assert.Contains("Remove vanished divergence " + id, output.ToString());
        }

        [Theory]
        [InlineData("server", "baseline.json")]
        [InlineData("client", "baseline.server.json")]
        public void CannotUpdateTheOtherRolesBaseline(string role, string other)
        {
            string root = Directory.CreateTempSubdirectory("volund-role-").FullName;
            string registry = Directory.CreateDirectory(Path.Combine(root, "src", "Volund", "Registry")).FullName;
            foreach (string name in new[] { "baseline.json", "baseline.server.json" })
                File.Copy(FixtureBaseline, Path.Combine(registry, name));
            File.WriteAllText(Path.Combine(registry, "baseline.divergence.json"), "[]");
            string path = Path.Combine(registry, other);
            File.AppendAllText(path, " ");
            byte[] before = File.ReadAllBytes(path);
            string cwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(root);
                var error = new StringWriter();
                Assert.Equal(2, Program.Run(new[] { "--role", role, "--assemblies", Fixture.GameDir(),
                    "--baseline", path, "--update-baseline" }, new StringWriter(), error, FixtureDependencies.Catalog()));
                Assert.Contains("other role", error.ToString());
                Assert.Equal(before, File.ReadAllBytes(path));
            }
            finally { Directory.SetCurrentDirectory(cwd); }
        }

        [Fact]
        public void ServerBodyChangeAndSuccessfulUpdateNameTheServerRole()
        {
            string dir = Directory.CreateTempSubdirectory("volund-role-").FullName;
            string path = Path.Combine(dir, "baseline.server.json");
            File.Copy(FixtureBaseline, Path.Combine(dir, "baseline.json"));
            File.Copy(FixtureBaseline, path);
            using var view = new CecilView(Fixture.GameDir("BODY_CHANGED"));
            var catalog = FixtureDependencies.Catalog();
            var report = OfflineChecker.Run(catalog, view, Baseline.Load(path), path, "server");
            var entry = Assert.Single(report.Results, r => r.Body?.Status == BodyStatus.Changed);
            var row = new { id = entry.Entry.Id, client = entry.Body.Baseline.Hash, server = entry.Body.Current.Hash,
                reason = "Fixture compile", reviewDate = "2026-12-01" };
            File.WriteAllText(Path.Combine(dir, "baseline.divergence.json"), JsonSerializer.Serialize(new[] { row }));
            const string command = "scripts/volund-check.sh --role server --update-baseline";
            Assert.Contains(command, report.ToText());
            string json = Path.Combine(dir, "result.json");
            Assert.Equal(0, Program.Run(new[] { "--role", "server", "--assemblies", view.Directory, "--update-baseline",
                "--baseline", path, "--json", json }, new StringWriter(), new StringWriter(), catalog));
            Assert.Equal("server", JsonDocument.Parse(File.ReadAllText(json)).RootElement.GetProperty("role").GetString());
            Assert.Contains(command, JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("note").GetString());
        }

        private static string ServerManaged => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RegistryTests.Managed)), "server");

        /// <summary>A copy of the committed registry files in a fresh folder, for runs that may write a baseline.</summary>
        private static string CopyRegistry()
        {
            string dir = Directory.CreateTempSubdirectory("volund-role-").FullName;
            foreach (string name in new[] { "baseline.json", "baseline.server.json", "baseline.divergence.json" })
                File.Copy(Path.Combine(ClientBuild.Registry, name), Path.Combine(dir, name));
            return dir;
        }

        [Fact]
        public void TheRefusalComparesModuleIdentityNotJustTheName()
        {
            var other = new Baseline();
            other.Game.Assemblies.Add(new AssemblyIdentity { Name = "assembly_valheim", Mvid = "11111111-1111-1111-1111-111111111111" });
            GameIdentity Build(string mvid)
            {
                var game = new GameIdentity();
                game.Assemblies.Add(new AssemblyIdentity { Name = "assembly_valheim", Mvid = mvid });
                return game;
            }
            Assert.Null(Program.OtherRolesBuild("server", Build("22222222-2222-2222-2222-222222222222"), other));
            Assert.Null(Program.OtherRolesBuild("client", Build("22222222-2222-2222-2222-222222222222"), other));
            Assert.Null(Program.OtherRolesBuild("server", Build("11111111-1111-1111-1111-111111111111"), null));
            Assert.Contains("client MVID", Program.OtherRolesBuild("server", Build("11111111-1111-1111-1111-111111111111"), other));
            Assert.Contains("server MVID", Program.OtherRolesBuild("client", Build("11111111-1111-1111-1111-111111111111"), other));
        }

        // A server-role update from the genuine server build, with the committed client baseline beside it (another
        // assembly_valheim MVID), is accepted and leaves the recorded server identity as it was.
        [Fact]
        public void AcceptsTheServerBuildForAServerUpdate()
        {
            string dir = CopyRegistry();
            string path = Path.Combine(dir, "baseline.server.json");
            var error = new StringWriter();
            Assert.Equal(0, Program.Run(new[] { "--role", "server", "--assemblies", ServerManaged, "--baseline", path,
                "--update-baseline", "--quiet" }, new StringWriter(), error));
            Assert.Equal("", error.ToString());
            Assert.Equal(Baseline.Load(Path.Combine(ClientBuild.Registry, "baseline.server.json")).Game.Assemblies.Select(a => a.Mvid),
                Baseline.Load(path).Game.Assemblies.Select(a => a.Mvid));
        }

        // The mirror of the server-role refusal: a client-role update against the dedicated server's DLLs would write the
        // server's identity into baseline.json.
        [Fact]
        public void RefusesServerModulesForClientUpdate()
        {
            string dir = CopyRegistry();
            string path = Path.Combine(dir, "baseline.json");
            byte[] before = File.ReadAllBytes(path);
            var error = new StringWriter();
            Assert.Equal(2, Program.Run(new[] { "--assemblies", ServerManaged, "--baseline", path, "--update-baseline" },
                new StringWriter(), error));
            Assert.Contains("client update refused: assembly_valheim matches the server MVID", error.ToString());
            Assert.Equal(before, File.ReadAllBytes(path));
        }

        // After a client baseline was blessed from the server build, every reviewed divergence vanishes; the server check
        // must then ask for review instead of passing.
        [Fact]
        public void AServerCheckWithVanishedDivergencesNeedsReview()
        {
            string dir = CopyRegistry();
            File.Copy(Path.Combine(dir, "baseline.server.json"), Path.Combine(dir, "baseline.json"), overwrite: true);
            string json = Path.Combine(dir, "check.json");
            var output = new StringWriter();
            Assert.Equal(CheckReport.ExitBodyChanged, Program.Run(new[] { "--role", "server", "--assemblies", ServerManaged,
                "--baseline", Path.Combine(dir, "baseline.server.json"), "--json", json, "--quiet" }, output, new StringWriter()));
            var report = JsonDocument.Parse(File.ReadAllText(json)).RootElement;
            Assert.Equal("review", report.GetProperty("verdict").GetString());
            Assert.NotEmpty(report.GetProperty("summary").GetProperty("vanishedDifferences").EnumerateArray());
            Assert.Contains("vanished-divergence", output.ToString());
        }

        [ClientBuildFact]
        public void RefusesClientModulesForServerUpdateEvenAfterDivergenceRemoval()
        {
            string dir = Directory.CreateTempSubdirectory("volund-role-").FullName;
            File.Copy(Program.DefaultBaseline(), Path.Combine(dir, "baseline.json"));
            File.WriteAllText(Path.Combine(dir, "baseline.divergence.json"), "[]");
            string path = Path.Combine(dir, "baseline.server.json");
            File.Copy(Program.DefaultBaseline("server"), path);
            byte[] before = File.ReadAllBytes(path);
            var error = new StringWriter();
            Assert.Equal(2, Program.Run(new[] { "--role", "server", "--assemblies", RegistryTests.Managed,
                "--baseline", path, "--update-baseline" }, new StringWriter(), error));
            Assert.Contains("client MVID", error.ToString());
            Assert.Equal(before, File.ReadAllBytes(path));
        }

        [Fact]
        public void AnUnexpectedErrorKeepsItsStackTraceAndAUsageErrorDoesNot()
        {
            var error = new StringWriter();
            Assert.Equal(2, Program.Guarded(() => throw new InvalidOperationException("checker defect"), error));
            Assert.Contains("checker defect", error.ToString());
            Assert.Contains(nameof(AnUnexpectedErrorKeepsItsStackTraceAndAUsageErrorDoesNot), error.ToString());
            error = new StringWriter();
            Assert.Equal(2, Program.Guarded(() => Program.Run(new[] { "--bogus" }, new StringWriter(), error), error));
            Assert.Contains("unexpected argument '--bogus'", error.ToString());
            Assert.DoesNotContain(" at ", error.ToString().Split('\n')[0]);
            Assert.DoesNotContain("unexpected error", error.ToString());
        }

        [Fact]
        public void MalformedRoleCannotSilentlySelectClient()
        {
            Assert.Equal(2, Program.Run(new[] { "--assemblies", Fixture.GameDir(), "--role=server", "--quiet" },
                new StringWriter(), new StringWriter(), FixtureDependencies.Catalog()));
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

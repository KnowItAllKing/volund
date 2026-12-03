using System.Reflection;
using System.Text.Json;
using Volund.Check;
using Volund.Checking;
using Volund.Registry;

namespace Volund.Tests
{
    /// <summary>Tests that touch process-wide state (service states, resolved entries) run one at a time.</summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class SerialState
    {
        public const string Name = "serial state";
    }

    /// <summary>The start-up self-check against the fixture game loaded for reflection, as in a running game.</summary>
    [Collection(SerialState.Name)]
    public class SelfCheckTests
    {
        private static (SelfCheck check, List<string> warnings, string reportPath) Run(params string[] symbols)
        {
            Catalog catalog = FixtureDependencies.Catalog();
            ServiceStates.Reset(catalog.Services.Select(s => s.Id));
            var warnings = new List<string>();
            string reportPath = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "volund-selfcheck.json");
            var check = new SelfCheck(catalog, _ => { }, warnings.Add) { ReportPath = reportPath };
            Assembly game = Fixture.LoadGame(symbols);
            check.Run(new ReflectionView(new[] { game }), new GameIdentity { Version = "test" });
            check.Log();
            return (check, warnings, reportPath);
        }

        [Theory]
        [InlineData(true, false, "dedicated server")]
        [InlineData(false, true, "host")]
        [InlineData(false, false, "client")]
        public void WorldProbeReportsRoleAndSkipsOnlyDedicatedAnimatorNeeds(bool dedicated, bool host, string role)
        {
            var catalog = FixtureDependencies.Catalog();
            var lines = new List<string>();
            var check = new SelfCheck(catalog, lines.Add, lines.Add);
            check.Run(new ReflectionView(new[] { Fixture.LoadGame() }), new GameIdentity(), dedicated);
            check.ReportHost(host);
            check.ApplyProbe(new[] { new EntryResult(FixtureDependencies.Rock, EntryOutcome.Ok) });
            check.Log();
            var json = JsonDocument.Parse(check.Report.ToJson()).RootElement;
            Assert.Equal(role, json.GetProperty("role").GetString());
            Assert.Contains("role " + role, lines.Last());
            var animator = check.ResultFor(FixtureDependencies.Forward);
            Assert.Equal(dedicated ? EntryOutcome.NotApplicable : EntryOutcome.Deferred, animator.Outcome);
            if (dedicated)
            {
                Assert.Equal("not-applicable (dedicated server)", animator.Detail);
                Assert.DoesNotContain("deferred", lines.Last());
            }
            Assert.All(catalog.Services, s => Assert.Equal(ServiceState.Available, Api.GetState(s.Id)));
        }

        [Fact]
        public void BeforeTheCheckServicesArePending()
        {
            ServiceStates.Reset(new[] { "walk" });
            Assert.Equal(ServiceState.Pending, Api.GetState("walk"));
            Assert.False(Api.IsUsable("walk"));
            Assert.Throws<ServiceUnavailableException>(() => Api.Require("walk"));
        }

        [Fact]
        public void MatchingGameMakesEveryServiceAvailableAndResolvesMembers()
        {
            var (check, warnings, _) = Run();
            Assert.Equal(ServiceState.Available, Api.GetState("walk"));
            Assert.Equal(ServiceState.Available, Api.GetState("push"));
            Assert.Equal(ServiceState.Available, Api.GetState("extra"));
            Assert.Empty(warnings);
            Assert.IsAssignableFrom<MethodInfo>(FixtureDependencies.UpdateWalking.Resolved);
            Assert.IsAssignableFrom<FieldInfo>(FixtureDependencies.Speed.Resolved);
            Assert.IsAssignableFrom<PropertyInfo>(FixtureDependencies.Count.Resolved);
            // Data-side and behavioural entries wait for the game.
            Assert.Equal(EntryOutcome.Deferred, check.ResultFor(FixtureDependencies.Forward).Outcome);
            Assert.Equal(EntryOutcome.Deferred, check.ResultFor(FixtureDependencies.Rock).Outcome);
            Assert.Equal(EntryOutcome.AwaitingScenario, check.ResultFor(FixtureDependencies.WalkOnce).Outcome);
        }

        [Fact]
        public void OneBrokenRequiredEntryDisablesExactlyTheServicesThatNeedIt()
        {
            var (_, warnings, _) = Run("PARAMS_CHANGED");
            Assert.Equal(ServiceState.Disabled, Api.GetState("walk"));
            Assert.Equal(ServiceState.Disabled, Api.GetState("push"));
            Assert.Equal(ServiceState.Available, Api.GetState("extra"));
            Assert.Null(FixtureDependencies.ApplyGroundForce.Resolved);
            Assert.NotNull(FixtureDependencies.UpdateWalking.Resolved);
            ServiceStatus walk = Api.GetStatus("walk");
            DependencyFailure f = Assert.Single(walk.Failures);
            Assert.Equal("character.apply-ground-force", f.EntryId);
            Assert.True(f.Required);
            Assert.Equal("changed", f.Outcome);
            Assert.Equal("instance void ApplyGroundForce(ref UnityEngine.Vector3, UnityEngine.Vector3, float)", f.Found);
            Assert.Contains(warnings, w => w.Contains("character.apply-ground-force changed in game test"));
            var ex = Assert.Throws<ServiceUnavailableException>(() => Api.Require("push"));
            Assert.Equal("push", ex.Service);
            Assert.Equal(ServiceState.Disabled, ex.Status.State);
        }

        [Fact]
        public void RemovedMethodDisablesOnlyWalk()
        {
            Run("METHOD_REMOVED");
            Assert.Equal(ServiceState.Disabled, Api.GetState("walk"));
            Assert.Equal(ServiceState.Available, Api.GetState("push"));
            Assert.Equal(ServiceState.Available, Api.GetState("extra"));
        }

        [Fact]
        public void ChangedFieldTypeDisablesOnlyPush()
        {
            Run("FIELD_TYPE_CHANGED");
            Assert.Equal(ServiceState.Available, Api.GetState("walk"));
            Assert.Equal(ServiceState.Disabled, Api.GetState("push"));
        }

        [Fact]
        public void BodyChangesAreInvisibleAtRuntime()
        {
            Run("BODY_CHANGED");
            Assert.All(new[] { "walk", "push", "extra" }, s => Assert.Equal(ServiceState.Available, Api.GetState(s)));
        }

        [Fact]
        public void ADeferredProbeCannotReviveAServiceThatFaultedDuringPlay()
        {
            var (check, _, _) = Run();
            ServiceStates.Fault("walk", "submitting damage", new InvalidOperationException());
            var disabled = Api.GetStatus("walk");
            check.ApplyProbe(new[] { new EntryResult(FixtureDependencies.Forward, EntryOutcome.Ok) });
            Assert.Same(disabled, Api.GetStatus("walk"));
            Assert.False(Api.IsUsable("walk"));
            var reported = Assert.Single(check.Report.Services, s => s.Service == "walk");
            Assert.Equal(disabled.Summary, reported.Summary);
            Assert.Equal(disabled.Failures, reported.Failures);
        }

        [Fact]
        public void ADegradedServiceGetsANewWarningWhenDisabled()
        {
            var (check, warnings, _) = Run();
            check.ApplyProbe(new[] { new EntryResult(FixtureDependencies.Forward, EntryOutcome.Missing) });
            check.Log();
            check.ApplyProbe(new[] { new EntryResult(FixtureDependencies.UpdateWalking, EntryOutcome.Missing) });
            check.Log();
            check.Log();
            Assert.Single(warnings, w => w.StartsWith("Volund: walk: degraded"));
            Assert.Single(warnings, w => w.StartsWith("Volund: walk: disabled"));
            Assert.Equal(ServiceState.Disabled, Api.GetState("walk"));
            ServiceStates.Deliver();
        }

        [Fact]
        public void AFailedProbeOnAnOptionalEntryDegradesAndRaisesStatusChanged()
        {
            var (check, _, _) = Run();
            var seen = new List<ServiceStatus>();
            Action<ServiceStatus> handler = seen.Add;
            Api.StatusChanged += handler;
            try
            {
                check.ApplyProbe(new[] { new EntryResult(FixtureDependencies.Forward, EntryOutcome.Missing, detail: "no such parameter") });
                Assert.Empty(seen);
                ServiceStates.Deliver();
            }
            finally
            {
                Api.StatusChanged -= handler;
            }
            Assert.Equal(ServiceState.Degraded, Api.GetState("walk"));
            Assert.True(Api.IsUsable("walk"));
            Api.Require("walk"); // degraded is usable: no throw
            ServiceStatus changed = Assert.Single(seen);
            Assert.Equal("walk", changed.Service);
            Assert.False(Assert.Single(changed.Failures).Required);
        }

        [Fact]
        public void ReportIsWrittenAsJsonWithServicesAndEntries()
        {
            var (_, _, path) = Run("METHOD_REMOVED");
            JsonElement root = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
            Assert.Equal("runtime", root.GetProperty("mode").GetString());
            Assert.Equal("degraded", root.GetProperty("verdict").GetString());
            Assert.Equal("test", root.GetProperty("game").GetProperty("version").GetString());
            JsonElement walk = root.GetProperty("services").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "walk");
            Assert.Equal("disabled", walk.GetProperty("state").GetString());
            Assert.Equal("character.update-walking", walk.GetProperty("failedRequired").EnumerateArray().Single().GetString());
            JsonElement entry = root.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "character.update-walking");
            Assert.Equal("missing", entry.GetProperty("status").GetString());
            Assert.Equal("deferred", root.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "prefab.rock").GetProperty("status").GetString());
            Assert.Equal(path, Api.ReportPath);
        }

        [Fact]
        public void RuntimeReportIncludesQueueRefusalAndKeptDropCountersInLineAndJson()
        {
            var (check, _, _) = Run();
            check.Report.QueueRefusals = 7;
            check.Report.KeptDrops = 3;
            string line = check.Report.SummaryLine();
            Assert.Contains("peerQueueRefusals 7", line);
            Assert.Contains("peerKeptDrops 3", line);
            using var doc = JsonDocument.Parse(check.Report.ToJson());
            Assert.Equal(7, doc.RootElement.GetProperty("peerQueueRefusals").GetInt64());
            Assert.Equal(3, doc.RootElement.GetProperty("peerKeptDrops").GetInt64());
            Assert.Contains("peerQueueRefusals 7", doc.RootElement.GetProperty("summary").GetProperty("summaryLine").GetString());
            Assert.Contains("peerKeptDrops 3", doc.RootElement.GetProperty("summary").GetProperty("summaryLine").GetString());
        }

        [Fact]
        public void RuntimeIdentityHasTheOfflineModuleIdWithoutAFileHash()
        {
            var game = Fixture.LoadGame();
            var loaded = new ReflectionView(new[] { game });
            var identity = new GameIdentity();
            loaded.RecordIdentity(identity, Fixture.GameAssembly);
            using var disk = new CecilView(Fixture.GameDir());
            var offline = disk.Identity(Fixture.GameAssembly);
            var report = new CheckReport { Mode = "runtime", Game = identity };
            using var json = JsonDocument.Parse(report.ToJson());
            var entry = json.RootElement.GetProperty("game").GetProperty("assemblies")[0];
            Assert.Equal(game.ManifestModule.ModuleVersionId.ToString(), entry.GetProperty("mvid").GetString());
            Assert.Equal(offline.Mvid, entry.GetProperty("mvid").GetString());
            Assert.False(entry.TryGetProperty("sha256", out _));
            Assert.Equal(64, offline.Sha256.Length);
        }

        [Fact]
        public void ExceptionsWhileInspectingFailClosedWithoutThrowing()
        {
            Catalog catalog = FixtureDependencies.Catalog();
            ServiceStates.Reset(catalog.Services.Select(s => s.Id));
            var warnings = new List<string>();
            var check = new SelfCheck(catalog, _ => { }, warnings.Add);
            check.Run(new ThrowingView(), null);
            // EntryChecker turns per-entry exceptions into Error results, so services fail closed per entry.
            Assert.All(new[] { "walk", "push", "extra" }, s => Assert.Equal(ServiceState.Disabled, Api.GetState(s)));
            Assert.Equal("error", Api.GetStatus("extra").Failures.First().Outcome);
        }

        [Fact]
        public void RuntimeAndOfflineChecksAgreeOnEveryVariant()
        {
            foreach (string[] symbols in new[] { new string[0], new[] { "METHOD_REMOVED" }, new[] { "PARAMS_CHANGED" }, new[] { "FIELD_TYPE_CHANGED" }, new[] { "BODY_CHANGED" } })
            {
                Catalog catalog = FixtureDependencies.Catalog();
                var reflection = new ReflectionView(new[] { Fixture.LoadGame(symbols) });
                using var cecil = new CecilView(Fixture.GameDir(symbols));
                foreach (Dependency d in catalog.Entries.Where(e => e is MemberDependency))
                {
                    EntryResult r = EntryChecker.Check(d, reflection, CheckMode.Runtime);
                    EntryResult c = EntryChecker.Check(d, cecil, CheckMode.Offline);
                    Assert.True(r.Outcome == c.Outcome, $"{d.Id} with [{string.Join(",", symbols)}]: runtime {r.Outcome}, offline {c.Outcome}");
                    Assert.Equal(c.Found, r.Found);
                }
            }
        }

        private sealed class ThrowingView : IMetadataView
        {
            public bool HasAssembly(string assembly) => throw new InvalidOperationException("boom");
            public TypeView FindType(string assembly, string canonicalName) => throw new InvalidOperationException("boom");
            public IReadOnlyList<string> FindTypesBySimpleName(string assembly, string simpleName) => throw new InvalidOperationException("boom");
            public bool? TypeUsesString(string assembly, string canonicalType, string literal) => throw new InvalidOperationException("boom");
        }
    }

    /// <summary>The service boundary: faults, unknown names, misbehaving handlers.</summary>
    [Collection(SerialState.Name)]
    public class ServiceGateTests
    {
        private static void AllAvailable()
        {
            ServiceStates.Reset(new[] { "walk", "push" });
            ServiceStates.Publish(new[]
            {
                new ServiceStatus("walk", ServiceState.Available, null, "walk: available."),
                new ServiceStatus("push", ServiceState.Available, null, "push: available."),
            });
        }

        [Fact]
        public void AFaultDisablesOnlyThatServiceAndNeverEscapes()
        {
            AllAvailable();
            bool ran = ServiceGate.TryRun("walk", "a test operation", () => throw new NullReferenceException("inside"));
            Assert.False(ran);
            Assert.Equal(ServiceState.Disabled, Api.GetState("walk"));
            Assert.Equal(ServiceState.Available, Api.GetState("push"));
            Assert.Equal("faulted", Api.GetStatus("walk").Failures.Last().Outcome);
            // Once disabled, operations are skipped and return the documented failure.
            Assert.False(ServiceGate.TryRun("walk", "again", () => { }));
            Assert.Equal(42, ServiceGate.Run("walk", "a hook", () => 7, 42));
            Assert.Throws<ServiceUnavailableException>(() => ServiceGate.Call("walk", "a call", () => 1));
        }

        [Fact]
        public void CallThrowsServiceUnavailableWhenTheOperationFaults()
        {
            AllAvailable();
            var ex = Assert.Throws<ServiceUnavailableException>(() => ServiceGate.Call<int>("push", "a call", () => throw new DependencyUnavailableException(null, "gone")));
            Assert.Equal("push", ex.Service);
            Assert.Equal(ServiceState.Disabled, Api.GetState("push"));
        }

        [Fact]
        public void UnknownServicesAreUnknownNotNull()
        {
            AllAvailable();
            ServiceStatus s = Api.GetStatus("no-such-service");
            Assert.Equal(ServiceState.Unknown, s.State);
            Assert.NotNull(s.Failures);
            Assert.False(Api.IsUsable(null));
            Assert.Throws<ServiceUnavailableException>(() => Api.Require("no-such-service"));
        }

        [Fact]
        public void AThrowingStatusHandlerIsIsolated()
        {
            AllAvailable();
            var errors = new List<string>();
            ServiceStates.HandlerError = errors.Add;
            var after = new List<string>();
            Action<ServiceStatus> bad = _ => throw new InvalidOperationException("handler bug");
            Action<ServiceStatus> good = s => after.Add(s.Service);
            Api.StatusChanged += bad;
            Api.StatusChanged += good;
            try
            {
                ServiceStates.Fault("push", "test", new Exception("x"));
                Assert.Empty(after); // a fault is reported from the next frame's update, not from where it happened
                ServiceStates.Deliver();
            }
            finally
            {
                Api.StatusChanged -= bad;
                Api.StatusChanged -= good;
                ServiceStates.HandlerError = null;
            }
            Assert.Equal(new[] { "push" }, after);
            Assert.Single(errors);
        }


        [Fact]
        public void StatusHandlersRunAsCallbacksThatCannotClaimAndAreUnsubscribedByTheirDelegate()
        {
            AllAvailable();
            bool inCallback = false;
            int calls = 0;
            Action<ServiceStatus> handler = _ =>
            {
                calls++;
                inCallback = Volund.Control.Callbacks.Guard.InCallback;
            };
            Api.StatusChanged += handler;
            try
            {
                ServiceStates.Fault("push", "test", new Exception("x"));
                ServiceStates.Deliver();
            }
            finally
            {
                Api.StatusChanged -= handler;
            }
            Assert.Equal(1, calls);
            Assert.True(inCallback);
            ServiceStates.Fault("walk", "test", new Exception("y"));
            ServiceStates.Deliver();
            Assert.Equal(1, calls);
        }

        [Fact]
        public void StatusDeliveryStopsAtTheFirstFailedDecisionEvenInsideOneCombinedSubscription()
        {
            AllAvailable();
            var guard = Volund.Control.Callbacks.Guard;
            var calls = new List<string>();
            Action<ServiceStatus> unloads = s => { calls.Add("unloads " + s.Service); guard.RequestShutdown(() => calls.Add("teardown")); };
            Action<ServiceStatus> later = s => calls.Add("later " + s.Service);
            Action<ServiceStatus> combined = unloads + later; // one subscription, two handlers
            Api.StatusChanged += combined;
            try
            {
                ServiceStates.Fault("push", "test", new Exception("x"));
                ServiceStates.Fault("walk", "test", new Exception("y"));
                ServiceStates.Deliver();
            }
            finally
            {
                Api.StatusChanged -= combined;
                guard.Reopen();
                ServiceStates.Deliver(); // drain what was left queued
            }
            Assert.Equal(new[] { "unloads push", "teardown" }, calls);
        }
    }
}

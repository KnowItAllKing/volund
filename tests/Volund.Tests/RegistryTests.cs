using System.Text.RegularExpressions;
using Volund.Check;
using Volund.Checking;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Tests
{
    [Collection(SerialState.Name)]
    public class RegistryTests
    {
        internal static string RepoRoot()
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, "src", "Volund")))
                    return d.FullName;
            throw new InvalidOperationException("Repository root not found.");
        }

        internal static string Managed => typeof(RegistryTests).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().Single(a => a.Key == "Managed").Value;

        internal static string Configuration => typeof(RegistryTests).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
            .Cast<System.Reflection.AssemblyConfigurationAttribute>().Single().Configuration;

        [Fact]
        public void MainCatalogBuildsAndIsValid()
        {
            Catalog c = Catalog.Main;
            Assert.NotEmpty(c.Entries);
            Assert.Equal(c.Entries.Count, c.Entries.Select(e => e.Id).Distinct().Count());
            Assert.All(c.Entries, e => Assert.NotEmpty(e.Needs));
            Assert.All(c.Entries, e => Assert.False(string.IsNullOrWhiteSpace(e.Why)));
            Assert.Equal(new[] { "motion", "wind", "test-input", "diagnostics", "health", "items", "bodies", "loose-bodies", "equip-completion", "player-contacts", "player-speed", "player-knockback", "melee-reach", "player-pose", "surface-footprints", "oriented-presentation", "traversal-input", "growth", "peer-channel", "admin-list-guard", "owner-requests", "world-clock", "damage-credit", "server-records", "body-holds" }, c.Services.Select(s => s.Id));
        }

        [Theory]
        [InlineData("envman.skipping", "EnvMan", "IsTimeSkipping")]
        [InlineData("player.is-sleeping", "Player", "IsSleeping")]
        [InlineData("player.local-player", "Player", "m_localPlayer")]
        public void MissingSleepFlagInputLeavesWorldClockUsable(string id, string type, string member)
        {
            using var view = new CecilView(Managed);
            var owner = view.FindTypeDefinition(Assemblies.Valheim, type);
            owner.Methods.Cast<Mono.Cecil.IMemberDefinition>().Concat(owner.Fields)
                .Single(m => m.Name == member).Name = "RenamedSleepInput";
            var report = OfflineChecker.Run(Catalog.Main, view, null, null);
            var clock = report.Services.Single(service => service.Service == ServiceNames.WorldClock);
            Assert.Equal(ServiceState.Degraded, clock.State);
            Assert.True(clock.IsUsable);
            Assert.Equal(id, Assert.Single(clock.Failures).EntryId);
        }

        [Theory]
        [InlineData("items.weight")]
        [InlineData("items.unit-weight")]
        [InlineData("items.armour")]
        public void MissingFixedStatHookOnlyDegradesTheItemService(string id)
        {
            var entry = Catalog.Main.Entries.Single(e => e.Id == id);
            Assert.Equal(NeedKind.Optional, entry.Needs.Single(n => n.Service == ServiceCatalog.Items).Kind);
        }

        [Theory]
        [InlineData("UpdateGroundContact", "character.update-ground-contact")]
        [InlineData("m_groundContact", "character.has-ground-contact")]
        [InlineData("m_groundContactNormal", "character.ground-contact-normal")]
        [InlineData("m_rootMotion", "character.root-motion")]
        public void RenamedOptionalBindingIsReportedAndMotionRemainsUsable(string memberName, string entryId)
        {
            string managed = RegistryTests.Managed;
            if (!File.Exists(Path.Combine(managed, Assemblies.Valheim + ".dll"))) return;
            using var view = new CecilView(managed);
            var character = view.FindTypeDefinition(Assemblies.Valheim, "Character");
            var members = character.Methods.Cast<Mono.Cecil.IMemberDefinition>().Concat(character.Fields);
            members.Single(m => m.Name == memberName).Name = "RenamedMember";

            var report = OfflineChecker.Run(Catalog.Main, view, null, null);
            var missing = Assert.Single(report.Results, r => r.IsFailure);
            Assert.Equal(entryId, missing.Entry.Id);
            Assert.Equal(EntryOutcome.Missing, missing.Outcome);
            var motion = report.Services.Single(s => s.Service == ServiceNames.Motion);
            Assert.Equal(ServiceState.Degraded, motion.State);
            Assert.True(motion.IsUsable);
            Assert.Contains(missing.Entry.Id, motion.Summary);
        }

        [Theory]
        [InlineData("character.zanim", "Character", "m_zanim")]
        [InlineData("character.last-attach-body", "Character", "m_lastAttachBody")]
        [InlineData("zsyncanimation.get-hash", "ZSyncAnimation", "GetHash")]
        [InlineData("zsyncanimation.set-float", "ZSyncAnimation", "SetFloat")]
        [InlineData("zsyncanimation.set-bool", "ZSyncAnimation", "SetBool")]
        [InlineData("animator.forward-speed", "Character", "forward_speed")]
        [InlineData("animator.sideway-speed", "Character", "sideway_speed")]
        [InlineData("animator.turn-speed", "Character", "turn_speed")]
        [InlineData("animator.on-ground", "Character", "onGround")]
        public void MissingPartOfADrivenCreaturesStateLeavesBodiesUsable(string entryId, string type, string name)
        {
            Assert.Equal(NeedKind.Optional, Catalog.Main.Find(entryId).Needs.Single(n => n.Service == ServiceCatalog.Bodies).Kind);
            using var view = new CecilView(Managed);
            var owner = view.FindTypeDefinition(Assemblies.Valheim, type);
            foreach (var member in owner.Methods.Cast<Mono.Cecil.IMemberDefinition>().Concat(owner.Fields).Where(m => m.Name == name))
                member.Name = "RenamedMember";
            foreach (var text in owner.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions).Where(i => name.Equals(i.Operand)))
                text.Operand = "renamed";

            var report = OfflineChecker.Run(Catalog.Main, view, null, null);
            Assert.Equal(entryId, Assert.Single(report.Results, r => r.IsFailure).Entry.Id);
            var bodies = report.Services.Single(s => s.Service == ServiceNames.Bodies);
            Assert.Equal(ServiceState.Degraded, bodies.State);
            Assert.True(bodies.IsUsable);
            Assert.Equal(entryId, Assert.Single(bodies.Failures).EntryId);
        }

        [Theory]
        [InlineData("health.tick.stats", "SE_Stats", "UpdateStatusEffect")]
        [InlineData("health.tick.wet", "SE_Wet", "UpdateStatusEffect")]
        [InlineData("health.tick.poison", "SE_Poison", "UpdateStatusEffect")]
        [InlineData("health.tick.burning", "SE_Burning", "UpdateStatusEffect")]
        [InlineData("health.tick.smoke", "SE_Smoke", "UpdateStatusEffect")]
        [InlineData("health.tomb", "Player", "CreateTombStone")]
        [InlineData("health.setuptomb", "TombStone", "Setup")]
        public void AMissingTickOrTombstoneMemberCostsOnlyItsPart(string entryId, string type, string name)
        {
            using var view = new CecilView(Managed);
            foreach (var method in view.FindTypeDefinition(Assemblies.Valheim, type).Methods.Where(m => m.Name == name)) method.Name = "RenamedMember";

            var report = OfflineChecker.Run(Catalog.Main, view, null, null);
            Assert.Equal(entryId, Assert.Single(report.Results, r => r.IsFailure).Entry.Id);
            var health = report.Services.Single(s => s.Service == ServiceNames.Health);
            Assert.Equal(ServiceState.Degraded, health.State);
            Assert.Equal(entryId, Assert.Single(health.Failures).EntryId);
            Assert.True(report.Services.Single(s => s.Service == ServiceNames.DamageCredit).IsUsable);
        }

        [Fact]
        public void StatusDamageEntriesAreOptionalForHealth()
        {
            foreach (var id in new[] { "health.split-fire", "health.split-spirit", "health.split-poison", "health.taken-rate",
                "health.player-damage-rate", "health.game", "health.enemy-difficulty", "credit.manager", "credit.find-effect",
                "credit.poison-left", "seman.hash-poison" })
                Assert.Equal(NeedKind.Optional, Catalog.Main.Find(id).Needs.Single(n => n.Service == ServiceCatalog.Health).Kind);
            var split = Assert.IsType<AssumptionDependency>(Catalog.Main.Find("health.assume.split"));
            Assert.Equal("volund.health.split.part", split.Scenario);
            Assert.Equal(485, Catalog.Main.Entries.Count);
        }

        [Fact]
        public void TheRememberedHealthIsOptionalForHealth() =>
            Assert.Equal(NeedKind.Optional, Assert.Single(Catalog.Main.Find("health.last-health").Needs).Kind);

        [Fact]
        public void TheInventoryListenersAreOptionalForItems() =>
            Assert.Equal(NeedKind.Optional, Assert.Single(Catalog.Main.Find("items.on-changed").Needs, n => n.Service == ServiceCatalog.Items).Kind);

        [Theory]
        [InlineData("items.prefab")]
        [InlineData("items.shared")]
        public void AReachFactorNeedsWhatNamesTheKindOfWeapon(string entryId) =>
            Assert.Equal(NeedKind.Required, Assert.Single(Catalog.Main.Find(entryId).Needs, n => n.Service == ServiceCatalog.MeleeReach).Kind);

        [Theory]
        [InlineData("items.stand-attach", "ItemStand", "UpdateAttach")]
        [InlineData("items.stand-queue", "ItemStand", "m_queuedItem")]
        [InlineData("items.armor-attach", "ArmorStand", "UpdateAttach")]
        [InlineData("items.armor-queue", "ArmorStand", "m_queuedItem")]
        [InlineData("items.container-load", "Container", "Load")]
        [InlineData("items.container-save", "Container", "Save")]
        [InlineData("items.container-view", "Container", "m_nview")]
        [InlineData("items.stored-items", "ZDOVars", "s_items")]
        public void AMissingStandOrChestMemberCostsOnlyItsPart(string entryId, string type, string name)
        {
            Assert.Equal(NeedKind.Optional, Assert.Single(Catalog.Main.Find(entryId).Needs, n => n.Service == ServiceCatalog.Items).Kind);
            foreach (string path in new[] { Managed, Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Managed)), "server") })
            {
                using var view = new CecilView(path);
                var owner = view.FindTypeDefinition(Assemblies.Valheim, type);
                owner.Methods.Cast<Mono.Cecil.IMemberDefinition>().Concat(owner.Fields).Single(m => m.Name == name).Name = "RenamedMember";

                var report = OfflineChecker.Run(Catalog.Main, view, null, null);
                Assert.Equal(entryId, Assert.Single(report.Results, r => r.IsFailure).Entry.Id);
                var items = report.Services.Single(s => s.Service == ServiceNames.Items);
                Assert.Equal(ServiceState.Degraded, items.State);
                Assert.Equal(entryId, Assert.Single(items.Failures).EntryId);
            }
        }

        [Fact]
        public void WithoutTheReadOfStoredBytesItemsStaysUsable()
        {
            using var view = new CecilView(Managed);
            view.FindTypeDefinition(Assemblies.Valheim, "ZDO").Methods.Single(m => m.Name == "GetByteArray" &&
                m.Parameters.Count == 2 && m.Parameters[0].ParameterType.Name == "Int32" && !m.Parameters[1].ParameterType.IsByReference).Name = "RenamedMember";

            var report = OfflineChecker.Run(Catalog.Main, view, null, null);
            var items = report.Services.Single(s => s.Service == ServiceNames.Items);
            Assert.Equal(ServiceState.Degraded, items.State);
            Assert.Equal("holds.note-read", Assert.Single(items.Failures).EntryId);
            Assert.False(report.Services.Single(s => s.Service == ServiceNames.BodyHolds).IsUsable);
        }

        [Fact]
        public void FixedContactDependenciesCannotTakeDownOrdinaryThrows()
        {
            var spin = Catalog.Main.Entries.Single(e => e.Id == "rigidbody.angular-velocity");
            Assert.Equal(NeedKind.Optional, spin.Needs.Single(n => n.Service == ServiceCatalog.LooseBodies).Kind);
            foreach (var id in new[] { "body.natural-prefabs", "body.natural-prefab", "body.view-prefab-name", "body.ground-collider", "body.ground-point",
                "body.stand-visual", "body.boss-stone-effect" })
            {
                var needs = Catalog.Main.Entries.Single(e => e.Id == id).Needs;
                Assert.Equal(NeedKind.Optional, needs.Single(n => n.Service == ServiceCatalog.Bodies).Kind);
                Assert.All(needs, n => Assert.Equal(n.Service == ServiceCatalog.SurfaceFootprints &&
                    (id == "body.natural-prefabs" || id == "body.natural-prefab" || id == "body.view-prefab-name" || id == "body.ground-collider")
                    ? NeedKind.Required : NeedKind.Optional, n.Kind));
            }
            foreach (var id in new[] { "loose.sweep", "loose.box-sweep", "loose.ground", "loose.zones", "loose.identity" })
            {
                var needs = Catalog.Main.Entries.Single(e => e.Id == id).Needs;
                Assert.Equal(NeedKind.Optional, needs.Single(n => n.Service == ServiceCatalog.Bodies).Kind);
                Assert.Equal(NeedKind.Required, needs.Single(n => n.Service == ServiceCatalog.LooseBodies).Kind);
            }
        }

        [Theory]
        [InlineData("ZRpc", "Invoke", ServiceNames.PeerChannel, ServiceNames.AdminListGuard)]
        [InlineData("ZRpc", "Invoke", ServiceNames.OwnerRequests, ServiceNames.AdminListGuard)]
        [InlineData("ZNet", "RPC_AdminList", ServiceNames.AdminListGuard, ServiceNames.PeerChannel)]
        public void ChannelAndAdminGuardFailIndependently(string type, string member, string affected, string healthy)
        {
            using var view = new CecilView(Managed);
            var definition = view.FindTypeDefinition(Assemblies.Valheim, type);
            if (definition == null) return;
            foreach (var method in definition.Methods.Where(m => m.Name == member)) method.Name = "RemovedMember";
            var report = OfflineChecker.Run(Catalog.Main, view, null, null);
            Assert.Equal(ServiceState.Disabled, report.Services.Single(s => s.Service == affected).State);
            Assert.Equal(ServiceState.Available, report.Services.Single(s => s.Service == healthy).State);
        }

        [Theory]
        [InlineData("ZDOMan", "CreateSyncList")]
        [InlineData("ZDOMan", "SendDestroyed")]
        [InlineData("ZRoutedRpc", "RouteRPC")]
        [InlineData("ZDOExtraData", "GetData")]
        public void MissingOutboundFilterDisablesRecordsInBothRoles(string type, string method)
        {
            foreach (string path in new[] { Managed, Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Managed)), "server") })
            {
                using var view = new CecilView(path);
                var definition = view.FindTypeDefinition(Assemblies.Valheim, type);
                Assert.NotNull(definition);
                definition.Methods.Single(m => m.Name == method).Name = "RemovedMember";
                var report = OfflineChecker.Run(Catalog.Main, view, null, null);
                Assert.Equal(ServiceState.Disabled, report.Services.Single(s => s.Service == ServiceNames.ServerRecords).State);
                Assert.True(report.Services.Single(s => s.Service == ServiceNames.PeerChannel).IsUsable);
            }
        }

        [Fact]
        public void SteamBackendConstantValueChangesItsFingerprint()
        {
            using var view = new CecilView(Managed);
            var type = view.FindTypeDefinition(Assemblies.Valheim, "OnlineBackendType");
            if (type == null) return;
            var before = OfflineChecker.MakeBaseline(OfflineChecker.Run(Catalog.Main, view, null, null));
            type.Fields.Single(f => f.Name == "Steamworks").Constant = 999;
            var report = OfflineChecker.Run(Catalog.Main, view, before, null);
            Assert.Equal(BodyStatus.Changed, report.Results.Single(r => r.Entry.Id == "net.steam-backend").Body.Status);
        }

        [Fact]
        public void ServiceNamesMatchTheCatalog()
        {
            Assert.Equal(new[] { ServiceNames.Motion, ServiceNames.Wind, ServiceNames.TestInput, ServiceNames.Diagnostics, ServiceNames.Health, ServiceNames.Items, ServiceNames.Bodies, ServiceNames.LooseBodies, ServiceNames.EquipCompletion, ServiceNames.PlayerContacts, ServiceNames.PlayerSpeed, ServiceNames.PlayerKnockback, ServiceNames.MeleeReach, ServiceNames.PlayerPose, ServiceNames.SurfaceFootprints, ServiceNames.OrientedPresentation, ServiceNames.TraversalInput, ServiceNames.Growth, ServiceNames.PeerChannel, ServiceNames.AdminListGuard, ServiceNames.OwnerRequests, ServiceNames.WorldClock, ServiceNames.DamageCredit, ServiceNames.ServerRecords, ServiceNames.BodyHolds },
                ServiceCatalog.All.Select(s => s.Id));
        }

        [Fact]
        public void EveryDeclarationPointsAtItsSourceLine()
        {
            string root = RepoRoot();
            foreach (Dependency d in Catalog.Main.Entries)
            {
                Match m = Regex.Match(d.DeclaredAt, @"^(src/Volund/Registry/Dependencies/\w+\.cs):(\d+)$");
                Assert.True(m.Success, $"{d.Id}: unexpected declaration location '{d.DeclaredAt}'");
                string[] lines = File.ReadAllLines(Path.Combine(root, m.Groups[1].Value));
                int line = int.Parse(m.Groups[2].Value);
                string window = string.Join("\n", lines.Skip(Math.Max(0, line - 8)).Take(8));
                Assert.True(window.Contains("\"" + d.Id + "\""), $"{d.Id}: id not found near {d.DeclaredAt}");
                Assert.Contains(".", d.Handle);
            }
        }

        [Fact]
        public void EveryAssumptionNamesAScenarioAndWatchesMethods()
        {
            foreach (AssumptionDependency a in Catalog.Main.Entries.OfType<AssumptionDependency>())
            {
                Assert.Matches(@"^volund\.[a-z0-9.-]+$", a.Scenario);
                Assert.NotEmpty(a.Watch);
                Assert.All(a.Watch, w => Assert.IsType<MethodDependency>(w));
            }
        }

        [Fact]
        public void DeclaredTypeNamesAreCanonical()
        {
            foreach (Dependency d in Catalog.Main.Entries)
            {
                IEnumerable<string> types = d switch
                {
                    MethodDependency m => m.Parameters.Select(p => p.Type).Append(m.Returns),
                    FieldDependency f => new[] { f.FieldType },
                    PropertyDependency p => new[] { p.PropertyType },
                    _ => new string[0],
                };
                Assert.All(types, t => Assert.Equal(TypeNames.Canonicalize(t), t));
            }
            Assert.Equal("float", TypeNames.Canonicalize("System.Single"));
            Assert.Equal("System.Collections.Generic.List<EnvSetup>", TypeNames.Canonicalize("System.Collections.Generic.List< EnvSetup >"));
            Assert.Equal("System.Collections.Generic.Dictionary<string,int[]>", TypeNames.Canonicalize("System.Collections.Generic.Dictionary<System.String, System.Int32[]>"));
        }

        [Fact]
        public void InvalidDeclarationsAreRejected()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Catalog.Build(FixtureServices.All, typeof(BadDeclarations)));
            Assert.Contains("duplicate id 'dup'", ex.Message);
            Assert.Contains("must be lower case", ex.Message);
            Assert.Contains("belongs to no service", ex.Message);
            Assert.Contains("unknown service 'stranger'", ex.Message);
        }

        private static class BadDeclarations
        {
            internal static readonly FieldDependency A = Declare.Field("dup", "x", "a", "T", "f", Scope.Instance, "int", new[] { Need.Required(FixtureServices.Walk) });
            internal static readonly FieldDependency B = Declare.Field("dup", "x", "a", "T", "g", Scope.Instance, "int", new[] { Need.Required(FixtureServices.Walk) });
            internal static readonly FieldDependency C = Declare.Field("Bad_Id", "x", "a", "T", "h", Scope.Instance, "int", new[] { Need.Required(FixtureServices.Walk) });
            internal static readonly FieldDependency D = Declare.Field("no-service", "x", "a", "T", "i", Scope.Instance, "int", new Need[0]);
            internal static readonly FieldDependency E = Declare.Field("stranger", "x", "a", "T", "j", Scope.Instance, "int", new[] { Need.Required(new Service("stranger", "?")) });
        }

        [Fact]
        public void VolundProjectReferencesNoConsumer()
        {
            string csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Volund", "Volund.csproj"));
            var references = System.Xml.Linq.XDocument.Parse(csproj).Descendants("ProjectReference");
            Assert.Equal("../Volund.Contracts/Volund.Contracts.csproj", (string)Assert.Single(references).Attribute("Include"));
            var contracts = System.Xml.Linq.XDocument.Load(Path.Combine(RepoRoot(), "src", "Volund.Contracts", "Volund.Contracts.csproj"));
            Assert.Empty(contracts.Descendants("ProjectReference"));
            Assert.Empty(contracts.Descendants("Reference"));
            Assert.Empty(contracts.Descendants("PackageReference"));
            Assert.DoesNotContain("Publicize", csproj);
        }

        [Fact]
        public void PluginIdIsDefinedExactlyOnce()
        {
            string root = RepoRoot();
            var hits = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(Path.Combine(root, "tools"), "*.cs", SearchOption.AllDirectories))
                .Concat(Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories))
                .Concat(Directory.EnumerateFiles(Path.Combine(root, "examples"), "*.cs", SearchOption.AllDirectories))
                .Where(f => !f.Contains("/bin/") && !f.Contains("/obj/"))
                .SelectMany(f => File.ReadAllLines(f).Select((l, i) => (f, i, l)))
                .Where(x => x.l.Contains("\"" + PluginIdentity.Guid + "\""))
                .ToList();
            var hit = Assert.Single(hits);
            Assert.EndsWith(Path.Combine("src", "Volund", "PluginIdentity.cs"), hit.f);
            Assert.Equal(PluginIdentity.Guid, Api.PluginGuid);
        }

        [Fact]
        public void RealGameResolvesEverySeededEntry()
        {
            string managed = RegistryTests.Managed;
            if (!File.Exists(Path.Combine(managed, "assembly_valheim.dll"))) return;
            using var view = new CecilView(managed);
            string baselinePath = Path.Combine(RepoRoot(), "src", "Volund", "Registry", "baseline.json");
            CheckReport report = OfflineChecker.Run(Catalog.Main, view, Baseline.Load(baselinePath), baselinePath);
            var broken = report.Results.Where(r => r.IsFailure).Select(r => $"{r.Entry.Id}: {r.Detail}").ToList();
            Assert.True(broken.Count == 0, "Entries no longer match the game (see docs/volund-update-runbook.md):\n" + string.Join("\n", broken));
            Assert.All(report.Results.Where(r => r.Entry is MethodDependency), r =>
            {
                if (r.Native is Mono.Cecil.MethodDefinition method && (method.IsInternalCall || method.IsAbstract))
                    Assert.Equal(BodyStatus.NoBody, r.Body.Status);
                else Assert.NotNull(r.Body?.Current);
            });
        }
    }

    public class ReleaseAndCoverageTests
    {
        [Fact]
        public void ReleaseGuardRefusesThePlaceholder()
        {
            Assert.Equal("knowitallking" + ".volund", PluginIdentity.Guid);
            Assert.Null(ReleaseGuard.Evaluate(PluginIdentity.Guid));
            Assert.NotNull(ReleaseGuard.Evaluate(PluginIdentity.PlaceholderPrefix + "volund"));
            Assert.NotNull(ReleaseGuard.Evaluate("placeholder.anything"));
            Assert.NotNull(ReleaseGuard.Evaluate(""));
            Assert.Null(ReleaseGuard.Evaluate("someone.volund"));
        }

        [Fact]
        public void ReleaseGuardReadsTheBuiltAttribute()
        {
            var err = new StringWriter();
            Assert.Equal(CheckReport.ExitPlaceholder, Program.Run(new[] { "release-guard", "--volund", Fixture.FakeVolund("GUID_PLACEHOLDER") }, new StringWriter(), err));
            Assert.Contains("still the placeholder", err.ToString());
            Assert.Equal(CheckReport.ExitOk, Program.Run(new[] { "release-guard", "--volund", Fixture.FakeVolund() }, new StringWriter(), new StringWriter()));
        }

        [Fact]
        public void ReleaseGuardMatchesTheConfiguredIdentityOfTheBuiltPlugin()
        {
            string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
            if (!File.Exists(dll)) return;
            int expected = ReleaseGuard.Evaluate(PluginIdentity.Guid) == null ? CheckReport.ExitOk : CheckReport.ExitPlaceholder;
            Assert.Equal(expected, Program.Run(new[] { "release-guard", "--volund", dll }, new StringWriter(), new StringWriter()));
        }

        [Fact]
        public void CoverageAcceptsTypeReferencesOnly()
        {
            var output = new StringWriter();
            Assert.Equal(CheckReport.ExitOk, Program.Run(new[] { "coverage", "--assemblies", Fixture.CoverageGame, "--server-assemblies", Fixture.CoverageGame, "--volund", Fixture.FakeVolund(), "--client-baseline", OfflineCheckerTests.FixtureBaseline, "--server-baseline", OfflineCheckerTests.FixtureBaseline }, output, new StringWriter(), FixtureDependencies.Catalog()));
        }

        [Theory]
        [InlineData("client")]
        [InlineData("server")]
        public void CoverageRequiresBothMethodInventories(string role)
        {
            var incomplete = Baseline.Load(OfflineCheckerTests.FixtureBaseline);
            incomplete.Methods.Remove("character.update-walking");
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "baseline.json");
            incomplete.Save(path);
            var output = new StringWriter();
            Assert.Equal(CheckReport.ExitBroken, Program.Run(new[] { "coverage", "--assemblies", Fixture.CoverageGame, "--server-assemblies", Fixture.CoverageGame, "--volund", Fixture.FakeVolund(),
                "--client-baseline", role == "client" ? path : OfflineCheckerTests.FixtureBaseline,
                "--server-baseline", role == "server" ? path : OfflineCheckerTests.FixtureBaseline },
                output, new StringWriter(), FixtureDependencies.Catalog()));
            Assert.Contains("missing " + role + " baseline record", output.ToString());
        }

        [Fact]
        public void CoverageRejectsDirectGameAccessAndAttributePatches()
        {
            var output = new StringWriter();
            int exit = Program.Run(new[] { "coverage", "--assemblies", Fixture.CoverageGame, "--server-assemblies", Fixture.CoverageGame, "--volund", Fixture.FakeVolund("VIOLATIONS") }, output, new StringWriter(), FixtureDependencies.Catalog());
            Assert.Equal(CheckReport.ExitBroken, exit);
            string text = output.ToString();
            Assert.Contains("calls Character.IsReady()", text);
            Assert.Contains("[declared as character.is-ready]", text);
            Assert.Contains("calls Character.get_Count()", text);
            Assert.Contains("[HarmonyPatch]", text);
        }
    }

    public class JsonWriterTests
    {
        [Fact]
        public void WritesValidEscapedJson()
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("a", "x\"y\\z\n").Prop("b", 3).Prop("c", true).Prop("d", (string)null).Prop("e", new[] { "p", "q" });
            w.Name("f").BeginArray().EndArray().Name("g").BeginObject().EndObject().EndObject();
            var doc = System.Text.Json.JsonDocument.Parse(w.ToString()).RootElement;
            Assert.Equal("x\"y\\z\n", doc.GetProperty("a").GetString());
            Assert.Equal(3, doc.GetProperty("b").GetInt32());
            Assert.Equal(2, doc.GetProperty("e").GetArrayLength());
            Assert.Equal(0, doc.GetProperty("f").GetArrayLength());
        }
    }
}

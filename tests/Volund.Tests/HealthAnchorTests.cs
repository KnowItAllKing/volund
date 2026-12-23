using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Control;
using Volund.Check;
using Volund.Checking;
using Volund.Registry.Dependencies;

namespace Volund.Tests;

[Collection(SerialState.Name)]
public class HealthAnchorTests
{
    [Fact]
    public void FloorHookInstallationFailureUsesTheFloorFaultBoundary()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var install = health.Methods.Single(m => m.Name == "Install");
        var callback = Assert.Single(install.Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.MethodReference>(),
            m => m.Name.Contains("<Install>") && m.Parameters.Count == 1);
        Assert.Contains(callback.Resolve().Body.Instructions,
            i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "SwitchFloorsOff");
        var floorFault = health.Methods.Single(m => m.Name == "SwitchFloorsOff");
        Assert.Contains(floorFault.Body.Instructions, i => Equals(i.Operand, "health.floor"));
        Assert.Contains(floorFault.Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "Degrade");
    }

    [Fact]
    public void StatusDamageFaultsSwitchOffOnlyTheStage()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var off = health.Methods.Single(m => m.Name == "SwitchSplitOff");
        Assert.Contains(health.Fields, f => f.Name == "SplitPart" && Equals(f.Constant, "health.split"));
        Assert.Contains(off.Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "Degrade");
        foreach (var name in new[] { "InstallSplit", "SplitIL", "StatusDamage" })
        {
            var method = health.Methods.Single(m => m.Name == name);
            Assert.Contains(method.Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "SwitchSplitOff");
            Assert.DoesNotContain(method.Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "Fault");
        }
        foreach (var (name, hook) in new[] { ("InstallRoutedEnd", "Finalizer"), ("InstallSplit", "Transpiler") })
        {
            var install = health.Methods.Single(m => m.Name == name).Body.Instructions;
            Assert.Contains(install, i => i.Operand is MethodReference m && m.DeclaringType.Name == "Hooks" && m.Name == hook
                && m.Parameters.Any(p => p.Name == "failure"));
            Assert.Contains(install, i => i.OpCode == OpCodes.Ldftn && ((MethodReference)i.Operand).Resolve().Body.Instructions
                .Any(c => c.Operand is MethodReference m && m.Name == "SwitchSplitOff"));
        }
        var hooks = dll.GetType("Volund.Game.Hooks").Methods.Single(m => m.Name == "Install");
        var handler = Assert.Single(hooks.Body.ExceptionHandlers, h => h.HandlerType == ExceptionHandlerType.Catch);
        var caught = new List<Instruction>();
        for (var i = handler.HandlerStart; i != handler.HandlerEnd; i = i.Next) caught.Add(i);
        int Call(Func<MethodReference, bool> match) => caught.FindIndex(i => i.Operand is MethodReference m && match(m));
        Assert.InRange(Call(m => m.Name == "Invoke" && m.DeclaringType.Name == "Action`1"), 0, Call(m => m.Name == "Fault") - 1);
        Assert.Contains(dll.GetType("Volund.Game.Hooks").Methods.Single(m => m.Name == Assert.IsType<MethodDefinition>(
                caught[Call(m => m.DeclaringType.Name == "Hooks" && m.Name != "Install")].Operand).Name).Body.Instructions,
            i => i.Operand is MethodReference m && m.DeclaringType.Name == "Harmony" && m.Name == "Unpatch");
    }

    [Fact]
    public void ARoutedHitEndsWhetherOrNotTheStageIsInstalled()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var end = health.Methods.Single(m => m.Name == "InstallRoutedEnd").Body.Instructions.ToList();
        Assert.Contains(health.Methods.Single(m => m.Name == "Install").Body.Instructions, i => i.Operand is MethodReference { Name: "InstallRoutedEnd" });
        Assert.Contains(end, i => Equals(i.Operand, "EndRouted"));
        int finalizer = end.FindIndex(i => i.Operand is MethodReference { Name: "Finalizer", DeclaringType.Name: "Hooks" });
        Assert.InRange(finalizer, 0, end.FindIndex(i => i.Operand is MethodReference { Name: "InstallSplit" }) - 1);
        Assert.DoesNotContain(end.Take(finalizer), i => i.Operand is MethodReference { Name: "get_Resolved" or "FirstOrDefault" });
        Assert.DoesNotContain(end.Take(finalizer), i => i.OpCode.FlowControl == FlowControl.Return);
    }

    [Fact]
    public void TheStageGoesInOnlyAfterTheRoutedCheckpoint()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var split = health.Methods.Single(m => m.Name == "SplitIL").Body.Instructions;
        Assert.Contains(split, i => Equals(i.Operand, "ContinueRouted"));
        Assert.Contains(split, i => i.Operand is string text && text.Contains("without the routed checkpoint"));
        var install = health.Methods.Single(m => m.Name == "Install").Body.Instructions.ToList();
        int early = install.FindIndex(i => Equals(i.Operand, "EarlyIL"));
        Assert.True(install[early + 2].Operand is MethodReference first && first.DeclaringType.Name == "Hooks" && first.Name == "Transpiler");
        Assert.InRange(early, 0, install.FindIndex(i => i.Operand is MethodReference m && m.Name == "InstallRoutedEnd") - 1);
        var stage = health.Methods.Single(m => m.Name == "InstallSplit").Body.Instructions;
        Assert.Contains(stage, i => i.Operand is MethodReference m && m.DeclaringType.Name == "Hooks" && m.Name == "Transpiler"
            && !m.Parameters.Any(p => p.Name == "priority"));
    }

    [Fact]
    public void EveryStoredLethalMarkerIsTheAcceptedOne()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var stores = dll.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Where(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.DeclaringType.Name == "DamageDelivery" && f.Name == "Marker")
            .ToList();
        Assert.NotEmpty(stores);
        Assert.All(stores, i => Assert.True(i.Previous.Operand is MethodReference m && m.DeclaringType.Name == "LethalMarkers" && m.Name == "Accept"));
    }

    [Fact]
    public void ASubmittedHitLeavesTheMarkerAndCreditOfARunningOne()
    {
        using var dll = CallbackDisciplineTests.Volund();
        bool Stores(Instruction i, string field) => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.DeclaringType.Name == "DamageDelivery" && f.Name == field;
        var code = Assert.Single(dll.GetTypes().Where(t => t.FullName.StartsWith("Volund.Health", StringComparison.Ordinal)).SelectMany(t => t.Methods),
            m => m.HasBody && m.Body.Instructions.Any(i => Stores(i, "Marker"))).Body.Instructions.ToList();
        int asked = code.FindIndex(i => i.Operand is MethodReference { Name: "get_InProgress" });
        int marker = code.FindIndex(i => Stores(i, "Marker")), credit = code.FindIndex(i => Stores(i, "Credit"));
        Assert.InRange(asked, 0, marker - 1);
        Assert.Contains(code.Skip(asked).Take(marker - asked),
            i => i.OpCode.FlowControl == FlowControl.Cond_Branch && code.IndexOf((Instruction)i.Operand) > Math.Max(marker, credit));
    }

    [Fact]
    public void ALethalWriteIsJudgedByWhoLivedBeforeItAndWhatItStored()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var rewrite = health.Methods.Single(m => m.Name == "RewriteApply").Body.Instructions
            .TakeWhile(i => !(i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "Total" })).ToList();
        var put = rewrite.Select(i => i.Operand is FieldReference f && f.DeclaringType.Name == "OpCodes" ? f.Name : i.OpCode == OpCodes.Ldstr ? (string)i.Operand : null)
            .Where(text => text != null).ToList();
        Assert.Equal(new[]
        {
            "Ldloc", "Ldarg_0", "Ldarg_1", "RecordDeath", "Ldloc", "Ldarg_0", "Ldarg_1", "RecordDecrease",
            "Ldarg_0", "Ldarg_1", "ClampWrite", "Ldarg_0", "BeforeDecrease", "Stloc", "Ldarg_0", "AliveBeforeWrite", "Stloc",
        }, put);
        Assert.Equal(new[] { "Single", "Boolean" }, rewrite.Where(i => i.OpCode == OpCodes.Ldtoken && i.Next.Next.Operand is MethodReference { Name: "DeclareLocal" })
            .Select(i => ((TypeReference)i.Operand).Name));
        string Signature(string name)
        {
            var method = health.Methods.Single(m => m.Name == name);
            return method.ReturnType.Name + "(" + string.Join(",", method.Parameters.Select(p => p.ParameterType.Name)) + ")";
        }
        Assert.Equal("Boolean(Character)", Signature("AliveBeforeWrite"));
        Assert.Equal("Void(Boolean,Character,HitData)", Signature("RecordDeath"));
    }

    [Fact]
    public void ALethalWriteStoresItsRecordWhenTheVictimDied()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var record = health.Methods.Single(m => m.Name == "RecordDeath").Body.Instructions.ToList();
        int asked = record.FindIndex(i => i.Operand is MethodReference { Name: "Records", DeclaringType.Name: "LethalWrite" });
        int written = record.FindIndex(i => i.Operand is MethodReference { Name: "WriteDeath" });
        Assert.InRange(asked, 0, written - 1);
        Assert.Equal(OpCodes.Brfalse_S.FlowControl, record[asked + 1].OpCode.FlowControl);
        Assert.True(record.IndexOf((Instruction)record[asked + 1].Operand) > written);
        Assert.Contains(health.Methods.Single(m => m.Name == "WriteDeath").Body.Instructions, i => i.OpCode == OpCodes.Ldsfld &&
            i.Operand is FieldReference { Name: "Write" });
    }

    [Fact]
    public void AnEarlierDeathIsForgottenBeforeTheNextWriteAndOnRecovery()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var all = health.NestedTypes.SelectMany(t => t.Methods).Concat(health.Methods).Where(m => m.HasBody).ToList();
        bool Forgets(MethodDefinition m) => m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "DropEarlierDeath" }) &&
            m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "ForgetDeath" });
        Assert.Equal(new[] { "AliveBeforeWrite", "ClearOnRecovery" }, all.Where(Forgets)
            .Select(m => m.Name.StartsWith('<') ? m.Name.Substring(1, m.Name.IndexOf('>') - 1) : m.Name).OrderBy(n => n, StringComparer.Ordinal));
        var before = all.Single(m => m.Name == "AliveBeforeWrite").Body.Instructions.ToList();
        int dropped = before.FindIndex(i => i.Operand is MethodReference { Name: "DropEarlierDeath" });
        Assert.Equal(FlowControl.Cond_Branch, before[dropped + 1].OpCode.FlowControl);
        Assert.InRange(before.FindIndex(i => i.Operand is MethodReference { Name: "RememberHealth" }),
            dropped + 2, before.IndexOf((Instruction)before[dropped + 1].Operand) - 1);
        var forget = Assert.Single(all, m => m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "RecoverCredit" }));
        Assert.Contains(forget.Body.Instructions, i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "Write" });
    }

    [Fact]
    public void TheGamesHealAsksTheAdmissionBeforeItsWrite()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var rewrite = health.Methods.Single(m => m.Name == "RewriteHeal").Body.Instructions.ToList();
        var put = rewrite.Select(i => i.Operand is FieldReference f && f.DeclaringType.Name == "OpCodes" ? f.Name : i.OpCode == OpCodes.Ldstr ? (string)i.Operand : null)
            .Where(text => text != null).SkipWhile(text => text != "AdmitHeal");
        Assert.Equal(new[] { "AdmitHeal", "Dup", "Starg_S", "Ldc_R4", "Bgt", "Ret" }, put);
        Assert.Contains(rewrite, i => i.Operand is MethodReference { Name: "InsertRange" });
        var admission = health.Methods.Single(m => m.Name == "AdmitHeal").Body.Instructions;
        Assert.Contains(admission, i => i.Operand is MethodReference { Name: "AdmitHeal", DeclaringType.Name: "HealthBoundary" });
        Assert.Contains(health.Methods.Single(m => m.Name == "HealIL").Body.Instructions, i => i.Operand is MethodReference { Name: "Rewrite" });
    }

    [Theory]
    [InlineData("AliveBeforeWrite")]
    [InlineData("RecordDeath")]
    public void TheTwoDeathChecksAllocateNothingThemselves(string name)
    {
        using var dll = CallbackDisciplineTests.Volund();
        Assert.DoesNotContain(dll.GetType("Volund.Health").Methods.Single(m => m.Name == name).Body.Instructions,
            i => i.OpCode == OpCodes.Newobj || i.OpCode == OpCodes.Newarr || i.OpCode == OpCodes.Box);
    }

    [Fact]
    public void TeardownRemovesTheStageBeforeItsCheckpoint()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var stage = health.Methods.Single(m => m.Name == "InstallSplit").Body.Instructions.ToList();
        int transpiler = stage.FindIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "Hooks" && m.Name == "Transpiler");
        Assert.Equal("SplitIL", stage.Take(transpiler).Last(i => i.OpCode == OpCodes.Ldstr).Operand);
        Assert.True(stage[transpiler + 1].OpCode == OpCodes.Stsfld && stage[transpiler + 1].Operand is FieldReference kept && kept.Name == "s_splitHook");
        var remove = health.Methods.Single(m => m.Name == "RemoveSplitBeforeItsCheckpoint").Body.Instructions.ToList();
        int read = remove.FindIndex(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f && f.Name == "s_splitHook");
        int dispose = remove.FindIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "Hook" && m.Name == "Dispose");
        int clear = remove.FindIndex(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f && f.Name == "s_splitHook");
        Assert.InRange(read, 0, dispose - 1);
        Assert.InRange(dispose, 0, clear - 1);
        var shutdown = health.Methods.Single(m => m.Name == "Shutdown").Body.Instructions;
        Assert.Equal("RemoveSplitBeforeItsCheckpoint", shutdown.Select(i => i.Operand).OfType<MethodReference>().First().Name);
        var teardown = Assert.Single(dll.GetTypes().SelectMany(t => t.Methods), m => m.HasBody &&
            m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == "Hooks" && r.Name == "UnpatchAll"))
            .Body.Instructions.ToList();
        int healthDown = teardown.FindIndex(i => i.Operand is MethodReference r && r.DeclaringType.Name == "Health" && r.Name == "Shutdown");
        int unpatch = teardown.FindIndex(i => i.Operand is MethodReference r && r.DeclaringType.Name == "Hooks" && r.Name == "UnpatchAll");
        Assert.InRange(healthDown, 0, unpatch - 1);
    }

    [Fact]
    public void TheStageIsRewrittenThroughATestOutageButNotAfterAFault()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var split = dll.GetType("Volund.Health").Methods.Single(m => m.Name == "SplitIL").Body.Instructions;
        Assert.Contains(split, i => i.Operand is MethodReference m && m.Name == "UsableWithoutTestOutages");
        Assert.DoesNotContain(split, i => i.Operand is MethodReference m && m.Name == "IsUsable");
        ServiceStates.Reset(Registry.Catalog.Main.Services.Select(s => s.Id));
        ServiceStates.Publish(new[] { new ServiceStatus(ServiceNames.Health, ServiceState.Available, null, "") });
        try
        {
            var outage = ServiceStates.Inject(ServiceNames.Health, "check");
            Assert.False(Api.IsUsable(ServiceNames.Health));
            Assert.True(ServiceStates.UsableWithoutTestOutages(ServiceNames.Health));
            ServiceStates.RestoreInjected(ServiceNames.Health, outage);
            ServiceStates.Fault(ServiceNames.Health, "check", new InvalidOperationException("check"));
            Assert.False(ServiceStates.UsableWithoutTestOutages(ServiceNames.Health));
        }
        finally { ServiceStates.Reset(Registry.Catalog.Main.Services.Select(s => s.Id)); }
    }

    [Fact]
    public void AThrowInTheHitSettlesTheSplitPaymentFalse()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var end = dll.GetType("Volund.Health").Methods.Single(m => m.Name == "EndRouted");
        var thrown = Assert.Single(end.Parameters, p => p.Name == "__exception");
        Assert.Equal("System.Exception", thrown.ParameterType.FullName);
        Assert.Contains(end.Body.Instructions, i => i.Operand is MethodReference { Name: "EndRouted", DeclaringType.Name: "DamageDeliveries`2" });

        var deliveries = new DamageDeliveries<object, object>();
        object victim = new(), hit = new();
        var payment = deliveries.Get(victim, hit).SplitPayment = new DamageDelivery { Applied = true };
        var answers = new List<bool>();
        payment.Accepted(new ConsumerAction<bool>(answers.Add));
        deliveries.EndRouted(victim, hit, null, true, new CallbackGuard(_ => { }), _ => { });
        Assert.Equal(new[] { false }, answers);
    }

    [Fact]
    public void AHookFailureReachesTheCallersFailureCallback()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var install = dll.GetType("Volund.Game.Hooks").Methods.Single(m => m.Name == "Install" && m.Parameters.Any(p => p.Name == "failure"));
        var callback = install.Parameters.Single(p => p.Name == "failure");
        var handler = Assert.Single(install.Body.ExceptionHandlers, h => h.HandlerType == ExceptionHandlerType.Catch);
        var caught = handler.HandlerStart;
        Assert.True(caught.OpCode.Code is Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3,
            $"The catch starts with {caught}, not by storing the exception.");
        var exception = caught.Operand as VariableDefinition ?? install.Body.Variables[caught.OpCode.Code - Code.Stloc_0];
        var body = new List<Instruction>();
        for (var i = handler.HandlerStart; i != handler.HandlerEnd; i = i.Next) body.Add(i);
        var invoke = Assert.Single(body, i => i.Operand is MethodReference m && m.Name == "Invoke" && m.DeclaringType.Name == "Action`1");
        var argument = invoke.Previous;
        Assert.True(argument.Operand == exception || argument.OpCode.Code - Code.Ldloc_0 == exception.Index && argument.OpCode.Code is >= Code.Ldloc_0 and <= Code.Ldloc_3,
            $"The callback receives {argument}, not the caught exception.");
        Assert.True(argument.Previous.Operand == callback || argument.Previous.OpCode.Code - Code.Ldarg_0 == callback.Sequence && argument.Previous.OpCode.Code is >= Code.Ldarg_0 and <= Code.Ldarg_3,
            $"Install invokes {argument.Previous}, not its failure argument.");
    }

    [Theory]
    [ClientBuildData("game")]
    [InlineData("server")]
    public void MissingApplyCallInDamageTranspilerFaultsOnlyHealth(string build)
    {
        string file = Path.Combine(Path.GetDirectoryName(RegistryTests.Managed), build, "assembly_valheim.dll");
        Assert.True(File.Exists(file), $"Required {build} references missing: {file}. Configure VolundRefs for both builds.");
        using var view = new CecilView(Path.GetDirectoryName(file));
        var target = Assert.IsType<MethodDefinition>(EntryChecker.Check(HealthDependencies.RpcDamage, view, CheckMode.Offline).Native);
        var apply = Assert.IsType<MethodDefinition>(EntryChecker.Check(HealthDependencies.Apply, view, CheckMode.Offline).Native);
        var code = target.Body.Instructions.ToList();
        bool CallsApply(Instruction i) => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt)
            && i.Operand is MethodReference m && m.FullName == apply.FullName && m.Resolve() == apply;
        int anchor = HealthRewrite.CallIndex(code, CallsApply, HealthDependencies.Apply, 1);
        code.RemoveAt(anchor);
        ServiceStates.Reset(Registry.Catalog.Main.Services.Select(s => s.Id));
        ServiceStates.Publish(new[] { new ServiceStatus(ServiceNames.Health, ServiceState.Available, null, ""),
            new ServiceStatus(ServiceNames.Motion, ServiceState.Available, null, "") });
        try
        {
            var result = HealthRewrite.Apply(HealthDependencies.RpcDamage, code, () =>
            {
                HealthRewrite.CallIndex(code, CallsApply, HealthDependencies.Apply, 1);
                return new List<Instruction>();
            });
            Assert.Same(code, result);
            Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Health));
            Assert.Contains(HealthDependencies.RpcDamage.Id, Api.GetStatus(ServiceNames.Health).Summary);
            Assert.Equal(ServiceState.Available, Api.GetState(ServiceNames.Motion));
        }
        finally { ServiceStates.Reset(Registry.Catalog.Main.Services.Select(s => s.Id)); }
    }

    [Fact]
    public void InstalledHealthTranspilersUseTheFaultBoundary()
    {
        string path = Path.Combine(RegistryTests.RepoRoot(), "src/Volund/bin", RegistryTests.Configuration, "Volund.dll");
        using var module = ModuleDefinition.ReadModule(path);
        var health = module.GetType("Volund.Health");
        var installs = health.Methods.Single(m => m.Name == "Install").Body.Instructions
            .Where(i => i.Operand is MethodReference m && m.DeclaringType.FullName == "Volund.Game.Hooks" && m.Name == "Transpiler").ToList();
        Assert.NotEmpty(installs);
        foreach (var install in installs)
        {
            Assert.Equal("Patch", Assert.IsAssignableFrom<MethodReference>(install.Previous.Operand).Name);
            string name = Assert.IsType<string>(install.Previous.Previous.Operand);
            var method = health.Methods.Single(m => m.Name == name);
            if (Calls(method, health.FullName, "ReplaceCall"))
                method = health.Methods.Single(m => m.Name == "ReplaceCall");
            Assert.True(Calls(method, health.FullName, "Rewrite"), $"{name} bypasses Health.Rewrite");
        }
        Assert.True(Calls(health.Methods.Single(m => m.Name == "Rewrite"), "Volund.Checking.HealthRewrite", "Apply"));

        using var hooks = new HitHooks();
        var parts = hooks.Installed().Where(p => p.Kind == "Transpiler" && p.Method.DeclaringType.FullName == health.FullName &&
            (p.Target.Id.StartsWith("health.tick.", StringComparison.Ordinal) || p.Target.Id == "health.tomb")).ToList();
        Assert.Equal(new[] { "health.tick.burning", "health.tick.poison", "health.tick.smoke", "health.tick.stats", "health.tick.wet", "health.tomb" },
            parts.Select(p => p.Target.Id).OrderBy(id => id, StringComparer.Ordinal));
        foreach (var part in parts)
        {
            Assert.Contains(part.Method.Body.Instructions, i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f &&
                $"{f.DeclaringType.Name}.{f.Name}" == part.Target.Handle);
            Assert.True(ReachesPart(part.Method, 3), $"{part.Method.Name} would turn all of health off");
        }
        var partHook = health.Methods.Single(m => m.Name == "InstallPart");
        Assert.Contains(partHook.Body.Instructions, i => i.OpCode == OpCodes.Ldftn &&
            Calls(((MethodReference)i.Operand).Resolve(), "Volund.Checking.HealthRewrite", "SwitchOff"));

        static bool ReachesPart(MethodDefinition method, int depth) => !Calls(method, "Volund.Health", "Rewrite") &&
            (Calls(method, "Volund.Health", "RewritePart") || depth > 0 && method.Body.Instructions.Any(i => i.OpCode == OpCodes.Call &&
                i.Operand is MethodReference m && m.DeclaringType.FullName == "Volund.Health" && ReachesPart(m.Resolve(), depth - 1)));

        static bool Calls(MethodDefinition caller, string type, string name) => caller.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Call && i.Operand is MethodReference m && m.DeclaringType.FullName == type && m.Name == name);
    }

    [Fact]
    public void DamageTextGateFollowsTheMinimumHitReturn()
    {
        string path = Path.Combine(RegistryTests.Managed,  "assembly_valheim.dll");
        using var module = ModuleDefinition.ReadModule(path);
        var code = module.GetType("Character").Methods.Single(m => m.Name == "ApplyDamage").Body.Instructions.ToList();
        int total = code.FindIndex(i => i.OpCode == OpCodes.Stloc_1);
        int gate = code.FindIndex(total + 1, i => i.OpCode == OpCodes.Ldarg_2);
        Assert.True(gate > total);
        Assert.Equal(OpCodes.Ret, code[gate - 1].OpCode);
        int display = code.FindIndex(gate, i => i.Operand is MethodReference m && m.DeclaringType.Name == "DamageText" && m.Name == "ShowText");
        Assert.True(display > gate);
        Assert.Contains(code.GetRange(gate, display - gate), i => i.OpCode == OpCodes.Ldloc_0);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("ambiguous")]
    [InlineData("missing")]
    public void MatchScaledLossStoreInNativeApplyDamage(string shape)
    {
        string path = Path.Combine(RegistryTests.Managed,  "assembly_valheim.dll");
        if (!File.Exists(path)) return;
        using var module = ModuleDefinition.ReadModule(path);
        var code = module.GetType("Character").Methods.Single(m => m.Name == "ApplyDamage").Body.Instructions.ToList();
        bool IsTotal(int i) => code[i].Operand is MethodReference m && m.DeclaringType.Name == "HitData" && m.Name == "GetTotalDamage";
        int index = code.FindIndex(i => i.OpCode == OpCodes.Stloc_1) - 1;
        var original = code[index];
        Assert.True(IsTotal(index));
        if (shape == "missing") code.RemoveAt(index + 1);
        if (shape is "before" or "after" or "ambiguous")
        {
            int insert = shape == "before" ? index : index + 2;
            code.InsertRange(insert, new[] { Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Callvirt, (MethodReference)original.Operand),
                Instruction.Create(shape == "ambiguous" ? OpCodes.Stloc_1 : OpCodes.Pop) });
        }
        int found = HealthAnchors.ScaledTotal(code.Count, IsTotal, i => code[i].OpCode == OpCodes.Stloc_1);
        if (shape is "ambiguous" or "missing") Assert.Equal(-1, found);
        else Assert.Same(original, code[found]);
    }
}

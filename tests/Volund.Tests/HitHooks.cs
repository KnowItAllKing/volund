using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Check;
using Volund.Checking;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Tests;

/// <summary>Finds, in the built Volund.dll, every method of Volund's that runs inside a game call whose exception Volund
/// forgives: damage, routed damage, heal, the notice of a changed inventory, and an item's load.</summary>
internal sealed class HitHooks : IDisposable
{
    internal sealed record Patch(string Kind, MethodDependency Target, MethodDefinition Method);

    private const string HooksType = "Volund.Game.Hooks";
    private readonly ModuleDefinition _volund = CallbackDisciplineTests.Volund();
    private readonly CecilView _game = new CecilView(RegistryTests.Managed);
    private readonly Dictionary<string, MethodDependency> _entries =
        Catalog.Main.Entries.OfType<MethodDependency>().ToDictionary(e => e.Handle);

    internal ModuleDefinition Volund => _volund;

    public void Dispose()
    {
        _volund.Dispose();
        _game.Dispose();
    }

    internal static MethodDefinition Resolve(MethodReference m)
    {
        try { return m?.Resolve(); }
        catch (AssemblyResolutionException) { return null; }
    }

    private static TypeDefinition Outermost(TypeDefinition t)
    {
        while (t.DeclaringType != null) t = t.DeclaringType;
        return t;
    }

    private static MethodDefinition Named(TypeDefinition owner, string name)
    {
        var found = owner.Methods.Where(m => m.Name == name && m.HasBody).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    private static bool IsHooksCall(Instruction i) =>
        i.Operand is MethodReference m && m.DeclaringType.FullName == HooksType && m.Name is "Prefix" or "Postfix" or "Finalizer" or "Transpiler";

    private static bool TakesTargetAndPatch(MethodReference m) =>
        m.Parameters.Any(p => p.ParameterType.Name == nameof(MethodDependency)) &&
        m.Parameters.Any(p => p.ParameterType.FullName == "System.String");

    internal Dictionary<MethodDefinition, string> Running()
    {
        var inside = InsideForgivenCalls();
        var found = new Dictionary<MethodDefinition, string>();
        foreach (var patch in Installed())
        {
            if (patch.Method.DeclaringType.FullName != "Volund.Health" && !inside.Contains(Native(patch.Target))) continue;
            if (patch.Kind != "Transpiler") found.TryAdd(patch.Method, "patched onto " + patch.Target.Id);
            else foreach (var called in Inserted(patch.Method)) found.TryAdd(called, $"called by {patch.Method.Name}'s rewrite of {patch.Target.Id}");
        }
        return found;
    }

    /// <summary>A hook call whose target or patch is not written beside it is paired with every target or patch its method
    /// names, so that none is missed.</summary>
    internal List<Patch> Installed()
    {
        var all = _volund.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody && m.DeclaringType.FullName != HooksType).ToList();
        var helpers = all.Where(m => TakesTargetAndPatch(m) && m.Body.Instructions.Any(IsHooksCall)).ToHashSet();
        string Kind(MethodReference called) => helpers.FirstOrDefault(h => h == Resolve(called)) is { } helper
            ? string.Join("/", helper.Body.Instructions.Where(IsHooksCall).Select(i => ((MethodReference)i.Operand).Name).Distinct()) : called.Name;
        var found = new List<Patch>();
        foreach (var method in all.Except(helpers))
        {
            var owner = Outermost(method.DeclaringType);
            var code = method.Body.Instructions;
            var calls = code.Where(i => IsHooksCall(i) || i.OpCode.FlowControl == FlowControl.Call &&
                Resolve(i.Operand as MethodReference) is { } called && helpers.Contains(called)).ToHashSet();
            if (calls.Count == 0) continue;
            MethodDependency Target(Instruction i) => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f &&
                _entries.TryGetValue(f.DeclaringType.Name + "." + f.Name, out var entry) ? entry : null;
            MethodDefinition Method(Instruction i) => i.OpCode == OpCodes.Ldstr ? Named(owner, (string)i.Operand) : null;
            var everyTarget = code.Select(Target).Where(t => t != null).Distinct().ToList();
            var everyMethod = code.Select(Method).Where(m => m != null).Distinct().ToList();
            var targets = new List<MethodDependency>();
            var methods = new List<MethodDefinition>();
            foreach (var i in code)
            {
                if (Target(i) is { } target)
                {
                    if (i.Next.OpCode != OpCodes.Stelem_Ref) targets.Clear();
                    targets.Add(target);
                }
                if (Method(i) is { } patch) methods.Add(patch);
                if (!calls.Contains(i)) continue;
                var pairs = (targets.Count > 0 ? targets : everyTarget)
                    .SelectMany(t => (methods.Count > 0 ? methods : everyMethod).Select(m => new Patch(Kind((MethodReference)i.Operand), t, m))).ToList();
                Assert.True(pairs.Count > 0, $"{method.FullName} installs a hook whose target or patch this test cannot read.");
                found.AddRange(pairs);
                targets.Clear();
                methods.Clear();
            }
        }
        return found.Distinct().ToList();
    }

    internal static List<MethodDefinition> Closures(MethodDefinition m) => m.Body.Instructions
        .Where(i => i.OpCode == OpCodes.Ldftn).Select(i => ((MethodReference)i.Operand).Resolve()).ToList();

    internal static List<MethodDefinition> Inserted(MethodDefinition transpiler)
    {
        var owner = Outermost(transpiler.DeclaringType);
        var seen = new HashSet<MethodDefinition> { transpiler };
        var queue = new Queue<MethodDefinition>(seen);
        var found = new List<MethodDefinition>();
        while (queue.Count > 0)
            foreach (var i in queue.Dequeue().Body.Instructions)
            {
                if (i.OpCode == OpCodes.Ldstr && Named(owner, (string)i.Operand) is { } named) found.Add(named);
                Assert.False(i.Operand is MethodReference { Name: "Call" or "CallClosure" or "EmitDelegate" } put &&
                    put.DeclaringType.Namespace == "HarmonyLib" && put.Parameters[0].ParameterType.FullName != "System.Type",
                    $"{transpiler.Name} puts in a call that this test cannot read; name the method.");
                if (Resolve(i.Operand as MethodReference) is not { HasBody: true } called || Outermost(called.DeclaringType) != owner) continue;
                var bodies = i.OpCode == OpCodes.Newobj && called.DeclaringType.Name.Contains('<') ? called.DeclaringType.Methods.ToArray() : [called];
                foreach (var body in bodies) if (body.HasBody && seen.Add(body)) queue.Enqueue(body);
            }
        return found.Distinct().ToList();
    }

    internal HashSet<MethodDefinition> InsideForgivenCalls()
    {
        var types = _game.Assembly(Registry.Dependencies.Assemblies.Valheim).MainModule.GetTypes();
        var overrides = new Dictionary<string, List<MethodDefinition>>();
        foreach (var m in types.SelectMany(t => t.Methods).Where(m => m.IsVirtual && m.HasBody))
        {
            if (!overrides.TryGetValue(m.Name, out var same)) overrides[m.Name] = same = new List<MethodDefinition>();
            same.Add(m);
        }
        bool Overrides(MethodDefinition m, MethodDefinition of)
        {
            if (m.Parameters.Count != of.Parameters.Count) return false;
            for (var t = m.DeclaringType; t != null; t = t.BaseType as TypeDefinition) if (t == of.DeclaringType) return true;
            return false;
        }
        var roots = new[] { HealthDependencies.Damage, HealthDependencies.Apply, HealthDependencies.Heal, ItemDependencies.Changed, ItemDependencies.Load }.Select(Native)
            .Concat(types.SelectMany(t => t.Methods).Where(m => m.Name is "OnInventoryChanged" or "OnContainerChanged")).ToList();
        var seen = new HashSet<MethodDefinition>(roots);
        var queue = new Queue<MethodDefinition>(roots);
        while (queue.Count > 0)
        {
            var at = queue.Dequeue();
            foreach (var i in at.Body.Instructions)
            {
                var next = new List<MethodDefinition>();
                if (i.OpCode == OpCodes.Ldstr && Named(at.DeclaringType, (string)i.Operand) is { } rpc) next.Add(rpc);
                if (i.OpCode.FlowControl == FlowControl.Call && Resolve(i.Operand as MethodReference) is { } called && called.Module == at.Module)
                {
                    next.Add(called);
                    if (i.OpCode == OpCodes.Callvirt && called.IsVirtual && overrides.TryGetValue(called.Name, out var same))
                        next.AddRange(same.Where(m => Overrides(m, called)));
                }
                foreach (var m in next.Where(m => m.HasBody && seen.Add(m))) queue.Enqueue(m);
            }
        }
        return seen;
    }

    internal MethodDefinition Native(MethodDependency entry) =>
        EntryChecker.Check(entry, _game, CheckMode.Offline).Native as MethodDefinition;
}

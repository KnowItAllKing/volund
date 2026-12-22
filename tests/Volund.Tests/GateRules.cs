using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

/// <summary>Says what in a method of Volund's can throw past its gates. A gate is a call to <c>ServiceGate</c>, or a try block
/// whose catch-all turns a service or a part of it off.</summary>
internal sealed class GateRules
{
    private readonly ModuleDefinition _volund;
    private readonly Dictionary<MethodDefinition, string> _escapes = new();
    private readonly Dictionary<MethodDefinition, bool> _switchesOff = new();

    internal GateRules(ModuleDefinition volund) => _volund = volund;

    private MethodDefinition Own(Instruction i) =>
        HitHooks.Resolve(i.Operand as MethodReference) is { } m && m.Module == _volund ? m : null;

    private static bool Is(Instruction i, string type, params string[] names) =>
        i.Operand is MethodReference m && m.DeclaringType.FullName == type && names.Contains(m.Name);

    private static bool IsGateCall(Instruction i) => Is(i, "Volund.ServiceGate", "TryRun", "Run");

    private bool SwitchesOff(MethodDefinition m)
    {
        if (m is not { HasBody: true }) return false;
        if (_switchesOff.TryGetValue(m, out bool known)) return known;
        _switchesOff[m] = false;
        return _switchesOff[m] = m.DeclaringType.FullName != "Volund.ServiceGate" && m.Body.Instructions.Any(SwitchesOff);
    }

    private bool SwitchesOff(Instruction i) => Is(i, "Volund.ServiceStates", "Fault", "Degrade") || SwitchesOff(Own(i));

    private static IEnumerable<Instruction> Range(Instruction start, Instruction end)
    {
        for (var i = start; i != null && i != end; i = i.Next) yield return i;
    }

    private HashSet<Instruction> Gated(MethodDefinition m) => m.Body.ExceptionHandlers
        .Where(h => h.HandlerType == ExceptionHandlerType.Catch && h.CatchType.FullName == "System.Exception" &&
            Range(h.HandlerStart, h.HandlerEnd).Any(SwitchesOff))
        .SelectMany(h => Range(h.TryStart, h.TryEnd)).ToHashSet();

    private bool InHandler(MethodDefinition m, Instruction i) => m.Body.ExceptionHandlers
        .Any(h => h.HandlerType == ExceptionHandlerType.Catch && Range(h.HandlerStart, h.HandlerEnd).Contains(i));

    internal static bool Caught(MethodDefinition m, Instruction i) => m.Body.ExceptionHandlers
        .Any(h => h.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter && Range(h.TryStart, h.TryEnd).Contains(i));

    internal bool HasGate(MethodDefinition m) => HasGate(m, new HashSet<MethodDefinition>());

    private bool HasGate(MethodDefinition m, HashSet<MethodDefinition> seen) => m is { HasBody: true } && seen.Add(m) &&
        (Gated(m).Count > 0 || m.Body.Instructions.Any(i => IsGateCall(i) || i.OpCode.FlowControl == FlowControl.Call && HasGate(Own(i), seen)));

    internal string Escape(MethodDefinition m)
    {
        if (!m.HasBody) return m.Name + " has no body";
        if (_escapes.TryGetValue(m, out string known)) return known;
        _escapes[m] = null;
        return _escapes[m] = Escapes(m).FirstOrDefault();
    }

    /// <summary>With <paramref name="fields"/>, reading and writing a field of any object of Volund's counts as safe, for a
    /// method whose own null checks were read.</summary>
    internal IEnumerable<string> Escapes(MethodDefinition m, bool fields = false, Instruction[] except = null)
    {
        var gated = Gated(m);
        foreach (var i in m.Body.Instructions)
            if (!gated.Contains(i) && except?.Contains(i) != true && Throws(m, i, fields) is { } why) yield return $"{m.Name}: {why}";
    }

    private static bool IsDelegate(TypeReference t) =>
        t.FullName.StartsWith("System.Func`", StringComparison.Ordinal) || t.FullName.StartsWith("System.Action", StringComparison.Ordinal) ||
        t.GetElementType() is TypeDefinition { BaseType.FullName: "System.MulticastDelegate" };

    private string Throws(MethodDefinition m, Instruction i, bool fields)
    {
        switch (i.OpCode.Code)
        {
            case Code.Call or Code.Callvirt or Code.Newobj:
                var called = (MethodReference)i.Operand;
                string type = called.DeclaringType.FullName;
                if (IsGateCall(i) || InHandler(m, i) && SwitchesOff(i) || Is(i, "Volund.Api", "IsUsable") || Is(i, "System.Object", "ReferenceEquals", ".ctor")) return null;
                if (called.Name == "get_Count" && type.StartsWith("System.Collections.Generic.", StringComparison.Ordinal)) return null;
                if (i.OpCode.Code == Code.Newobj && IsDelegate(called.DeclaringType)) return null;
                if (Own(i) is { } own) return own.IsAbstract ? "calls " + own.FullName : fields ? Escapes(own, true).FirstOrDefault() : Escape(own);
                return "calls " + type + "::" + called.Name;
            case Code.Ldfld or Code.Ldflda or Code.Stfld:
                var field = (FieldReference)i.Operand;
                var owner = field.DeclaringType as TypeDefinition;
                bool sound = field.DeclaringType.IsValueType || owner != null && owner.Name.Contains('<') ||
                    fields && owner != null || m.HasThis && i.Previous.OpCode == OpCodes.Ldarg_0;
                return sound ? null : "uses " + field.DeclaringType.Name + "." + field.Name;
            case Code.Castclass or Code.Unbox or Code.Unbox_Any or Code.Throw or Code.Rethrow or Code.Calli or Code.Ldvirtftn:
                return i.OpCode.Name;
            default:
                return i.OpCode.Name.StartsWith("ldelem", StringComparison.Ordinal) || i.OpCode.Name.StartsWith("stelem", StringComparison.Ordinal)
                    ? i.OpCode.Name : null;
        }
    }
}

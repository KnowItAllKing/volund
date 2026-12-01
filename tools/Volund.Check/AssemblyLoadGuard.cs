using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Check
{
    /// <summary>Inspect the shipped IL without loading it. Report the caller as well as the forbidden operation.</summary>
    internal static class AssemblyLoadGuard
    {
        internal static List<string> Scan(string dll)
        {
            using var assembly = AssemblyDefinition.ReadAssembly(dll);
            var findings = new List<string>();
            foreach (var module in assembly.Modules)
            {
                var used = new HashSet<MetadataToken>();
                foreach (var caller in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
                {
                    foreach (var instruction in caller.Body.Instructions)
                    {
                        if (instruction.Operand is MethodReference member)
                        {
                            used.Add(member.GetElementMethod().MetadataToken);
                            if (Restricted(member) && !Allowed(caller, member))
                                findings.Add($"{caller.FullName} references {member.FullName}");
                        }
                        else if (instruction.OpCode == OpCodes.Ldstr && QualifiedName((string)instruction.Operand))
                            findings.Add($"{caller.FullName} contains an assembly-qualified name: {instruction.Operand}");
                    }
                }
                foreach (var member in module.GetMemberReferences().OfType<MethodReference>())
                    if (!used.Contains(member.MetadataToken) && Restricted(member))
                        findings.Add($"unattributed member reference: {member.FullName}");
            }
            return findings;
        }

        private static bool QualifiedName(string value) => value.Contains(',') &&
            (value.Contains("Version=", StringComparison.OrdinalIgnoreCase) ||
             value.Contains("Culture=", StringComparison.OrdinalIgnoreCase));

        private static bool Restricted(MethodReference method)
        {
            string name = method.Name;
            bool takesName = method.Parameters.FirstOrDefault()?.ParameterType.MetadataType == MetadataType.String;
            switch (method.DeclaringType.FullName)
            {
                case "System.Reflection.Assembly":
                    return name.StartsWith("Load", StringComparison.Ordinal) || name.StartsWith("ReflectionOnlyLoad", StringComparison.Ordinal)
                        || name is "UnsafeLoadFrom" or "GetTypes" || (name == "GetType" && takesName);
                case "System.AppDomain":
                    return name == "Load" || name.StartsWith("CreateInstance", StringComparison.Ordinal) || name.StartsWith("ExecuteAssembly", StringComparison.Ordinal);
                case "System.Runtime.Loader.AssemblyLoadContext": return name.StartsWith("Load", StringComparison.Ordinal);
                case "System.Activator": return takesName && name.StartsWith("CreateInstance", StringComparison.Ordinal);
                case "System.Type": return (name == "GetType" && takesName) || name is "ReflectionOnlyGetType" or "InvokeMember";
                case "HarmonyLib.AccessTools": return name == "TypeByName" || (takesName && name == "Method");
                case "HarmonyLib.Traverse": return name == "CreateWithType";
                case "BepInEx.Utility": return name == "TryResolveDllAssembly";
                case "System.Delegate": return name is "CreateDelegate" or "DynamicInvoke";
                case "System.Reflection.MethodBase":
                case "System.Reflection.MethodInfo":
                case "System.Reflection.ConstructorInfo": return name is "Invoke" or "CreateDelegate";
                default: return false;
            }
        }

        private static bool Allowed(MethodDefinition caller, MethodReference member)
        {
            if (caller.Module.Assembly.Name.Name != "Volund") return false;
            // The self-check looks up a registry type on a captured Assembly instance. The bindings
            // construct delegates from verified MethodInfo handles. No operation here accepts an assembly name.
            return member.FullName switch
            {
                "System.Type System.Reflection.Assembly::GetType(System.String,System.Boolean)" =>
                    caller.FullName == "Volund.Checking.TypeView Volund.Checking.ReflectionView::FindType(System.String,System.String)",
                "System.Delegate System.Delegate::CreateDelegate(System.Type,System.Object,System.Reflection.MethodInfo)" =>
                    caller.FullName is "TDelegate Volund.Game.Bind::Accessor(Volund.Registry.PropertyDependency,System.Reflection.MethodInfo,System.String)"
                        or "TDelegate Volund.Game.GameMethod`1::get_Call()",
                _ => false
            };
        }
    }
}

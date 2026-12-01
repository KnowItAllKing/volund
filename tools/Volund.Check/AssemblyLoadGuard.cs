using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Check
{
    /// <summary>
    /// Catch accidental loading APIs, type enumeration and native imports in shipped IL. A name scan cannot
    /// establish what reflection composed at runtime, Expression.Compile, function pointers or Reflection.Emit will do.
    /// Volund itself compiles an expression to cache a getter for a registry-bound static field.
    /// A determined author can use dynamic code in ways this regression check cannot detect.
    /// </summary>
    internal static class AssemblyLoadGuard
    {
        internal static List<string> Scan(string dll) => Scan(File.ReadAllBytes(dll));

        internal static List<string> Scan(byte[] image)
        {
            using var stream = new MemoryStream(image, writable: false);
            using var assembly = AssemblyDefinition.ReadAssembly(stream);
            var findings = new List<string>();
            foreach (var module in assembly.Modules)
            {
                foreach (var nativeModule in module.ModuleReferences)
                    findings.Add($"native module reference: {nativeModule.Name}");
                var used = new HashSet<MetadataToken>();
                foreach (var caller in module.GetTypes().SelectMany(t => t.Methods))
                {
                    if (caller.IsPInvokeImpl) findings.Add($"{caller.FullName} declares P/Invoke");
                    if (!caller.HasBody) continue;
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

        private static readonly Regex AssemblyQualifiedType = new Regex(
            @"^\s*[A-Za-z_][\w.+`\[\]]*\s*,\s*[A-Za-z_][\w.\-]*\s*(,.*)?$", RegexOptions.CultureInvariant);

        private static bool QualifiedName(string value) => value.Contains(',') &&
            (AssemblyQualifiedType.IsMatch(value) || value.Contains("Version=", StringComparison.OrdinalIgnoreCase) ||
             value.Contains("Culture=", StringComparison.OrdinalIgnoreCase));

        private static bool Restricted(MethodReference method)
        {
            string name = method.Name;
            bool takesName = method.Parameters.FirstOrDefault()?.ParameterType.MetadataType == MetadataType.String;
            switch (method.DeclaringType.FullName)
            {
                case "System.Reflection.Assembly":
                    return name.StartsWith("Load", StringComparison.Ordinal) || name.StartsWith("ReflectionOnlyLoad", StringComparison.Ordinal)
                        || name is "UnsafeLoadFrom" or "GetTypes" or "GetExportedTypes" or "get_DefinedTypes" or "get_ExportedTypes"
                        or "CreateInstance" or "GetSatelliteAssembly" || (name == "GetType" && takesName);
                case "System.Reflection.Module": return name is "GetTypes" or "FindTypes" || (name == "GetType" && takesName);
                case "System.AppDomain":
                    return name == "Load" || name.StartsWith("CreateInstance", StringComparison.Ordinal) || name.StartsWith("ExecuteAssembly", StringComparison.Ordinal);
                case "System.Runtime.Loader.AssemblyLoadContext": return name.StartsWith("Load", StringComparison.Ordinal);
                case "System.Activator": return takesName && name.StartsWith("CreateInstance", StringComparison.Ordinal);
                case "System.Type": return (name == "GetType" && takesName) || name is "ReflectionOnlyGetType" or "InvokeMember";
                case "HarmonyLib.CodeInstruction":
                    return takesName || (name == "Call" && method.Parameters.FirstOrDefault()?.ParameterType.FullName == "System.Type");
                case "HarmonyLib.AccessTools":
                    return name is "TypeByName" or "AllTypes" or "GetTypesFromAssembly" ||
                        (takesName && name is "Method" or "FieldRefAccess" or "StructFieldRefAccess" or "StaticFieldRefAccess");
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
            const string instructions = "System.Collections.Generic.List`1<HarmonyLib.CodeInstruction>";
            const string rewriteArgs = "(" + instructions + ",System.Reflection.Emit.ILGenerator)";
            const string capturedArgs = "(" + instructions + ")";
            return member.FullName switch
            {
                "System.Type System.Reflection.Assembly::GetType(System.String,System.Boolean)" =>
                    caller.FullName == "Volund.Checking.TypeView Volund.Checking.ReflectionView::FindType(System.String,System.String)",
                "System.Delegate System.Delegate::CreateDelegate(System.Type,System.Object,System.Reflection.MethodInfo)" =>
                    caller.FullName is "TDelegate Volund.Game.Bind::Accessor(Volund.Registry.PropertyDependency,System.Type,System.Type,System.Boolean)"
                        or "TDelegate Volund.Game.GameMethod`1::get_Call()",
                "HarmonyLib.CodeInstruction HarmonyLib.CodeInstruction::Call(System.Type,System.String,System.Type[],System.Type[])" =>
                    caller.FullName is instructions + " Volund.Health::RewriteApply" + rewriteArgs
                        or instructions + " Volund.Health::RewriteHeal" + rewriteArgs
                        or instructions + " Volund.Health::RewriteRouted" + rewriteArgs
                        or instructions + " Volund.Health/<>c__DisplayClass74_0::<ReplaceCall>b__0" + capturedArgs
                        or instructions + " Volund.Health/<>c::<TombIL>b__91_0" + capturedArgs,
                _ => false
            };
        }
    }
}

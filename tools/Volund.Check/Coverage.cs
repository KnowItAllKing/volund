using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Registry;

namespace Volund.Check
{
    /// <summary>
    /// Keeps the registry honest: scans a built Volund.dll for game access that bypasses it. Violations are
    /// (1) any direct reference to a member of a game assembly (names starting with <c>assembly_</c>); Volund must
    /// reach game members only through registry bindings, which use reflection on resolved entries; (2) Harmony
    /// patch attributes anywhere; (3) Harmony patch calls outside <c>Volund.Game.Hooks</c>, the registry-driven
    /// installer. Type references (generic arguments, casts) are allowed: a type is not a member.
    /// </summary>
    internal static class Coverage
    {
        internal const string InstallerType = "Volund.Game.Hooks";

        private static readonly HashSet<string> s_patchCalls = new HashSet<string>
        {
            "Patch", "PatchAll", "PatchAllUncategorized", "PatchCategory", "CreateClassProcessor", "CreateProcessor", "CreateReversePatcher",
        };

        // Exact IL caller signatures; an exception here never waives the registry rule.
        private const string RecordBindings = "System.Void Volund.Game.RecordService::.cctor()";
        private const string RecordOwner = "System.Void Volund.Game.RecordService::Reown(System.Object)";
        private static bool TakesOwnership(string type, string member) =>
            type == "ZDO" && (member == "SetOwner" || member == "SetOwnerInternal") ||
            type == "ZNetView" && member == "ClaimOwnership";

        internal sealed class Violation
        {
            internal string Where;
            internal string What;
            internal string Rule;
            internal string Declared; // registry entry id, when the member is declared
        }

        internal static List<Violation> Scan(string volundDll, Catalog catalog)
        {
            var found = new List<Violation>();
            var ownershipBindings = catalog.Entries.OfType<MethodDependency>()
                .Where(d => TakesOwnership(d.DeclaringType, d.Name)).Select(d => d.Handle).ToHashSet();
            using AssemblyDefinition a = AssemblyDefinition.ReadAssembly(volundDll, new ReaderParameters { InMemory = true });
            foreach (TypeDefinition t in a.MainModule.GetTypes())
            {
                CheckAttributes(t.CustomAttributes, t.FullName, found);
                foreach (MethodDefinition m in t.Methods)
                {
                    string where = t.FullName + "::" + m.Name;
                    CheckAttributes(m.CustomAttributes, where, found);
                    if (!m.HasBody) continue;
                    foreach (Instruction i in m.Body.Instructions)
                    {
                        bool ownership = i.Operand is MethodReference target && IsGame(target.DeclaringType) &&
                            TakesOwnership(target.DeclaringType.FullName, target.Name);
                        if ((i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldsflda) && i.Operand is FieldReference field)
                        {
                            string binding = field.DeclaringType.Name + "." + field.Name;
                            ownership |= ownershipBindings.Contains(binding) &&
                                !(binding == "RecordDependencies.Reown" && m.FullName == RecordBindings);
                            ownership |= field.DeclaringType.FullName == "Volund.Game.RecordService" && field.Name == "Owner" &&
                                m.FullName != RecordOwner;
                        }
                        if (ownership)
                            found.Add(new Violation { Where = where, What = i.Operand.ToString(), Rule = "ownership-taking member" });
                        if (i.Operand is MethodReference mr)
                        {
                            if (IsGame(mr.DeclaringType))
                                found.Add(new Violation { Where = where, What = "calls " + CecilView.FormatMethod(mr), Rule = "direct game member access; use a binding (Game/Bind.cs)", Declared = Declared(catalog, mr.DeclaringType, MemberName(mr.Name)) });
                            else if (mr.DeclaringType.FullName == "HarmonyLib.Harmony" && s_patchCalls.Contains(mr.Name) && !IsInstaller(t))
                                found.Add(new Violation { Where = where, What = "calls Harmony." + mr.Name, Rule = "patching outside the registry installer; use Game/Hooks.cs" });
                        }
                        else if (i.Operand is FieldReference fr && IsGame(fr.DeclaringType))
                        {
                            found.Add(new Violation { Where = where, What = "uses field " + CecilView.FormatField(fr), Rule = "direct game member access; use a binding (Game/Bind.cs)", Declared = Declared(catalog, fr.DeclaringType, fr.Name) });
                        }
                    }
                }
            }
            return found;
        }

        private static bool IsInstaller(TypeDefinition t)
        {
            for (TypeDefinition x = t; x != null; x = x.DeclaringType)
                if (x.FullName == InstallerType) return true;
            return false;
        }

        private static void CheckAttributes(IEnumerable<CustomAttribute> attributes, string where, List<Violation> found)
        {
            foreach (CustomAttribute c in attributes)
                if (c.AttributeType.Namespace == "HarmonyLib" && c.AttributeType.Name.StartsWith("Harmony"))
                    found.Add(new Violation { Where = where, What = "[" + c.AttributeType.Name + "]", Rule = "attribute patches bypass the registry; use Game/Hooks.cs" });
        }

        private static string MemberName(string methodName) =>
            methodName.StartsWith("get_") || methodName.StartsWith("set_") ? methodName.Substring(4) : methodName;

        private static bool IsGame(TypeReference t)
        {
            while (t is TypeSpecification spec) t = spec.ElementType;
            while (t.DeclaringType != null) t = t.DeclaringType;
            string scope = t.Scope is AssemblyNameReference an ? an.Name : t.Scope is ModuleDefinition md ? md.Assembly.Name.Name : null;
            return scope != null && scope.StartsWith("assembly_");
        }

        private static string Declared(Catalog catalog, TypeReference type, string name)
        {
            string typeName = CecilView.Format(type is GenericInstanceType gi ? gi.ElementType : type);
            return catalog.Entries.OfType<MemberDependency>().FirstOrDefault(m => m.DeclaringType == typeName && m.Name == name)?.Id;
        }
    }

    /// <summary>Refuses to package a Volund build whose plugin GUID is still the placeholder.</summary>
    internal static class ReleaseGuard
    {
        /// <summary>Null when the GUID may ship; otherwise the reason it may not.</summary>
        internal static string Evaluate(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid)) return "the plugin GUID is empty.";
            if (guid.StartsWith(PluginIdentity.PlaceholderPrefix, System.StringComparison.OrdinalIgnoreCase))
                return $"the plugin GUID '{guid}' is still the placeholder. Rebuild Volund with the publisher ID " +
                       $"'{PluginIdentity.Guid}' from src/Volund/PluginIdentity.cs.";
            return null;
        }

        /// <summary>Reads the GUID from the BepInPlugin attribute of a built DLL; null when there is none.</summary>
        internal static string ReadGuid(string dll)
        {
            using AssemblyDefinition a = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { InMemory = true });
            foreach (TypeDefinition t in a.MainModule.GetTypes())
                foreach (CustomAttribute c in t.CustomAttributes)
                    if (c.AttributeType.FullName == "BepInEx.BepInPlugin" && c.ConstructorArguments.Count > 0)
                        return c.ConstructorArguments[0].Value as string;
            return null;
        }
    }
}

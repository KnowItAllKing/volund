using System;
using System.IO;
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

        // Exact IL caller signatures, each with the ownership bindings it may load. An exception here never waives
        // the registry rule. The record store's one caller binds creating, clearing and re-owning its own vehicles.
        private static readonly Dictionary<string, HashSet<string>> OwnershipCallers = new Dictionary<string, HashSet<string>>
        {
            ["System.Void Volund.Game.RecordService::.cctor()"] = new HashSet<string> { "RecordDependencies.Reown", "RecordDependencies.Create", "RecordDependencies.ClearFields" },
        };
        // Each bound ownership delegate of the store and the only method that may read it.
        private static readonly Dictionary<string, string> RecordDelegates = new Dictionary<string, string>
        {
            ["Owner"] = "System.Void Volund.Game.RecordService::Reown(System.Object)",
            ["NewObject"] = "System.Object Volund.Game.RecordService::Create()",
            ["ReleaseFields"] = "System.Void Volund.Game.RecordService::ClearFields(System.Object)",
        };
        private static bool TakesOwnership(string type, string member) =>
            type == "ZDO" && (member == "SetOwner" || member == "SetOwnerInternal") ||
            type == "ZNetView" && member == "ClaimOwnership" ||
            type == "ZDOExtraData" && member is "SetOwner" or "ReleaseOwner" ||
            type == "ZDO" && member == "set_Owner" ||
            type == "ItemDrop" && member == "RequestOwn";

        internal sealed class Violation
        {
            internal string Where;
            internal string What;
            internal string Rule;
            internal string Declared; // registry entry id, when the member is declared
        }

        private static HashSet<string> Helpers(IEnumerable<string> directories)
        {
            var result = new HashSet<string>();
            foreach (var directory in directories.Distinct())
            {
                using var view = new CecilView(directory);
                var game = view.Assembly("assembly_valheim");
                if (game == null) throw new FileNotFoundException("Ownership scan needs assembly_valheim.dll in " + directory);
                var methods = game.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
                var targets = methods.Where(m => TakesOwnership(m.DeclaringType.FullName, m.Name)).Select(m => m.FullName).ToHashSet();
                for (int depth = 0; depth < 2; depth++)
                {
                    var calls = methods.Where(m => m.Body.Instructions.Any(i => i.Operand is MethodReference callee &&
                        targets.Contains(callee.FullName))).ToArray();
                    foreach (var m in calls)
                    {
                        targets.Add(m.FullName);
                        result.Add(m.DeclaringType.FullName + "." + m.Name);
                    }
                }
            }
            return result;
        }

        internal static List<Violation> Scan(string volundDll, Catalog catalog, string clientDirectory, string serverDirectory)
        {
            var found = new List<Violation>();
            var helpers = Helpers(new[] { clientDirectory, serverDirectory });
            var ownershipNames = helpers.Select(h => h.Substring(h.LastIndexOf('.') + 1)).ToHashSet();
            ownershipNames.UnionWith(new[] { "SetOwner", "SetOwnerInternal", "ReleaseOwner", "ClaimOwnership", "RequestOwn", "Owner", "set_Owner" });
            var ownershipBindings = catalog.Entries.OfType<MemberDependency>()
                .Where(d => TakesOwnership(d.DeclaringType, d.Name) || helpers.Contains(d.DeclaringType + "." + d.Name) ||
                    d is PropertyDependency { NeedsSetter: true } && TakesOwnership(d.DeclaringType, "set_" + d.Name)).ToDictionary(d => d.Handle);
            var unread = ownershipBindings.Keys.ToHashSet();
            using AssemblyDefinition a = AssemblyDefinition.ReadAssembly(volundDll, new ReaderParameters { InMemory = true });
            foreach (TypeDefinition t in a.MainModule.GetTypes())
            {
                CheckAttributes(t.CustomAttributes, t.FullName, found);
                foreach (MethodDefinition m in t.Methods)
                {
                    string where = t.FullName + "::" + m.Name;
                    CheckAttributes(m.CustomAttributes, where, found);
                    if (!m.HasBody) continue;
                    bool gameType = m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldtoken && i.Operand is TypeReference type && IsGame(type));
                    bool ownershipName = m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && i.Operand is string literal &&
                        ownershipNames.Contains(literal.Substring(literal.LastIndexOf(':') + 1)));
                    foreach (Instruction i in m.Body.Instructions)
                    {
                        bool ownership = i.Operand is MethodReference target && IsGame(target.DeclaringType) &&
                            (TakesOwnership(target.DeclaringType.FullName, target.Name) || helpers.Contains(target.DeclaringType.FullName + "." + target.Name)) ||
                            (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldsflda) && i.Operand is FieldReference binding &&
                            ownershipBindings.ContainsKey(binding.DeclaringType.Name + "." + binding.Name) && !PatchTarget(i) &&
                            !(OwnershipCallers.TryGetValue(m.FullName, out var allowed) && allowed.Contains(binding.DeclaringType.Name + "." + binding.Name));
                        ownership |= (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldsflda) && i.Operand is FieldReference bound &&
                            bound.DeclaringType.FullName == "Volund.Game.RecordService" && RecordDelegates.TryGetValue(bound.Name, out string reader) &&
                            m.FullName != reader;
                        if (i.Operand is FieldReference field && (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldsflda))
                            unread.Remove(field.DeclaringType.Name + "." + field.Name);
                        if (ownership)
                            found.Add(new Violation { Where = where, What = i.Operand.ToString(), Rule = "ownership-taking member" });
                        if (i.Operand is MethodReference mr)
                        {
                            if ((ownershipName || gameType) && mr.DeclaringType.FullName is "HarmonyLib.AccessTools" or "HarmonyLib.Traverse" &&
                                mr.Parameters.Any(p => p.ParameterType.MetadataType == MetadataType.String))
                                found.Add(new Violation { Where = where, What = mr.FullName, Rule = "named Harmony lookup of a game or ownership member" });
                            if (gameType && (mr.DeclaringType.FullName == "System.Type" && mr.Name is "GetMethod" or "GetField" or "GetProperty" or "GetMember" ||
                                mr.DeclaringType.FullName == "System.Linq.Expressions.Expression" && mr.Parameters.Any(p => p.ParameterType.MetadataType == MetadataType.String)))
                                found.Add(new Violation { Where = where, What = mr.FullName, Rule = "named lookup in a method obtaining a game type; use a registry binding" });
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
            foreach (string handle in unread)
            {
                var entry = ownershipBindings[handle];
                found.Add(new Violation { Where = handle, What = entry.Target, Declared = entry.Id, Rule = "ownership-taking declaration" });
            }
            return found;
        }

        // Installing a prefix on Player.UpdatePlacement does not invoke the target.
        private static bool PatchTarget(Instruction field)
        {
            var next = field.Next;
            // The stack already holds the service and this target. Two simple loads
            // place the MethodInfo and priority directly above it for the installer.
            if (field.OpCode == OpCodes.Ldsfld && next?.OpCode.Code is Code.Ldloc or Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3 &&
                next.Next?.OpCode.Code is Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_0 or Code.Ldc_I4_1 &&
                next.Next.Next?.OpCode == OpCodes.Call && next.Next.Next.Operand is MethodReference patch &&
                !patch.HasThis && patch.DeclaringType.FullName == InstallerType && patch.Name is "Postfix" or "Prefix" &&
                patch.ReturnType.FullName == "Volund.Game.Hook" && patch.Parameters.Count == 4 &&
                patch.Parameters[0].ParameterType.FullName == "Volund.Registry.Service" &&
                patch.Parameters[1].ParameterType.FullName == "Volund.Registry.MethodDependency" &&
                patch.Parameters[2].ParameterType.FullName == "System.Reflection.MethodInfo" &&
                patch.Parameters[3].ParameterType.MetadataType == MetadataType.Int32) return true;
            while (next != null && (next.OpCode == OpCodes.Ldstr || next.OpCode == OpCodes.Ldc_I4_0 || next.OpCode == OpCodes.Ldc_I4_1)) next = next.Next;
            return next?.Operand is MethodReference m && next.OpCode == OpCodes.Call &&
                m.DeclaringType.FullName == "Volund.Game.TraversalFrame" && m.Name == "Hook";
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

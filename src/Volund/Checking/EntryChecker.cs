using System.Collections.Generic;
using System.Linq;
using Volund.Registry;

namespace Volund.Checking
{
    /// <summary>Which check is running. Data-side entries (animator, prefab, environment) behave differently in each.</summary>
    internal enum CheckMode
    {
        /// <summary>Volund's start-up self-check inside the running game.</summary>
        Runtime,
        /// <summary>The command-line checker against assembly files.</summary>
        Offline,
    }

    /// <summary>The verdict on one entry. Report spelling is in <see cref="EntryOutcomes.Name"/>.</summary>
    internal enum EntryOutcome
    {
        /// <summary>Found, with the declared shape.</summary>
        Ok,
        /// <summary>The assembly, type, member or key does not exist.</summary>
        Missing,
        /// <summary>Something with that name exists, but its shape differs (signature, type, staticness, accessors).</summary>
        Changed,
        /// <summary>Offline: only a running game can check this (data-side names, assumptions).</summary>
        UnverifiableOffline,
        /// <summary>Runtime: a data-side probe that runs later (when a world loads or a player spawns).</summary>
        Deferred,
        /// <summary>Runtime: an assumption, verified only by its scenario.</summary>
        AwaitingScenario,
        /// <summary>The check itself failed (an exception while inspecting); treated as a failure.</summary>
        Error,
        NotApplicable,
    }

    internal static class EntryOutcomes
    {
        internal static string Name(EntryOutcome o)
        {
            switch (o)
            {
                case EntryOutcome.Ok: return "ok";
                case EntryOutcome.Missing: return "missing";
                case EntryOutcome.Changed: return "changed";
                case EntryOutcome.UnverifiableOffline: return "unverifiable-offline";
                case EntryOutcome.NotApplicable: return "not-applicable";
                case EntryOutcome.Deferred: return "deferred";
                case EntryOutcome.AwaitingScenario: return "awaiting-scenario";
                default: return "error";
            }
        }

        /// <summary>Outcomes that count against the services needing the entry.</summary>
        internal static bool IsFailure(EntryOutcome o) => o == EntryOutcome.Missing || o == EntryOutcome.Changed || o == EntryOutcome.Error;
    }

    /// <summary>The result of checking one entry.</summary>
    internal sealed class EntryResult
    {
        internal EntryResult(Dependency entry, EntryOutcome outcome, string found = null, string detail = null,
            IReadOnlyList<string> candidates = null, object native = null)
        {
            Entry = entry;
            Outcome = outcome;
            Found = found;
            Detail = detail;
            Candidates = candidates ?? new string[0];
            Native = native;
        }

        internal Dependency Entry { get; }
        internal EntryOutcome Outcome { get; }

        /// <summary>What was found instead, in the same spelling as <see cref="Dependency.Expected"/>; null when nothing was.</summary>
        internal string Found { get; }

        /// <summary>One sentence explaining the outcome.</summary>
        internal string Detail { get; }

        /// <summary>Same-named members or types that exist, to show where the dependency may have moved.</summary>
        internal IReadOnlyList<string> Candidates { get; }

        /// <summary>The matched member (MethodInfo/FieldInfo/PropertyInfo or Cecil definition) when Ok.</summary>
        internal object Native { get; }

        /// <summary>Offline only: how the method body compares with the baseline. Null for non-methods or at runtime.</summary>
        internal BodyComparison Body { get; set; }

        internal bool IsFailure => EntryOutcomes.IsFailure(Outcome);
    }

    /// <summary>
    /// Compares one declared entry with what a metadata view shows. Shared by the runtime self-check and the offline
    /// checker. Never throws: an exception while inspecting becomes an <see cref="EntryOutcome.Error"/> result.
    /// </summary>
    internal static class EntryChecker
    {
        internal static EntryResult Check(Dependency entry, IMetadataView view, CheckMode mode)
        {
            try
            {
                switch (entry)
                {
                    case TypeDependency t:
                        return FindType(t, view, out TypeView type) ?? new EntryResult(t, EntryOutcome.Ok, found: type.FullName, native: type.Native);
                    case MethodDependency m: return CheckMethod(m, view);
                    case FieldDependency f: return CheckField(f, view);
                    case PropertyDependency p: return CheckProperty(p, view);
                    case NamedKeyDependency k: return CheckNamedKey(k, view, mode);
                    case AssumptionDependency a:
                        return mode == CheckMode.Offline
                            ? new EntryResult(a, EntryOutcome.UnverifiableOffline, detail: $"Behavioural assumption; verified in game by scenario '{a.Scenario}'.")
                            : new EntryResult(a, EntryOutcome.AwaitingScenario, detail: $"Behavioural assumption; verified by scenario '{a.Scenario}', not at start-up.");
                    default:
                        return new EntryResult(entry, EntryOutcome.Error, detail: "Unknown dependency kind " + entry.GetType().Name + ".");
                }
            }
            catch (System.Exception e)
            {
                return new EntryResult(entry, EntryOutcome.Error, detail: "The check threw " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static EntryResult FindType(AssemblyTypeTarget d, IMetadataView view, out TypeView type)
        {
            type = null;
            if (!view.HasAssembly(d.Assembly))
                return new EntryResult(d, EntryOutcome.Missing, detail: $"Assembly '{d.Assembly}' is not present.");
            type = view.FindType(d.Assembly, d.DeclaringType);
            if (type != null) return null;
            string simple = d.DeclaringType;
            int cut = simple.LastIndexOfAny(new[] { '.', '+' });
            if (cut >= 0) simple = simple.Substring(cut + 1);
            IReadOnlyList<string> elsewhere = view.FindTypesBySimpleName(d.Assembly, simple);
            return new EntryResult(d, EntryOutcome.Missing,
                detail: $"Type '{d.DeclaringType}' is not in {d.Assembly}." + (elsewhere.Count > 0 ? " Types with that simple name exist: " + string.Join(", ", elsewhere) + "." : ""),
                candidates: elsewhere.Select(t => "type " + t).ToList());
        }

        private static string OtherMemberHint(TypeView type, string name, string except)
        {
            var kinds = new List<string>();
            if (except != "method" && type.Methods.Any(m => m.Name == name)) kinds.Add("a method");
            if (except != "field" && type.Fields.Any(f => f.Name == name)) kinds.Add("a field");
            if (except != "property" && type.Properties.Any(p => p.Name == name)) kinds.Add("a property");
            return kinds.Count == 0 ? "" : $" A member with that name exists as {string.Join(" and ", kinds)}.";
        }

        private static EntryResult CheckMethod(MethodDependency d, IMetadataView view)
        {
            EntryResult missing = FindType(d, view, out TypeView type);
            if (missing != null) return missing;
            List<MethodView> named = type.Methods.Where(m => m.Name == d.Name).ToList();
            if (named.Count == 0)
                return new EntryResult(d, EntryOutcome.Missing, detail: $"No method named '{d.Name}' is declared on {d.DeclaringType}." + OtherMemberHint(type, d.Name, "method"));
            bool wantStatic = d.Scope == Scope.Static;
            MethodView match = named.FirstOrDefault(m => m.IsStatic == wantStatic && m.ReturnType == d.Returns && m.Parameters.SequenceEqual(d.Parameters));
            if (match != null) return new EntryResult(d, EntryOutcome.Ok, found: match.Signature, native: match.Native);
            List<string> sigs = named.Select(m => m.Signature).ToList();
            return new EntryResult(d, EntryOutcome.Changed, found: string.Join(" | ", sigs),
                detail: $"{d.DeclaringType}.{d.Name} exists but no overload matches the declared signature ({named.Count} found).",
                candidates: sigs);
        }

        private static EntryResult CheckField(FieldDependency d, IMetadataView view)
        {
            EntryResult missing = FindType(d, view, out TypeView type);
            if (missing != null) return missing;
            FieldView f = type.Fields.FirstOrDefault(x => x.Name == d.Name);
            if (f == null)
                return new EntryResult(d, EntryOutcome.Missing, detail: $"No field named '{d.Name}' is declared on {d.DeclaringType}." + OtherMemberHint(type, d.Name, "field"));
            if (d.FingerprintConstant && !f.Literal) return new EntryResult(d, EntryOutcome.Changed, detail: "Expected a literal field.");
            if (f.Type == d.FieldType && f.IsStatic == (d.Scope == Scope.Static))
                return new EntryResult(d, EntryOutcome.Ok, found: f.Describe, native: f.Native);
            string what = f.Type != d.FieldType ? "type" : "staticness";
            return new EntryResult(d, EntryOutcome.Changed, found: f.Describe, detail: $"Field {d.DeclaringType}.{d.Name} changed {what}.",
                candidates: new[] { f.Describe });
        }

        private static EntryResult CheckProperty(PropertyDependency d, IMetadataView view)
        {
            EntryResult missing = FindType(d, view, out TypeView type);
            if (missing != null) return missing;
            PropertyView p = type.Properties.FirstOrDefault(x => x.Name == d.Name);
            if (p == null)
                return new EntryResult(d, EntryOutcome.Missing, detail: $"No property named '{d.Name}' is declared on {d.DeclaringType}." + OtherMemberHint(type, d.Name, "property"));
            var wrong = new List<string>();
            if (p.Type != d.PropertyType) wrong.Add("type");
            if (p.IsStatic != (d.Scope == Scope.Static)) wrong.Add("staticness");
            if (d.NeedsGetter && !p.HasGetter) wrong.Add("getter gone");
            if (d.NeedsSetter && !p.HasSetter) wrong.Add("setter gone");
            if (wrong.Count == 0) return new EntryResult(d, EntryOutcome.Ok, found: p.Describe, native: p.Native);
            return new EntryResult(d, EntryOutcome.Changed, found: p.Describe,
                detail: $"Property {d.DeclaringType}.{d.Name} changed: {string.Join(", ", wrong)}.", candidates: new[] { p.Describe });
        }

        private static EntryResult CheckNamedKey(NamedKeyDependency d, IMetadataView view, CheckMode mode)
        {
            string when = d.Kind == DependencyKind.AnimatorParameter ? "when the local player spawns" : "when a world loads";
            if (mode == CheckMode.Runtime)
                return new EntryResult(d, EntryOutcome.Deferred, detail: $"Checked in game {when}.");
            if (d.LandmarkType == null)
                return new EntryResult(d, EntryOutcome.UnverifiableOffline, detail: $"Lives in game data; checked in game {when}.");
            if (!view.HasAssembly(d.LandmarkAssembly))
                return new EntryResult(d, EntryOutcome.Missing, detail: $"Assembly '{d.LandmarkAssembly}' (landmark) is not present.");
            bool? uses = view.TypeUsesString(d.LandmarkAssembly, d.LandmarkType, d.Key);
            if (uses == null)
                return new EntryResult(d, EntryOutcome.Missing, detail: $"Landmark type '{d.LandmarkType}' is not in {d.LandmarkAssembly}.");
            if (uses.Value)
                return new EntryResult(d, EntryOutcome.Ok, found: $"\"{d.Key}\" referenced by {d.LandmarkType}",
                    detail: $"The game's code still uses the name; the data-side check runs in game {when}.");
            return new EntryResult(d, EntryOutcome.Missing,
                detail: $"{d.LandmarkType} no longer contains the string \"{d.Key}\": the name was probably renamed or dropped.");
        }
    }
}

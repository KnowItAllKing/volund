using System;
using System.Collections.Generic;
using System.Linq;

namespace Volund.Registry
{
    /// <summary>A named group of game dependencies that succeeds or fails as a unit, such as player motion.</summary>
    internal sealed class Service
    {
        internal Service(string id, string description)
        {
            Id = id;
            Description = description;
        }

        /// <summary>Stable id, also the public name consumers query (see <c>Volund.ServiceNames</c>).</summary>
        internal string Id { get; }
        internal string Description { get; }
        public override string ToString() => Id;
    }

    /// <summary>How strongly a service relies on a dependency.</summary>
    internal enum NeedKind
    {
        /// <summary>The service cannot work without it: a failure disables the service.</summary>
        Required,
        /// <summary>The service works without it, with less: a failure degrades the service.</summary>
        Optional,
    }

    /// <summary>One service's reliance on one dependency.</summary>
    internal readonly struct Need
    {
        private Need(Service service, NeedKind kind)
        {
            Service = service;
            Kind = kind;
        }

        internal Service Service { get; }
        internal NeedKind Kind { get; }

        /// <summary>The service is disabled if this dependency fails.</summary>
        internal static Need Required(Service service) => new Need(service, NeedKind.Required);
        /// <summary>The service is degraded (still usable) if this dependency fails.</summary>
        internal static Need Optional(Service service) => new Need(service, NeedKind.Optional);
    }

    /// <summary>
    /// One service building on another: the dependent's status follows the dependency's. A required link disables the
    /// dependent while the dependency is unusable; an optional one degrades it. Declared once, in
    /// <see cref="ServiceCatalog.Links"/>, and followed by the start-up self-check, the offline checker and every
    /// later fault alike (see <c>Volund.Checking.ServiceStatusRules.Follow</c>).
    /// </summary>
    internal sealed class ServiceLink
    {
        internal ServiceLink(Service dependent, Service dependency, NeedKind kind, string loses, string declaredAt)
        {
            Dependent = dependent;
            Dependency = dependency;
            Kind = kind;
            Loses = loses;
            DeclaredAt = declaredAt;
        }

        internal Service Dependent { get; }
        internal Service Dependency { get; }
        internal NeedKind Kind { get; }
        /// <summary>What the dependent cannot do while the dependency is unusable, as a sentence fragment.</summary>
        internal string Loses { get; }
        internal string DeclaredAt { get; }

        internal static ServiceLink Requires(Service dependent, Service dependency, string loses,
            [System.Runtime.CompilerServices.CallerFilePath] string file = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) =>
            new ServiceLink(dependent, dependency, NeedKind.Required, loses, Declare.Where(file, line));

        internal static ServiceLink Uses(Service dependent, Service dependency, string loses,
            [System.Runtime.CompilerServices.CallerFilePath] string file = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) =>
            new ServiceLink(dependent, dependency, NeedKind.Optional, loses, Declare.Where(file, line));

        public override string ToString() => $"{Dependent.Id} -> {Dependency.Id} ({Kind.ToString().ToLowerInvariant()})";
    }

    /// <summary>What kind of thing a dependency points at. Shown in reports as the lower-case name.</summary>
    internal enum DependencyKind
    {
        Method,
        Field,
        Property,
        AnimatorParameter,
        Prefab,
        Environment,
        Assumption,
        Type,
    }

    /// <summary>Whether a member belongs to the type or to its instances.</summary>
    internal enum Scope
    {
        Instance,
        Static,
    }

    /// <summary>How a parameter is passed.</summary>
    internal enum ParamMode
    {
        Value,
        Ref,
        Out,
        In,
    }

    /// <summary>A parameter in a declared or found method signature, in canonical type spelling.</summary>
    internal readonly struct ParamSig : IEquatable<ParamSig>
    {
        internal ParamSig(string type, ParamMode mode)
        {
            Type = TypeNames.Canonicalize(type);
            Mode = mode;
        }

        internal string Type { get; }
        internal ParamMode Mode { get; }

        /// <summary>Parses <c>"float"</c>, <c>"ref UnityEngine.Vector3"</c>, <c>"out int"</c>, <c>"in X"</c>.</summary>
        internal static ParamSig Parse(string text)
        {
            text = text.Trim();
            if (text.StartsWith("ref ", StringComparison.Ordinal)) return new ParamSig(text.Substring(4), ParamMode.Ref);
            if (text.StartsWith("out ", StringComparison.Ordinal)) return new ParamSig(text.Substring(4), ParamMode.Out);
            if (text.StartsWith("in ", StringComparison.Ordinal)) return new ParamSig(text.Substring(3), ParamMode.In);
            return new ParamSig(text, ParamMode.Value);
        }

        public bool Equals(ParamSig other) => Type == other.Type && Mode == other.Mode;
        public override bool Equals(object obj) => obj is ParamSig p && Equals(p);
        public override int GetHashCode() => (Type ?? "").GetHashCode() * 31 + (int)Mode;

        public override string ToString()
        {
            switch (Mode)
            {
                case ParamMode.Ref: return "ref " + Type;
                case ParamMode.Out: return "out " + Type;
                case ParamMode.In: return "in " + Type;
                default: return Type;
            }
        }
    }

    /// <summary>
    /// One declared dependency on the game's internals. Declarations live as <c>static readonly</c> fields in the
    /// classes under <c>Registry/Dependencies</c>; code that uses the game goes through these same objects (see
    /// <c>Volund.Game.Bind</c> and <c>Volund.Game.Hooks</c>), so declaring and using are one act.
    /// </summary>
    internal abstract class Dependency
    {
        protected Dependency(DependencyKind kind, string id, string why, Need[] needs, string declaredAt)
        {
            Kind = kind;
            Id = id;
            Why = why;
            Needs = needs ?? Array.Empty<Need>();
            DeclaredAt = declaredAt;
        }

        internal DependencyKind Kind { get; }

        /// <summary>Stable id (lower case, dots and dashes). Used in reports, the baseline and status queries.</summary>
        internal string Id { get; }

        /// <summary>One line: why Volund needs this.</summary>
        internal string Why { get; }

        internal IReadOnlyList<Need> Needs { get; }

        /// <summary>Repository-relative file and line of the declaration, captured by the compiler.</summary>
        internal string DeclaredAt { get; }

        /// <summary>
        /// True for a method Volund never calls or patches but whose body it mirrors (see <see cref="Declare.WatchOnly{T}"/>):
        /// its fingerprint is watched for review, and no code is expected to reach it.
        /// </summary>
        internal bool IsWatchOnly { get; set; }

        /// <summary>The C# handle, <c>Class.Field</c>, filled in when the catalog is built. Grep for it to find users.</summary>
        internal string Handle { get; set; }

        /// <summary>What the declaration points at, for reports: <c>assembly_valheim: Character.UpdateWalking</c>.</summary>
        internal abstract string Target { get; }

        /// <summary>The declared shape, for reports: <c>instance void UpdateWalking(float)</c>.</summary>
        internal abstract string Expected { get; }

        internal IEnumerable<Service> RequiredBy => Needs.Where(n => n.Kind == NeedKind.Required).Select(n => n.Service);
        internal IEnumerable<Service> OptionalFor => Needs.Where(n => n.Kind == NeedKind.Optional).Select(n => n.Service);

        /// <summary>
        /// The live type or member this resolved to in the running game, set by the
        /// start-up self-check when the entry checks out. Null when unresolved or checked offline.
        /// </summary>
        internal object Resolved { get; set; }

        public override string ToString() => Id;
    }

    /// <summary>An exact type in a named game assembly, or one of its declared members.</summary>
    internal abstract class AssemblyTypeTarget : Dependency
    {
        protected AssemblyTypeTarget(DependencyKind kind, string id, string why, Need[] needs, string declaredAt,
            string assembly, string type) : base(kind, id, why, needs, declaredAt)
        {
            Assembly = assembly;
            DeclaringType = TypeNames.Canonicalize(type);
        }

        internal string Assembly { get; }
        internal string DeclaringType { get; }
    }

    internal sealed class TypeDependency : AssemblyTypeTarget
    {
        internal TypeDependency(string id, string why, Need[] needs, string declaredAt, string assembly, string type)
            : base(DependencyKind.Type, id, why, needs, declaredAt, assembly, type) { }

        internal override string Target => Assembly + ": " + DeclaringType;
        internal override string Expected => "type " + DeclaringType;
    }

    /// <summary>A member of a type in a game assembly (method, field or property).</summary>
    internal abstract class MemberDependency : AssemblyTypeTarget
    {
        protected MemberDependency(DependencyKind kind, string id, string why, Need[] needs, string declaredAt,
            string assembly, string type, string name, Scope scope)
            : base(kind, id, why, needs, declaredAt, assembly, type)
        {
            Name = name;
            Scope = scope;
        }

        internal string Name { get; }
        internal Scope Scope { get; }

        internal override string Target => Assembly + ": " + DeclaringType + "." + Name;
        protected string ScopeWord => Scope == Scope.Static ? "static" : "instance";
    }

    /// <summary>A method with an exact signature. Harmony hooks are installed only on these.</summary>
    internal sealed class MethodDependency : MemberDependency
    {
        internal MethodDependency(string id, string why, Need[] needs, string declaredAt, string assembly, string type,
            string name, Scope scope, string returns, string[] parameters)
            : base(DependencyKind.Method, id, why, needs, declaredAt, assembly, type, name, scope)
        {
            Returns = TypeNames.Canonicalize(returns);
            Parameters = (parameters ?? Array.Empty<string>()).Select(ParamSig.Parse).ToArray();
        }

        internal string Returns { get; }
        internal IReadOnlyList<ParamSig> Parameters { get; }

        internal override string Expected => Signature(ScopeWord, Returns, Name, Parameters);

        internal static string Signature(string scope, string returns, string name, IEnumerable<ParamSig> parameters) =>
            scope + " " + returns + " " + name + "(" + string.Join(", ", parameters.Select(p => p.ToString())) + ")";
    }

    /// <summary>A field with an exact type.</summary>
    internal sealed class FieldDependency : MemberDependency
    {
        internal FieldDependency(string id, string why, Need[] needs, string declaredAt, string assembly, string type,
            string name, Scope scope, string fieldType)
            : base(DependencyKind.Field, id, why, needs, declaredAt, assembly, type, name, scope)
        {
            FieldType = TypeNames.Canonicalize(fieldType);
        }

        internal bool FingerprintConstant { get; set; }
        internal string FieldType { get; }
        internal override string Expected => ScopeWord + " " + FieldType + " " + Name;
    }

    /// <summary>A property with an exact type and the accessors Volund uses.</summary>
    internal sealed class PropertyDependency : MemberDependency
    {
        internal PropertyDependency(string id, string why, Need[] needs, string declaredAt, string assembly, string type,
            string name, Scope scope, string propertyType, bool needsGetter, bool needsSetter)
            : base(DependencyKind.Property, id, why, needs, declaredAt, assembly, type, name, scope)
        {
            PropertyType = TypeNames.Canonicalize(propertyType);
            NeedsGetter = needsGetter;
            NeedsSetter = needsSetter;
        }

        internal string PropertyType { get; }
        internal bool NeedsGetter { get; }
        internal bool NeedsSetter { get; }

        internal override string Expected => Describe(ScopeWord, PropertyType, Name, NeedsGetter, NeedsSetter);

        internal static string Describe(string scope, string type, string name, bool get, bool set) =>
            scope + " " + type + " " + name + " { " + (get ? "get; " : "") + (set ? "set; " : "") + "}";
    }

    /// <summary>The value type of an animator parameter.</summary>
    internal enum AnimatorParameterType
    {
        Float,
        Int,
        Bool,
        Trigger,
    }

    /// <summary>
    /// A string-keyed thing that lives in game data rather than code: an animator parameter, a prefab name, an
    /// environment name. Only a running game can confirm these; the offline checker confirms what it can (that the
    /// game's code still references the name) and otherwise reports them as runtime-only.
    /// </summary>
    internal sealed class NamedKeyDependency : Dependency
    {
        internal NamedKeyDependency(DependencyKind kind, string id, string why, Need[] needs, string declaredAt,
            string key, AnimatorParameterType? animatorType, string landmarkAssembly, string landmarkType, bool creatureOnly = false)
            : base(kind, id, why, needs, declaredAt)
        {
            Key = key;
            AnimatorType = animatorType;
            CreatureOnly = creatureOnly;
            LandmarkAssembly = landmarkAssembly;
            LandmarkType = landmarkType == null ? null : TypeNames.Canonicalize(landmarkType);
        }

        /// <summary>The name looked up at runtime (animator parameter, prefab or environment name).</summary>
        internal string Key { get; }

        /// <summary>For animator parameters, the parameter's value type.</summary>
        internal AnimatorParameterType? AnimatorType { get; }

        /// <summary>
        /// For animator parameters the game writes on every Character but only creature controllers carry (flying,
        /// skating, turning): the player's controller has never had them, writing one there does nothing, and their
        /// absence on the local player is the normal state, not a failure. A wrong type where one is present still is.
        /// </summary>
        internal bool CreatureOnly { get; }

        /// <summary>
        /// Optional: a game type whose code contains this name as a string literal. The offline checker verifies the
        /// literal is still there, which catches renames on the code side without running the game.
        /// </summary>
        internal string LandmarkAssembly { get; }
        internal string LandmarkType { get; }

        internal override string Target
        {
            get
            {
                switch (Kind)
                {
                    case DependencyKind.AnimatorParameter: return "animator parameter \"" + Key + "\"";
                    case DependencyKind.Prefab: return "prefab \"" + Key + "\"";
                    case DependencyKind.Environment: return "environment \"" + Key + "\"";
                    default: return "\"" + Key + "\"";
                }
            }
        }

        internal override string Expected
        {
            get
            {
                string s = Kind == DependencyKind.AnimatorParameter ? AnimatorType.ToString().ToLowerInvariant() + " parameter \"" + Key + "\"" : "\"" + Key + "\" exists";
                if (LandmarkType != null) s += "; referenced as a string by " + LandmarkType;
                return s;
            }
        }
    }

    /// <summary>
    /// Something Volund relies on that no signature captures (call order, a constant's value, a timing). Never
    /// verified by a check; each names the in-game scenario that verifies it and the methods whose body changes make
    /// a re-run necessary.
    /// </summary>
    internal sealed class AssumptionDependency : Dependency
    {
        internal AssumptionDependency(string id, string why, Need[] needs, string declaredAt, string statement,
            string scenario, Dependency[] watch)
            : base(DependencyKind.Assumption, id, why, needs, declaredAt)
        {
            Statement = statement;
            Scenario = scenario;
            Watch = watch ?? Array.Empty<Dependency>();
        }

        /// <summary>What is assumed to be true about the game.</summary>
        internal string Statement { get; }

        /// <summary>Id of the in-game scenario that verifies this assumption.</summary>
        internal string Scenario { get; }

        /// <summary>Method entries whose body change means the scenario must be re-run.</summary>
        internal IReadOnlyList<Dependency> Watch { get; }

        internal override string Target => "assumption";
        internal override string Expected => Statement;
    }
}

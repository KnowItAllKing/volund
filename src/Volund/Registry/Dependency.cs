using System;
using System.Collections.Generic;
using System.Linq;

namespace Volund.Registry
{
    internal sealed class Service
    {
        internal Service(string id, string description)
        {
            Id = id;
            Description = description;
        }

        internal string Id { get; }
        internal string Description { get; }
        public override string ToString() => Id;
    }

    internal enum NeedKind
    {
        Required,
        Optional,
    }

    internal readonly struct Need
    {
        private Need(Service service, NeedKind kind)
        {
            Service = service;
            Kind = kind;
        }

        internal Service Service { get; }
        internal NeedKind Kind { get; }

        internal static Need Required(Service service) => new Need(service, NeedKind.Required);
        internal static Need Optional(Service service) => new Need(service, NeedKind.Optional);
    }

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

    internal enum Scope
    {
        Instance,
        Static,
    }

    internal enum ParamMode
    {
        Value,
        Ref,
        Out,
        In,
    }

    internal readonly struct ParamSig : IEquatable<ParamSig>
    {
        internal ParamSig(string type, ParamMode mode)
        {
            Type = TypeNames.Canonicalize(type);
            Mode = mode;
        }

        internal string Type { get; }
        internal ParamMode Mode { get; }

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

        internal string Id { get; }

        internal string Why { get; }

        internal IReadOnlyList<Need> Needs { get; }

        internal string DeclaredAt { get; }

        internal bool IsWatchOnly { get; set; }

        internal string Handle { get; set; }

        internal abstract string Target { get; }

        internal abstract string Expected { get; }

        internal IEnumerable<Service> RequiredBy => Needs.Where(n => n.Kind == NeedKind.Required).Select(n => n.Service);
        internal IEnumerable<Service> OptionalFor => Needs.Where(n => n.Kind == NeedKind.Optional).Select(n => n.Service);

        internal object Resolved { get; set; }

        public override string ToString() => Id;
    }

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

    internal enum AnimatorParameterType
    {
        Float,
        Int,
        Bool,
        Trigger,
    }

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

        internal string Key { get; }

        internal AnimatorParameterType? AnimatorType { get; }

        internal bool CreatureOnly { get; }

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

        internal string Statement { get; }

        internal string Scenario { get; }

        internal IReadOnlyList<Dependency> Watch { get; }

        internal override string Target => "assumption";
        internal override string Expected => Statement;
    }
}

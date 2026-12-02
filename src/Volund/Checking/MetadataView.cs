using System.Collections.Generic;
using Volund.Registry;

namespace Volund.Checking
{
    /// <summary>
    /// A read-only view of a set of assemblies, in canonical spelling. Two implementations: reflection over the
    /// running game (start-up self-check) and Mono.Cecil over files on disk (offline checker). Both feed the same
    /// <see cref="EntryChecker"/>, so the two checks cannot disagree about what matches.
    /// </summary>
    internal interface IMetadataView
    {
        /// <summary>True when an assembly with this simple name is present.</summary>
        bool HasAssembly(string assembly);

        /// <summary>The type with this canonical full name in that assembly, or null.</summary>
        TypeView FindType(string assembly, string canonicalName);

        /// <summary>Full names of types in that assembly with the given simple name (to suggest where a type went).</summary>
        IReadOnlyList<string> FindTypesBySimpleName(string assembly, string simpleName);

        /// <summary>
        /// Whether the code of the given type contains this string literal. Null when this view cannot tell
        /// (reflection at runtime does not read method bodies).
        /// </summary>
        bool? TypeUsesString(string assembly, string canonicalType, string literal);
    }

    /// <summary>A type's declared members (not inherited ones).</summary>
    internal sealed class TypeView
    {
        internal string FullName;
        internal object Native; // System.Type at runtime, TypeDefinition offline.
        internal List<MethodView> Methods = new List<MethodView>();
        internal List<FieldView> Fields = new List<FieldView>();
        internal List<PropertyView> Properties = new List<PropertyView>();
    }

    internal sealed class MethodView
    {
        internal string Name;
        internal bool IsStatic;
        internal string ReturnType;
        internal List<ParamSig> Parameters = new List<ParamSig>();

        /// <summary>The live MethodInfo (runtime view) or Cecil MethodDefinition (offline view).</summary>
        internal object Native;

        internal string Signature => MethodDependency.Signature(IsStatic ? "static" : "instance", ReturnType, Name, Parameters);
    }

    internal sealed class FieldView
    {
        internal bool Literal;
        internal string Name;
        internal bool IsStatic;
        internal string Type;
        internal object Native;
        internal string Describe => (IsStatic ? "static " : "instance ") + Type + " " + Name;
    }

    internal sealed class PropertyView
    {
        internal string Name;
        internal bool IsStatic;
        internal string Type;
        internal bool HasGetter;
        internal bool HasSetter;
        internal object Native;
        internal string Describe => PropertyDependency.Describe(IsStatic ? "static" : "instance", Type, Name, HasGetter, HasSetter);
    }
}

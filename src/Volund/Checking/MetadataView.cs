using System.Collections.Generic;
using Volund.Registry;

namespace Volund.Checking
{
    internal interface IMetadataView
    {
        bool HasAssembly(string assembly);

        TypeView FindType(string assembly, string canonicalName);

        IReadOnlyList<string> FindTypesBySimpleName(string assembly, string simpleName);

        bool? TypeUsesString(string assembly, string canonicalType, string literal);
    }

    internal sealed class TypeView
    {
        internal string FullName;
        internal object Native;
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

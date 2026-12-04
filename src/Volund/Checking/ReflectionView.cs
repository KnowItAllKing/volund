using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Volund.Registry;

namespace Volund.Checking
{
    /// <summary>
    /// <see cref="IMetadataView"/> over assemblies loaded in the current process, via System.Reflection. Used by the
    /// start-up self-check. Does not read method bodies, so string landmarks are not checked at runtime.
    /// </summary>
    internal sealed class ReflectionView : IMetadataView
    {
        private const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic |
                                         BindingFlags.Instance | BindingFlags.Static;

        private readonly Dictionary<string, Assembly> _assemblies = new Dictionary<string, Assembly>();
        private readonly Dictionary<string, TypeView> _types = new Dictionary<string, TypeView>();

        internal ReflectionView(IEnumerable<Assembly> assemblies)
        {
            foreach (Assembly a in assemblies)
            {
                string name;
                try
                {
                    name = a.GetName().Name;
                }
                catch
                {
                    continue;
                }
                if (name != null && !_assemblies.ContainsKey(name)) _assemblies[name] = a;
            }
        }

        /// <summary>Snapshot the assemblies already loaded for the self-check. Never request an assembly load.</summary>
        internal static ReflectionView FromLoadedAssemblies() => new ReflectionView(AppDomain.CurrentDomain.GetAssemblies());

        private Assembly GetAssembly(string name) => _assemblies.TryGetValue(name, out Assembly a) ? a : null;

        internal void RecordIdentity(GameIdentity game, string name)
        {
            Assembly a = GetAssembly(name);
            if (a == null) return;
            var id = new AssemblyIdentity { Name = name };
            try
            {
                id.Mvid = a.ManifestModule.ModuleVersionId.ToString();
            }
            catch
            {
                // Identity is best effort.
            }
            game.Assemblies.Add(id);
        }

        public bool HasAssembly(string assembly) => _assemblies.ContainsKey(assembly);

        public TypeView FindType(string assembly, string canonicalName)
        {
            string key = assembly + "|" + canonicalName;
            if (_types.TryGetValue(key, out TypeView cached)) return cached;
            Assembly a = GetAssembly(assembly);
            Type t = a?.GetType(canonicalName, throwOnError: false);
            TypeView view = t == null ? null : Describe(t);
            _types[key] = view;
            return view;
        }

        // Only the offline checker searches an entire assembly for rename candidates.
        public IReadOnlyList<string> FindTypesBySimpleName(string assembly, string simpleName) => Array.Empty<string>();

        public bool? TypeUsesString(string assembly, string canonicalType, string literal) => null;

        private static TypeView Describe(Type t)
        {
            var view = new TypeView { FullName = Format(t), Native = t };
            foreach (MethodInfo m in t.GetMethods(All))
            {
                var mv = new MethodView { Name = m.Name, IsStatic = m.IsStatic, ReturnType = FormatReturn(m.ReturnType), Native = m };
                foreach (ParameterInfo p in m.GetParameters()) mv.Parameters.Add(Param(p));
                view.Methods.Add(mv);
            }
            foreach (ConstructorInfo constructor in t.GetConstructors(All).Where(c => !c.IsStatic))
            {
                var mv = new MethodView { Name = ".ctor", ReturnType = "void", Native = constructor };
                foreach (ParameterInfo parameter in constructor.GetParameters()) mv.Parameters.Add(Param(parameter));
                view.Methods.Add(mv);
            }
            foreach (FieldInfo f in t.GetFields(All))
                view.Fields.Add(new FieldView { Literal = f.IsLiteral, Name = f.Name, IsStatic = f.IsStatic, Type = Format(f.FieldType), Native = f });
            foreach (PropertyInfo p in t.GetProperties(All))
            {
                MethodInfo get = p.GetGetMethod(true), set = p.GetSetMethod(true);
                view.Properties.Add(new PropertyView
                {
                    Name = p.Name,
                    IsStatic = (get ?? set)?.IsStatic ?? false,
                    Type = Format(p.PropertyType),
                    HasGetter = get != null,
                    HasSetter = set != null,
                    Native = p,
                });
            }
            return view;
        }

        private static ParamSig Param(ParameterInfo p)
        {
            Type t = p.ParameterType;
            if (!t.IsByRef) return new ParamSig(Format(t), ParamMode.Value);
            ParamMode mode = p.IsOut ? ParamMode.Out : p.IsIn ? ParamMode.In : ParamMode.Ref;
            return new ParamSig(Format(t.GetElementType()), mode);
        }

        private static string FormatReturn(Type t) => t.IsByRef ? "ref " + Format(t.GetElementType()) : Format(t);

        /// <summary>Canonical spelling of a runtime type (see <see cref="TypeNames"/>).</summary>
        internal static string Format(Type t)
        {
            if (t.IsByRef) return Format(t.GetElementType());
            if (t.IsArray) return Format(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
            if (t.IsPointer) return Format(t.GetElementType()) + "*";
            if (t.IsGenericParameter) return t.Name;
            if (t.IsGenericType && !t.IsGenericTypeDefinition)
                return TypeNames.Generic(Format(t.GetGenericTypeDefinition()), t.GetGenericArguments().Select(Format));
            string name = TypeNames.StripArity(t.Name);
            if (t.IsNested && t.DeclaringType != null) return Format(t.DeclaringType) + "+" + name;
            return TypeNames.Alias(string.IsNullOrEmpty(t.Namespace) ? name : t.Namespace + "." + name);
        }
    }
}

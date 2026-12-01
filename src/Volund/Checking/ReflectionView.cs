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

        /// <summary>A view of everything loaded in the current AppDomain.</summary>
        internal static ReflectionView OfCurrentDomain(IEnumerable<TypeDependency> typeEntries)
        {
            var view = new ReflectionView(AppDomain.CurrentDomain.GetAssemblies());
            // Optional components have no compiled reference to bring their assembly in
            // before plugin Awake. Ask the normal loader once for each such assembly.
            foreach (string name in typeEntries.Select(t => t.Assembly).Distinct())
            {
                if (view.HasAssembly(name)) continue;
                try { view._assemblies[name] = Assembly.Load(new AssemblyName(name)); }
                catch (Exception e) when (e is System.IO.FileNotFoundException || e is System.IO.FileLoadException ||
                    e is BadImageFormatException || e is TypeLoadException || e is System.Security.SecurityException)
                {
                    // Leave it absent so the self-check reports each affected optional entry.
                }
            }
            return view;
        }

        internal Assembly GetAssembly(string name) => _assemblies.TryGetValue(name, out Assembly a) ? a : null;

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

        public IReadOnlyList<string> FindTypesBySimpleName(string assembly, string simpleName)
        {
            Assembly a = GetAssembly(assembly);
            if (a == null) return new string[0];
            return LoadableTypes(a).Where(t => TypeNames.StripArity(t.Name) == simpleName).Select(Format).OrderBy(x => x).ToList();
        }

        public bool? TypeUsesString(string assembly, string canonicalType, string literal) => null;

        private static IEnumerable<Type> LoadableTypes(Assembly a)
        {
            try
            {
                return a.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                return e.Types.Where(t => t != null);
            }
            catch
            {
                return new Type[0];
            }
        }

        private static TypeView Describe(Type t)
        {
            var view = new TypeView { FullName = Format(t), Native = t };
            foreach (MethodInfo m in t.GetMethods(All))
            {
                var mv = new MethodView { Name = m.Name, IsStatic = m.IsStatic, ReturnType = FormatReturn(m.ReturnType), Native = m };
                foreach (ParameterInfo p in m.GetParameters()) mv.Parameters.Add(Param(p));
                view.Methods.Add(mv);
            }
            foreach (FieldInfo f in t.GetFields(All))
                view.Fields.Add(new FieldView { Name = f.Name, IsStatic = f.IsStatic, Type = Format(f.FieldType), Native = f });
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

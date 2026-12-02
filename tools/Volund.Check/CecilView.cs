using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Checking;
using Volund.Registry;

namespace Volund.Check
{
    /// <summary>
    /// <see cref="IMetadataView"/> over the assembly files in one folder (the game's Managed folder), read with
    /// Mono.Cecil. Nothing is loaded for execution and no type references are resolved across assemblies.
    /// </summary>
    internal sealed class CecilView : IMetadataView, IDisposable
    {
        private readonly string _dir;
        private readonly Dictionary<string, AssemblyDefinition> _assemblies = new Dictionary<string, AssemblyDefinition>();
        private readonly Dictionary<string, TypeView> _types = new Dictionary<string, TypeView>();

        internal CecilView(string directory)
        {
            _dir = directory;
        }

        internal string Directory => _dir;

        internal AssemblyDefinition Assembly(string name)
        {
            if (_assemblies.TryGetValue(name, out AssemblyDefinition a)) return a;
            string path = Path.Combine(_dir, name + ".dll");
            a = File.Exists(path) ? AssemblyDefinition.ReadAssembly(path, new ReaderParameters { ReadingMode = ReadingMode.Deferred, InMemory = true }) : null;
            _assemblies[name] = a;
            return a;
        }

        public bool HasAssembly(string assembly) => Assembly(assembly) != null;

        internal TypeDefinition FindTypeDefinition(string assembly, string canonicalName)
        {
            AssemblyDefinition a = Assembly(assembly);
            return a?.MainModule.GetType(canonicalName.Replace('+', '/'));
        }

        public TypeView FindType(string assembly, string canonicalName)
        {
            string key = assembly + "|" + canonicalName;
            if (_types.TryGetValue(key, out TypeView v)) return v;
            TypeDefinition t = FindTypeDefinition(assembly, canonicalName);
            v = t == null ? null : Describe(t);
            _types[key] = v;
            return v;
        }

        public IReadOnlyList<string> FindTypesBySimpleName(string assembly, string simpleName)
        {
            AssemblyDefinition a = Assembly(assembly);
            if (a == null) return new string[0];
            return a.MainModule.GetTypes().Where(t => TypeNames.StripArity(t.Name) == simpleName).Select(t => Format(t)).OrderBy(x => x).ToList();
        }

        public bool? TypeUsesString(string assembly, string canonicalType, string literal)
        {
            TypeDefinition t = FindTypeDefinition(assembly, canonicalType);
            if (t == null) return null;
            IEnumerable<TypeDefinition> all = new[] { t }.Concat(t.NestedTypes);
            foreach (TypeDefinition type in all)
                foreach (MethodDefinition m in type.Methods.Where(m => m.HasBody))
                    foreach (Instruction i in m.Body.Instructions)
                        if (i.OpCode.Code == Code.Ldstr && (string)i.Operand == literal) return true;
            return false;
        }

        private static TypeView Describe(TypeDefinition t)
        {
            var view = new TypeView { FullName = Format(t), Native = t };
            foreach (MethodDefinition m in t.Methods.Where(m => !m.IsConstructor || !m.IsStatic))
            {
                var mv = new MethodView { Name = m.Name, IsStatic = m.IsStatic, ReturnType = FormatReturn(m.ReturnType), Native = m };
                foreach (ParameterDefinition p in m.Parameters) mv.Parameters.Add(Param(p));
                view.Methods.Add(mv);
            }
            foreach (FieldDefinition f in t.Fields)
                view.Fields.Add(new FieldView { Literal = f.IsLiteral, Name = f.Name, IsStatic = f.IsStatic, Type = Format(f.FieldType), Native = f });
            foreach (PropertyDefinition p in t.Properties)
                view.Properties.Add(new PropertyView
                {
                    Name = p.Name,
                    IsStatic = (p.GetMethod ?? p.SetMethod)?.IsStatic ?? false,
                    Type = Format(p.PropertyType),
                    HasGetter = p.GetMethod != null,
                    HasSetter = p.SetMethod != null,
                    Native = p,
                });
            return view;
        }

        internal static ParamSig Param(ParameterDefinition p)
        {
            TypeReference t = StripModifiers(p.ParameterType);
            if (!(t is ByReferenceType br)) return new ParamSig(Format(t), ParamMode.Value);
            ParamMode mode = p.IsOut ? ParamMode.Out : p.IsIn ? ParamMode.In : ParamMode.Ref;
            return new ParamSig(Format(br.ElementType), mode);
        }

        internal static string FormatReturn(TypeReference t)
        {
            t = StripModifiers(t);
            return t is ByReferenceType br ? "ref " + Format(br.ElementType) : Format(t);
        }

        private static TypeReference StripModifiers(TypeReference t)
        {
            while (t is IModifierType mod) t = mod.ElementType;
            return t;
        }

        /// <summary>Canonical spelling of a Cecil type reference (see <see cref="TypeNames"/>).</summary>
        internal static string Format(TypeReference t)
        {
            switch (t)
            {
                case IModifierType mod: return Format(mod.ElementType);
                case ByReferenceType br: return Format(br.ElementType);
                case ArrayType at: return Format(at.ElementType) + "[" + new string(',', at.Rank - 1) + "]";
                case PointerType pt: return Format(pt.ElementType) + "*";
                case GenericParameter gp: return gp.Name;
                case GenericInstanceType gi: return TypeNames.Generic(Format(gi.ElementType), gi.GenericArguments.Select(Format));
            }
            string name = TypeNames.StripArity(t.Name);
            if (t.DeclaringType != null) return Format(t.DeclaringType) + "+" + name;
            return TypeNames.Alias(string.IsNullOrEmpty(t.Namespace) ? name : t.Namespace + "." + name);
        }

        /// <summary>Canonical <c>Type.Member(params)</c> spelling of a method reference, for fingerprints and coverage.</summary>
        internal static string FormatMethod(MethodReference m)
        {
            string generic = m is GenericInstanceMethod gim ? "<" + string.Join(",", gim.GenericArguments.Select(Format)) + ">" : "";
            string ps = string.Join(", ", m.Parameters.Select(p =>
            {
                TypeReference pt = StripModifiers(p.ParameterType);
                return pt is ByReferenceType br ? "ref " + Format(br.ElementType) : Format(pt);
            }));
            return Format(m.DeclaringType) + "." + m.Name + generic + "(" + ps + ")";
        }

        internal static string FormatField(FieldReference f) => Format(f.DeclaringType) + "." + f.Name;

        /// <summary>Identity of an assembly file: module version id, SHA-256 and file version (if any).</summary>
        internal AssemblyIdentity Identity(string name)
        {
            AssemblyDefinition a = Assembly(name);
            if (a == null) return null;
            string path = Path.Combine(_dir, name + ".dll");
            string sha;
            using (var s = SHA256.Create())
            using (FileStream f = File.OpenRead(path))
                sha = Convert.ToHexString(s.ComputeHash(f)).ToLowerInvariant();
            string fileVersion = a.CustomAttributes.FirstOrDefault(c => c.AttributeType.FullName == "System.Reflection.AssemblyFileVersionAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;
            return new AssemblyIdentity { Name = name, Mvid = a.MainModule.Mvid.ToString(), Sha256 = sha, FileVersion = fileVersion };
        }

        /// <summary>
        /// Reads the game version from the static initialiser of the game's <c>Version</c> class (the
        /// <c>CurrentVersion = new GameVersion(major, minor, patch)</c> assignment). Null if the pattern is not found.
        /// </summary>
        internal string GameVersion(string assembly)
        {
            try
            {
                TypeDefinition t = FindTypeDefinition(assembly, "Version");
                MethodDefinition cctor = t?.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic);
                if (cctor == null || !cctor.HasBody) return null;
                IList<Instruction> code = cctor.Body.Instructions;
                for (int i = 0; i < code.Count; i++)
                {
                    if (code[i].OpCode.Code != Code.Stsfld || !((FieldReference)code[i].Operand).Name.Contains("CurrentVersion")) continue;
                    int at = i - 1;
                    if (at < 0 || code[at].OpCode.Code != Code.Newobj) return null;
                    var parts = new List<int>();
                    for (int j = at - 1; j >= 0 && parts.Count < 3; j--)
                    {
                        int? n = ConstInt(code[j]);
                        if (n == null) break;
                        parts.Insert(0, n.Value);
                    }
                    return parts.Count == 3 ? string.Join(".", parts) : null;
                }
            }
            catch
            {
                // Best effort.
            }
            return null;
        }

        private static int? ConstInt(Instruction i)
        {
            switch (i.OpCode.Code)
            {
                case Code.Ldc_I4_M1: return -1;
                case Code.Ldc_I4_0: return 0;
                case Code.Ldc_I4_1: return 1;
                case Code.Ldc_I4_2: return 2;
                case Code.Ldc_I4_3: return 3;
                case Code.Ldc_I4_4: return 4;
                case Code.Ldc_I4_5: return 5;
                case Code.Ldc_I4_6: return 6;
                case Code.Ldc_I4_7: return 7;
                case Code.Ldc_I4_8: return 8;
                case Code.Ldc_I4_S: return (sbyte)i.Operand;
                case Code.Ldc_I4: return (int)i.Operand;
                default: return null;
            }
        }

        public void Dispose()
        {
            foreach (AssemblyDefinition a in _assemblies.Values) a?.Dispose();
            _assemblies.Clear();
        }
    }
}

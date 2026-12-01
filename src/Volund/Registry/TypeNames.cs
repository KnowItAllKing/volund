using System.Collections.Generic;
using System.Text;

namespace Volund.Registry
{
    /// <summary>
    /// The one spelling of a type that declarations, reports and both checkers use, so expected and found values
    /// compare as plain strings. Rules: namespace-qualified names (<c>UnityEngine.Vector3</c>); nested types joined with
    /// <c>+</c> (<c>HitData+DamageModifier</c>); generic arguments in angle brackets without arity
    /// (<c>System.Collections.Generic.List&lt;EnvSetup&gt;</c>); arrays <c>[]</c>; C# keywords for built-in types
    /// (<c>void</c>, <c>float</c>, <c>bool</c>, ...). By-ref is not part of a type: parameters carry it as a mode.
    /// </summary>
    internal static class TypeNames
    {
        private static readonly Dictionary<string, string> s_aliases = new Dictionary<string, string>
        {
            { "System.Void", "void" }, { "System.Boolean", "bool" }, { "System.Byte", "byte" }, { "System.SByte", "sbyte" },
            { "System.Char", "char" }, { "System.Int16", "short" }, { "System.UInt16", "ushort" }, { "System.Int32", "int" },
            { "System.UInt32", "uint" }, { "System.Int64", "long" }, { "System.UInt64", "ulong" }, { "System.Single", "float" },
            { "System.Double", "double" }, { "System.Decimal", "decimal" }, { "System.String", "string" }, { "System.Object", "object" },
            { "System.IntPtr", "nint" }, { "System.UIntPtr", "nuint" },
        };

        /// <summary>Maps a full CLR name of a built-in type to its keyword; returns other names unchanged.</summary>
        internal static string Alias(string fullName) => s_aliases.TryGetValue(fullName, out string a) ? a : fullName;

        /// <summary>
        /// Rewrites a hand-written type name into canonical form: keyword aliases at every level, no spaces around
        /// generic separators. Idempotent.
        /// </summary>
        internal static string Canonicalize(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            var sb = new StringBuilder();
            var token = new StringBuilder();
            void Flush()
            {
                if (token.Length == 0) return;
                sb.Append(Alias(token.ToString()));
                token.Clear();
            }
            foreach (char c in name)
            {
                if (c == '<' || c == '>' || c == ',' || c == '[' || c == ']' || c == '*')
                {
                    Flush();
                    sb.Append(c);
                }
                else if (char.IsWhiteSpace(c))
                {
                    Flush();
                }
                else token.Append(c);
            }
            Flush();
            return sb.ToString();
        }

        /// <summary>Joins generic arguments onto a base name: <c>Name&lt;A,B&gt;</c>. Strips any <c>`n</c> arity suffix.</summary>
        internal static string Generic(string baseName, IEnumerable<string> args)
        {
            int tick = baseName.IndexOf('`');
            if (tick >= 0) baseName = baseName.Substring(0, tick);
            return baseName + "<" + string.Join(",", args) + ">";
        }

        /// <summary>Strips a <c>`n</c> arity suffix from a type name segment.</summary>
        internal static string StripArity(string name)
        {
            int tick = name.IndexOf('`');
            return tick >= 0 ? name.Substring(0, tick) : name;
        }
    }
}

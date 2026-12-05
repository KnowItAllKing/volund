using System.Collections.Generic;
using System.Text;

namespace Volund.Registry
{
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

        internal static string Alias(string fullName) => s_aliases.TryGetValue(fullName, out string a) ? a : fullName;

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

        internal static string Generic(string baseName, IEnumerable<string> args)
        {
            int tick = baseName.IndexOf('`');
            if (tick >= 0) baseName = baseName.Substring(0, tick);
            return baseName + "<" + string.Join(",", args) + ">";
        }

        internal static string StripArity(string name)
        {
            int tick = name.IndexOf('`');
            return tick >= 0 ? name.Substring(0, tick) : name;
        }
    }
}

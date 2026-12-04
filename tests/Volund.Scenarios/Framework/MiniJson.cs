using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// A small JSON reader for files the scenarios observe (the game's runtime has no JSON library to rely on). Objects
    /// read as <c>Dictionary&lt;string, object&gt;</c>, arrays as <c>List&lt;object&gt;</c>, numbers as double.
    /// </summary>
    public static class MiniJson
    {
        /// <summary>Parses <paramref name="text"/>; throws FormatException with the offset on malformed input.</summary>
        public static object Parse(string text)
        {
            int at = 0;
            object value = Value(text, ref at);
            Space(text, ref at);
            if (at != text.Length) throw Bad(at, "text after the value");
            return value;
        }

        private static object Value(string s, ref int at)
        {
            Space(s, ref at);
            if (at >= s.Length) throw Bad(at, "a value");
            char c = s[at];
            if (c == '{') return Object(s, ref at);
            if (c == '[') return Array(s, ref at);
            if (c == '"') return String(s, ref at);
            if (Word(s, ref at, "true")) return true;
            if (Word(s, ref at, "false")) return false;
            if (Word(s, ref at, "null")) return null;
            return Number(s, ref at);
        }

        private static Dictionary<string, object> Object(string s, ref int at)
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            at++;
            Space(s, ref at);
            if (at < s.Length && s[at] == '}') { at++; return result; }
            while (true)
            {
                Space(s, ref at);
                if (at >= s.Length || s[at] != '"') throw Bad(at, "a property name");
                string key = String(s, ref at);
                Space(s, ref at);
                if (at >= s.Length || s[at] != ':') throw Bad(at, "':'");
                at++;
                result[key] = Value(s, ref at);
                Space(s, ref at);
                if (at < s.Length && s[at] == ',') { at++; continue; }
                if (at < s.Length && s[at] == '}') { at++; return result; }
                throw Bad(at, "',' or '}'");
            }
        }

        private static List<object> Array(string s, ref int at)
        {
            var result = new List<object>();
            at++;
            Space(s, ref at);
            if (at < s.Length && s[at] == ']') { at++; return result; }
            while (true)
            {
                result.Add(Value(s, ref at));
                Space(s, ref at);
                if (at < s.Length && s[at] == ',') { at++; continue; }
                if (at < s.Length && s[at] == ']') { at++; return result; }
                throw Bad(at, "',' or ']'");
            }
        }

        private static string String(string s, ref int at)
        {
            var sb = new StringBuilder();
            at++;
            while (at < s.Length)
            {
                char c = s[at++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (at >= s.Length) break;
                char e = s[at++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (at + 4 > s.Length || !int.TryParse(s.Substring(at, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                            throw Bad(at, "four hex digits");
                        sb.Append((char)code);
                        at += 4;
                        break;
                    default: throw Bad(at - 1, "an escape");
                }
            }
            throw Bad(at, "the closing quote");
        }

        private static double Number(string s, ref int at)
        {
            int start = at;
            while (at < s.Length && "+-0123456789.eE".IndexOf(s[at]) >= 0) at++;
            if (at == start || !double.TryParse(s.Substring(start, at - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                throw Bad(start, "a value");
            return v;
        }

        private static bool Word(string s, ref int at, string word)
        {
            if (string.CompareOrdinal(s, at, word, 0, word.Length) != 0) return false;
            at += word.Length;
            return true;
        }

        private static void Space(string s, ref int at)
        {
            while (at < s.Length && char.IsWhiteSpace(s[at])) at++;
        }

        private static FormatException Bad(int at, string expected) => new FormatException($"JSON: expected {expected} at offset {at}");
    }
}

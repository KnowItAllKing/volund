using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Volund.Checking
{
    /// <summary>
    /// A minimal JSON writer (Volund targets netstandard2.1, which has no JSON library), producing indented output
    /// so reports diff well. Write values in order; the writer inserts commas.
    /// </summary>
    internal sealed class JsonWriter
    {
        private readonly StringBuilder _sb = new StringBuilder();
        private readonly Stack<bool> _first = new Stack<bool>();
        private bool _afterName;

        public override string ToString() => _sb.ToString();

        internal JsonWriter BeginObject() => Open('{');
        internal JsonWriter EndObject() => Close('}');
        internal JsonWriter BeginArray() => Open('[');
        internal JsonWriter EndArray() => Close(']');

        internal JsonWriter Name(string name)
        {
            Separate();
            WriteString(name);
            _sb.Append(": ");
            _afterName = true;
            return this;
        }

        internal JsonWriter Value(string s)
        {
            Separate();
            if (s == null) _sb.Append("null");
            else WriteString(s);
            return this;
        }

        internal JsonWriter Value(bool b)
        {
            Separate();
            _sb.Append(b ? "true" : "false");
            return this;
        }

        internal JsonWriter Value(long n)
        {
            Separate();
            _sb.Append(n.ToString(CultureInfo.InvariantCulture));
            return this;
        }

        internal JsonWriter Prop(string name, string value) => Name(name).Value(value);
        internal JsonWriter Prop(string name, bool value) => Name(name).Value(value);
        internal JsonWriter Prop(string name, long value) => Name(name).Value(value);

        internal JsonWriter Prop(string name, IEnumerable<string> values)
        {
            Name(name).BeginArray();
            if (values != null)
                foreach (string v in values) Value(v);
            return EndArray();
        }

        private JsonWriter Open(char c)
        {
            Separate();
            _sb.Append(c);
            _first.Push(true);
            return this;
        }

        private JsonWriter Close(char c)
        {
            bool empty = _first.Pop();
            if (!empty) Newline();
            _sb.Append(c);
            return this;
        }

        private void Separate()
        {
            if (_afterName)
            {
                _afterName = false;
                return;
            }
            if (_first.Count == 0) return;
            if (!_first.Pop()) _sb.Append(',');
            _first.Push(false);
            Newline();
        }

        private void Newline()
        {
            _sb.Append('\n');
            _sb.Append(' ', _first.Count * 2);
        }

        private void WriteString(string s)
        {
            _sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': _sb.Append("\\\""); break;
                    case '\\': _sb.Append("\\\\"); break;
                    case '\n': _sb.Append("\\n"); break;
                    case '\r': _sb.Append("\\r"); break;
                    case '\t': _sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) _sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else _sb.Append(c);
                        break;
                }
            }
            _sb.Append('"');
        }
    }
}

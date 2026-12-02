using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Checking;

namespace Volund.Check
{
    /// <summary>
    /// Fingerprints a method body: SHA-256 over a normalised listing of its IL (opcodes; operands as canonical member
    /// names, literal values and instruction indices instead of metadata tokens or offsets; locals; exception
    /// handlers), plus the sorted list of members it references. Stable across recompiles of unchanged code, so a
    /// different hash means the code changed. Compiler-generated names have their numbers masked, so renumbered
    /// lambdas alone do not count as a change. Only hashes and member names are stored, never the body itself.
    /// </summary>
    internal static class Fingerprint
    {
        private static readonly Regex s_generated = new Regex(@"[^\s:(),]*<[^\s:(),]*");
        private static readonly Regex s_digits = new Regex(@"\d+");

        internal static MethodFingerprint Of(MethodDefinition method)
        {
            if (method == null || !method.HasBody) return null;
            MethodBody body = method.Body;
            IList<Instruction> code = body.Instructions;
            var index = new Dictionary<Instruction, int>();
            for (int i = 0; i < code.Count; i++) index[code[i]] = i;

            var text = new StringBuilder();
            var refs = new SortedSet<string>(StringComparer.Ordinal);
            foreach (VariableDefinition v in body.Variables) text.Append("local ").Append(CecilView.Format(v.VariableType)).Append('\n');
            foreach (ExceptionHandler h in body.ExceptionHandlers)
                text.Append("handler ").Append(h.HandlerType).Append(' ').Append(Idx(index, h.TryStart)).Append('-').Append(Idx(index, h.TryEnd))
                    .Append(' ').Append(Idx(index, h.HandlerStart)).Append('-').Append(Idx(index, h.HandlerEnd))
                    .Append(' ').Append(h.CatchType != null ? CecilView.Format(h.CatchType) : "").Append('\n');
            foreach (Instruction i in code)
            {
                text.Append(i.OpCode.Name);
                string operand = Operand(i.Operand, index, refs);
                if (operand != null) text.Append(' ').Append(operand);
                text.Append('\n');
            }

            string normalised = s_generated.Replace(text.ToString(), m => s_digits.Replace(m.Value, "#"));
            return new MethodFingerprint
            {
                Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalised))).ToLowerInvariant(),
                Instructions = code.Count,
                References = refs.Select(r => s_generated.Replace(r, m => s_digits.Replace(m.Value, "#"))).Distinct().ToList(),
            };
        }

        private static string Idx(Dictionary<Instruction, int> index, Instruction i) =>
            i == null ? "end" : index.TryGetValue(i, out int n) ? n.ToString(CultureInfo.InvariantCulture) : "?";

        private static string Operand(object operand, Dictionary<Instruction, int> index, SortedSet<string> refs)
        {
            switch (operand)
            {
                case null: return null;
                case Instruction target: return "->" + Idx(index, target);
                case Instruction[] targets: return "->[" + string.Join(",", targets.Select(t => Idx(index, t))) + "]";
                case MethodReference m:
                    string ms = CecilView.FormatMethod(m);
                    refs.Add("call " + ms);
                    return ms + " : " + CecilView.FormatReturn(m.ReturnType);
                case FieldReference f:
                    string fs = CecilView.FormatField(f);
                    refs.Add("field " + fs);
                    return fs + " : " + CecilView.Format(f.FieldType);
                case TypeReference t: return CecilView.Format(t);
                case string s: return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";
                case VariableDefinition v: return "V" + v.Index.ToString(CultureInfo.InvariantCulture);
                case ParameterDefinition p: return "A" + p.Sequence.ToString(CultureInfo.InvariantCulture);
                case CallSite c: return "callsite " + CecilView.FormatReturn(c.ReturnType) + "(" + string.Join(",", c.Parameters.Select(x => CecilView.Format(x.ParameterType))) + ")";
                case float r4: return r4.ToString("R", CultureInfo.InvariantCulture);
                case double r8: return r8.ToString("R", CultureInfo.InvariantCulture);
                case IFormattable n: return n.ToString(null, CultureInfo.InvariantCulture);
                default: return operand.ToString();
            }
        }

        /// <summary>Compares a current fingerprint with the baseline's.</summary>
        internal static BodyComparison Compare(MethodFingerprint baseline, MethodFingerprint current, bool recorded)
        {
            var c = new BodyComparison { Baseline = baseline, Current = current };
            if (!recorded) c.Status = BodyStatus.NoBaseline;
            else if (baseline == null && current == null) c.Status = BodyStatus.NoBody;
            else if (baseline == null || current == null) c.Status = BodyStatus.Changed;
            else if (baseline.Hash == current.Hash) c.Status = BodyStatus.Unchanged;
            else
            {
                c.Status = BodyStatus.Changed;
                c.ReferencesAdded = current.References.Except(baseline.References).ToList();
                c.ReferencesRemoved = baseline.References.Except(current.References).ToList();
            }
            return c;
        }
    }
}

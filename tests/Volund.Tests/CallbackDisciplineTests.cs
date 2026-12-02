using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests
{
    /// <summary>
    /// The one callback rule, checked on the built Volund.dll: a consumer delegate (one held by a wrapper type, or one a
    /// public member takes) is invoked only inside a type marked <c>[CallbackWrapper]</c> (or a closure it creates), in a
    /// method that enters the guard, leaves it and takes the decision; it is stored nowhere else; and only wrappers enter
    /// the guard. A synthetic assembly shows the scan reports each kind of breach.
    /// </summary>
    public class CallbackDisciplineTests
    {
        private const string WrapperAttribute = "CallbackWrapperAttribute";
        private const string GuardType = "Volund.Control.CallbackGuard";

        /// <summary>The built Volund.dll; fails (does not skip) when it is missing or older than its sources.</summary>
        internal static ModuleDefinition Volund()
        {
            string root = RegistryTests.RepoRoot();
            string dll = Path.Combine(root, "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
            Assert.True(File.Exists(dll), $"{dll} is missing: build src/Volund first.");
            DateTime built = File.GetLastWriteTimeUtc(dll);
            string src = Path.Combine(root, "src", "Volund");
            string newer = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
                .FirstOrDefault(f => File.GetLastWriteTimeUtc(f) > built);
            Assert.True(newer == null, $"{dll} is older than {newer}: rebuild src/Volund first.");
            return ReadAssembly(dll);
        }

        private static ModuleDefinition ReadAssembly(string dll)
        {
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(dll));
            return ModuleDefinition.ReadModule(dll, new ReaderParameters { AssemblyResolver = resolver });
        }

        // ------------------------------------------------------------------ the scan

        internal sealed class Findings
        {
            internal readonly List<string> RawInvocations = new List<string>();
            internal readonly List<string> StoredOutside = new List<string>();
            internal readonly List<string> UnguardedWrapperCalls = new List<string>();
            internal readonly List<string> GuardEnteredOutside = new List<string>();
            internal readonly List<string> DiscardedDecisions = new List<string>();
            internal readonly HashSet<string> ConsumerTypes = new HashSet<string>();
        }

        private static bool IsWrapper(TypeDefinition t)
        {
            for (; t != null; t = t.DeclaringType)
                if (t.CustomAttributes.Any(a => a.AttributeType.Name == WrapperAttribute)) return true;
            return false;
        }

        private static bool IsDelegate(TypeReference t)
        {
            string n = t.GetElementType().FullName;
            if (n.StartsWith("System.Func`") || n.StartsWith("System.Action`") || n == "System.Action") return true;
            try
            {
                TypeDefinition d = t.Resolve();
                return d?.BaseType?.FullName == "System.MulticastDelegate";
            }
            catch (AssemblyResolutionException)
            {
                return false;
            }
        }

        private static IEnumerable<TypeDefinition> AllTypes(ModuleDefinition m)
        {
            var stack = new Stack<TypeDefinition>(m.Types);
            while (stack.Count > 0)
            {
                TypeDefinition t = stack.Pop();
                yield return t;
                foreach (TypeDefinition n in t.NestedTypes) stack.Push(n);
            }
        }

        private static bool IsVisible(TypeDefinition t)
        {
            for (; t != null; t = t.DeclaringType)
                if (!(t.IsPublic || t.IsNestedPublic)) return false;
            return true;
        }

        private static bool IsWrapperMethod(MethodReference mr)
        {
            try
            {
                return IsWrapper(mr.DeclaringType.Resolve());
            }
            catch (AssemblyResolutionException)
            {
                return false;
            }
        }

        private static bool Inside(Instruction at, Instruction start, Instruction end) =>
            at.Offset >= start.Offset && (end == null || at.Offset < end.Offset);

        /// <summary>
        /// Enter, invoke, exit, decide in that order; the invocation inside a try whose finally holds the exit; the
        /// decision's result returned unchanged. A void method (the terminal path) must be Notify and takes no decision.
        /// </summary>
        private static string WrapperOrder(MethodDefinition md, int invokeAt, int enterAt, int exitAt, int decideAt)
        {
            var ins = md.Body.Instructions;
            if (enterAt < 0 || exitAt < 0) return "invokes a consumer delegate without enter and exit";
            if (!(enterAt < invokeAt && invokeAt < exitAt)) return "enter, invoke and exit are out of order";
            bool protectedExit = md.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Finally &&
                Inside(ins[exitAt], h.HandlerStart, h.HandlerEnd) && Inside(ins[invokeAt], h.TryStart, h.TryEnd));
            if (!protectedExit) return "the exit is not in a finally protecting the invocation";
            bool terminal = md.ReturnType.FullName == "System.Void";
            if (terminal) return md.Name == "Notify" && decideAt < 0 ? null : "a void wrapper method must be the terminal Notify, without a decision";
            if (decideAt < 0) return "invokes a consumer delegate without a decision";
            if (decideAt < exitAt) return "decides before the exit";
            // The decision's value goes straight to ret (possibly through a local and a branch, as debug builds emit).
            Instruction next = ins[decideAt].Next;
            int? local = null;
            for (int guard = 0; next != null && guard < 6; guard++)
            {
                switch (next.OpCode.Code)
                {
                    case Code.Ret:
                        return null;
                    case Code.Nop:
                        next = next.Next;
                        continue;
                    case Code.Stloc_0: case Code.Stloc_1: case Code.Stloc_2: case Code.Stloc_3: case Code.Stloc_S: case Code.Stloc:
                        if (local != null) return "the decision is not returned unchanged";
                        local = LocalIndex(next);
                        next = next.Next;
                        continue;
                    case Code.Br: case Code.Br_S:
                        next = (Instruction)next.Operand;
                        continue;
                    case Code.Ldloc_0: case Code.Ldloc_1: case Code.Ldloc_2: case Code.Ldloc_3: case Code.Ldloc_S: case Code.Ldloc:
                        if (local == null || LocalIndex(next) != local) return "the decision is not returned unchanged";
                        next = next.Next;
                        continue;
                    default:
                        return "the decision is not returned unchanged";
                }
            }
            return "the decision is not returned unchanged";
        }

        private static int LocalIndex(Instruction i) => i.OpCode.Code switch
        {
            Code.Stloc_0 or Code.Ldloc_0 => 0,
            Code.Stloc_1 or Code.Ldloc_1 => 1,
            Code.Stloc_2 or Code.Ldloc_2 => 2,
            Code.Stloc_3 or Code.Ldloc_3 => 3,
            _ => i.Operand is VariableDefinition v ? v.Index : -1,
        };

        internal static Findings Scan(ModuleDefinition m, params string[] selectedDelegateTypes)
        {
            var f = new Findings();
            List<TypeDefinition> types = AllTypes(m).ToList();
            // What wrappers hold, and every delegate the public surface takes from a consumer.
            foreach (TypeDefinition t in types.Where(IsWrapper))
                foreach (FieldDefinition fd in t.Fields.Where(x => IsDelegate(x.FieldType)))
                    f.ConsumerTypes.Add(fd.FieldType.FullName);
            foreach (TypeDefinition t in types.Where(IsVisible))
            {
                foreach (MethodDefinition md in t.Methods.Where(x => x.IsPublic || x.IsFamily || x.IsFamilyOrAssembly))
                    foreach (ParameterDefinition p in md.Parameters.Where(x => IsDelegate(x.ParameterType)))
                        f.ConsumerTypes.Add(p.ParameterType.FullName);
                foreach (EventDefinition e in t.Events.Where(x => x.AddMethod != null && x.AddMethod.IsPublic))
                    f.ConsumerTypes.Add(e.EventType.FullName);
            }

            if (selectedDelegateTypes.Length > 0)
                f.ConsumerTypes.IntersectWith(selectedDelegateTypes);
            foreach (TypeDefinition t in types)
            {
                bool wrapper = IsWrapper(t);
                bool guardItself = t.FullName == GuardType;
                // The compiler's caches of delegates Volund itself creates (method groups, lambdas without captures) are
                // not consumer delegates; a closure capturing one is (a display class field), and is reported.
                bool delegateCache = t.Name == "<>O" || t.Name == "<>c";
                if (!wrapper && !delegateCache)
                    foreach (FieldDefinition fd in t.Fields.Where(x => f.ConsumerTypes.Contains(x.FieldType.FullName)))
                        f.StoredOutside.Add($"{t.FullName}.{fd.Name} ({fd.FieldType.FullName})");
                foreach (MethodDefinition md in t.Methods.Where(x => x.HasBody))
                {
                    var ins = md.Body.Instructions;
                    var invocations = new List<int>();
                    int enterAt = -1, exitAt = -1, decideAt = -1;
                    for (int k = 0; k < ins.Count; k++)
                    {
                        if (!(ins[k].Operand is MethodReference mr)) continue;
                        string owner = mr.DeclaringType.FullName;
                        bool consumerCall = (mr.Name == "Invoke" || mr.Name == "BeginInvoke") && f.ConsumerTypes.Contains(owner);
                        if (consumerCall || mr.Name == "DynamicInvoke")
                        {
                            invocations.Add(k);
                            if (!wrapper) f.RawInvocations.Add($"{md.FullName} calls {owner}::{mr.Name}");
                        }
                        if (owner == GuardType)
                        {
                            if (mr.Name == "Enter" && enterAt < 0) enterAt = k;
                            if (mr.Name == "Exit") exitAt = k;
                            if (mr.Name.StartsWith("Decide")) decideAt = k;
                            if ((mr.Name == "Enter" || mr.Name == "Exit") && !wrapper && !guardItself)
                                f.GuardEnteredOutside.Add($"{md.FullName} calls {GuardType}::{mr.Name}");
                        }
                        // A caller that drops a wrapper's decision (the terminal Notify returns none).
                        if (ins[k].OpCode.Code is Code.Call or Code.Callvirt && mr.ReturnType.FullName == "System.Boolean" &&
                            IsWrapperMethod(mr) && k + 1 < ins.Count && ins[k + 1].OpCode.Code == Code.Pop)
                            f.DiscardedDecisions.Add($"{md.FullName} discards the decision of {mr.DeclaringType.Name}::{mr.Name}");
                    }
                    // A closure a wrapper creates runs only inside that wrapper's guarded call.
                    bool closure = t.Name.StartsWith("<") || md.Name.StartsWith("<");
                    if (!wrapper || closure) continue;
                    foreach (int invocation in invocations)
                    {
                        string problem = WrapperOrder(md, invocation, enterAt, exitAt, decideAt);
                        if (problem != null) f.UnguardedWrapperCalls.Add($"{md.FullName}: {problem}");
                    }
                }
            }
            return f;
        }

        // ------------------------------------------------------------------ Volund

        [Fact]
        public void ConsumerDelegatesAreInvokedOnlyInsideWrappersThroughTheGuard()
        {
            using ModuleDefinition m = Volund();
            Findings f = Scan(m);
            // The scan knows the consumer shapes (a sanity check that it is looking at the real thing).
            Assert.Contains("Volund.Contracts.Step", f.ConsumerTypes);
            Assert.Contains(f.ConsumerTypes, t => t.Contains("MotionStep"));
            Assert.Contains(f.ConsumerTypes, t => t.Contains("DamageChange") && t.Contains("DamageCause"));
            Assert.Contains(f.ConsumerTypes, t => t.Contains("Volund.Bodies.BodyFrame"));
            var looseClaims = m.GetType("Volund.Game.LooseBodies").Methods.Where(method => method.Name == "Claim").ToArray();
            Assert.Contains(looseClaims, method => method.Parameters.Count == 4);
            Assert.Contains(looseClaims, method => method.Parameters.Count == 5 && method.Parameters[4].ParameterType.FullName == "System.Boolean");
            foreach (var claim in looseClaims)
                Assert.All(claim.Parameters.Where(p => IsDelegate(p.ParameterType)), p =>
                    Assert.Contains(p.ParameterType.FullName, f.ConsumerTypes));
            Assert.Contains(f.ConsumerTypes, t => t.Contains("WindSample"));
            Assert.Contains("System.Action`1<Volund.ItemEvent>", f.ConsumerTypes);
            Assert.Contains("System.Func`3<System.String,System.Int32,System.Boolean>", f.ConsumerTypes);
            Assert.Contains("System.Func`3<System.String,System.String,System.Boolean>", f.ConsumerTypes);
            Assert.Contains(f.ConsumerTypes, t => t.Contains("ServiceStatus"));
            Assert.Contains("System.Func`1<System.Boolean>", f.ConsumerTypes);
            Assert.Contains("System.Action`1<System.Boolean>", f.ConsumerTypes);
            Assert.True(f.RawInvocations.Count == 0, "raw consumer invocations:\n" + string.Join("\n", f.RawInvocations));
            Assert.True(f.UnguardedWrapperCalls.Count == 0, string.Join("\n", f.UnguardedWrapperCalls));
            Assert.True(f.DiscardedDecisions.Count == 0, "decisions discarded:\n" + string.Join("\n", f.DiscardedDecisions));
        }

        [Fact]
        public void EquipmentPaymentUsesTheGuardedHealthRuleAndIntroducesNoConsumerCallback()
        {
            using var m = Volund();
            var payment = m.GetType("Volund.DamageChange").Methods.Single(method => method.Name == "PaidByEquipment");
            Assert.DoesNotContain(payment.Parameters, parameter => IsDelegate(parameter.ParameterType));
            var run = m.GetType("Volund.Control.DamageRules").Methods.Single(method => method.Name == "Run");
            var calls = run.Body.Instructions.Select(instruction => instruction.Operand).OfType<MethodReference>().ToList();
            int quote = calls.FindIndex(method => method.Name == "Call" && method.DeclaringType.Name.StartsWith("ConsumerFunc"));
            int commit = calls.FindIndex(method => method.Name == "Commit" && method.DeclaringType.FullName == "Volund.EquipmentEdit");
            Assert.True(quote >= 0 && commit > quote, "the guarded consumer quote must finish before the provider commits");
        }

        [Fact]
        public void ConsumerDelegatesAreStoredOnlyInWrappers()
        {
            using ModuleDefinition m = Volund();
            Findings f = Scan(m);
            Assert.True(f.StoredOutside.Count == 0, "consumer delegates stored outside a wrapper:\n" + string.Join("\n", f.StoredOutside));
        }

        [Fact]
        public void OnlyWrappersEnterTheGuard()
        {
            using ModuleDefinition m = Volund();
            Findings f = Scan(m);
            Assert.True(f.GuardEnteredOutside.Count == 0, string.Join("\n", f.GuardEnteredOutside));
        }

        [Fact]
        public void KitGuardsTheCompiledStep()
        {
            using var kit = ReadAssembly(Path.Combine(RegistryTests.RepoRoot(), "src", "Volund.Testing", "bin", RegistryTests.Configuration, "Volund.Testing.dll"));
            // The kit also accepts test predicates (RunUntil), which run between physics steps.
            var f = Scan(kit, "Volund.Contracts.Step", "Volund.Testing.KitStep");
            Assert.Contains("Volund.Contracts.Step", f.ConsumerTypes);
            Assert.Empty(f.RawInvocations);
            Assert.Empty(f.StoredOutside);
            Assert.Empty(f.UnguardedWrapperCalls);
            Assert.Empty(f.GuardEnteredOutside);
            Assert.Empty(f.DiscardedDecisions);
        }

        // ------------------------------------------------------------------ the scan itself

        private const string Breaches = @"
namespace Volund.Control
{
    [System.AttributeUsage(System.AttributeTargets.Class)] internal sealed class CallbackWrapperAttribute : System.Attribute { }
    internal sealed class CallbackGuard
    {
        internal void Enter() { }
        internal void Exit() { }
        internal bool Decide() => true;
    }
    [CallbackWrapper] internal sealed class Wrapper
    {
        private System.Func<bool> _fn;
        internal bool Guarded(CallbackGuard g) { g.Enter(); try { _fn(); } finally { g.Exit(); } return g.Decide(); }
        internal bool NoDecision(CallbackGuard g) { g.Enter(); try { return _fn(); } finally { g.Exit(); } }
        internal bool IgnoresDecision(CallbackGuard g) { g.Enter(); try { _fn(); } finally { g.Exit(); } g.Decide(); return true; }
        internal bool ExitNotInFinally(CallbackGuard g) { g.Enter(); _fn(); g.Exit(); return g.Decide(); }
        internal bool DecidesFirst(CallbackGuard g) { bool d = g.Decide(); g.Enter(); try { _fn(); } finally { g.Exit(); } return d; }
        internal void Notify(CallbackGuard g) { g.Enter(); try { _fn(); } finally { g.Exit(); } }
        internal void Fire(CallbackGuard g) { g.Enter(); try { _fn(); } finally { g.Exit(); } }
    }
}
namespace Volund
{
    public static class Api
    {
        public static void Take(System.Action<int> callback) => callback(1);
        public static void Keep(System.Func<string> later) => s_later = later;
        private static System.Func<string> s_later;
        internal static void Sneak(Volund.Control.CallbackGuard g) => g.Enter();
        public static System.Action Capture(System.Func<string> later) => () => later();
        internal static void Drop(Volund.Control.Wrapper w, Volund.Control.CallbackGuard g) { w.Guarded(g); w.Notify(g); }
        internal static bool Use(Volund.Control.Wrapper w, Volund.Control.CallbackGuard g) => w.Guarded(g);
    }
}";

        [Fact]
        public void TheScanReportsEachBreach()
        {
            byte[] image = Fixture.CompileSource("breaches", Breaches, Array.Empty<string>());
            using var ms = new MemoryStream(image);
            using ModuleDefinition m = ModuleDefinition.ReadModule(ms);
            Findings f = Scan(m);
            Assert.Contains(f.RawInvocations, x => x.Contains("Api::Take") && x.Contains("System.Action`1<System.Int32>"));
            Assert.Contains(f.StoredOutside, x => x.Contains("s_later"));
            Assert.Contains(f.StoredOutside, x => x.Contains("DisplayClass") && x.Contains("later"));
            Assert.Contains(f.RawInvocations, x => x.Contains("<Capture>"));
            Assert.Contains(f.UnguardedWrapperCalls, x => x.Contains("NoDecision"));
            Assert.DoesNotContain(f.UnguardedWrapperCalls, x => x.Contains("Guarded"));
            Assert.Contains(f.UnguardedWrapperCalls, x => x.Contains("IgnoresDecision") && x.Contains("not returned unchanged"));
            Assert.Contains(f.UnguardedWrapperCalls, x => x.Contains("ExitNotInFinally") && x.Contains("finally"));
            Assert.Contains(f.UnguardedWrapperCalls, x => x.Contains("DecidesFirst"));
            Assert.DoesNotContain(f.UnguardedWrapperCalls, x => x.Contains("::Notify"));
            Assert.Contains(f.UnguardedWrapperCalls, x => x.Contains("::Fire") && x.Contains("terminal Notify"));
            Assert.Contains(f.DiscardedDecisions, x => x.Contains("Drop") && x.Contains("Guarded"));
            Assert.DoesNotContain(f.DiscardedDecisions, x => x.Contains("Notify") || x.Contains("Use("));
            Assert.Contains(f.GuardEnteredOutside, x => x.Contains("Sneak"));
        }
    }
}

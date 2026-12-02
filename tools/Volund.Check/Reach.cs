using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Registry;

namespace Volund.Check
{
    /// <summary>
    /// Derives from a built Volund.dll which registry entries each service's code reaches, and compares that with what
    /// the registry says each service needs. Run by <c>volund-check coverage</c> and by the unit tests, so a requirement
    /// list that a merge or an edit leaves short fails the build instead of misreporting a service after a game update.
    /// <para>
    /// How a service's code is found (its roots): the delegates passed to <c>ServiceGate.TryRun/Run/Call</c> with that
    /// service's name, and the methods that check exactly one service (<c>Api.Require</c>, <c>Api.IsUsable</c>, a gate,
    /// <c>ServiceStates.Fault</c>, a hook installation) and mention no other. From the roots it follows calls, delegate
    /// creation, constructors of compiler-generated state machines, in-assembly virtual and interface implementations,
    /// and methods named in a string next to a type token or inside their own type (patch methods installed by name and
    /// methods a transpiler places in the game's code). It does not enter another service's roots: that code runs behind
    /// the other service's own check. An entry is reached when a reached method loads its registry field, or loads a
    /// binding field that was initialised from it.
    /// </para>
    /// <para>
    /// A service may reach, without listing them, the entries of a service it requires (<see cref="ServiceCatalog.Links"/>):
    /// its status already follows that service. Anything else must be listed in the entry's needs, or appear in
    /// <see cref="Shared"/> with the reason.
    /// </para>
    /// </summary>
    internal static class Reach
    {
        /// <summary>
        /// Reviewed paths through code that two services genuinely share, where the analysis cannot tell which concrete
        /// subject or caller is involved. Each item names the method the path passes through and the services that may
        /// pass through it without listing what lies beyond. Keep it short; every item is a judgement.
        /// </summary>
        internal static readonly SharedPath[] Shared =
        {
            SharedPath.Dispatch("Volund.Bodies.IBody", new[] { ServiceNames.Bodies, ServiceNames.LooseBodies },
                "The shared body subject calls its adapter through the IBody* interfaces, implemented once for creatures and " +
                "once for items; the analysis cannot see which. Bodies only build creature subjects and loose bodies only item " +
                "subjects (CreatureBodies.Claim, LooseBodies.Claim), so each follows only its own adapter."),
            SharedPath.Boundary("Volund.ItemSession::CommitEquipment", ServiceNames.Items,
                "A damage rule's equipment payment commits through the items session, which refuses (Unusable) unless the " +
                "items service enabled it and is running; health reaches no item entry past that refusal."),
            SharedPath.Boundary("Volund.Game.TraversalFrame::ClearSafely", ServiceNames.OrientedPresentation,
                "The traversal lease's visual teardown runs only for a lease that took presentation, catches every " +
                "exception and faults oriented-presentation, not the caller."),
        };

        /// <summary>
        /// Services whose requirement lists were derived with this check, added in 0.7.0: for them a listed entry the
        /// code never reaches fails too (a mirror of another service's list must not come back). The older services'
        /// lists predate the check and include members reached in ways it does not follow; for those it is information.
        /// </summary>
        internal static readonly string[] Strict =
        {
            ServiceNames.PeerChannel, ServiceNames.AdminListGuard, ServiceNames.OwnerRequests, ServiceNames.WorldClock,
            ServiceNames.DamageCredit, ServiceNames.ServerRecords, ServiceNames.BodyHolds,
        };

        internal sealed class SharedPath
        {
            private SharedPath(string target, string[] services, string owner, string why)
            {
                Target = target;
                Services = services;
                Owner = owner;
                Why = why;
            }

            /// <summary>
            /// The in-assembly interfaces or base types (full-name prefix) whose implementations these services follow only
            /// into types they own.
            /// </summary>
            internal static SharedPath Dispatch(string typePrefix, string[] services, string why) => new SharedPath(typePrefix, services, null, why);

            /// <summary>A method (<c>Type::Name</c>) that is <paramref name="owner"/>'s own guarded code, wherever it is called from.</summary>
            internal static SharedPath Boundary(string method, string owner, string why) => new SharedPath(method, Array.Empty<string>(), owner, why);

            internal string Target { get; }
            internal string[] Services { get; }
            /// <summary>Null for a dispatch narrowing; the owning service for a boundary.</summary>
            internal string Owner { get; }
            internal string Why { get; }
        }

        internal sealed class Finding
        {
            internal string Service;
            internal string Entry;
            internal string Path; // null: listed but never reached
            public override string ToString() => Path == null
                ? $"{Service} lists {Entry}, which its code never reaches (remove it, or mark a mirrored rule with WatchOnly)"
                : $"{Service} reaches {Entry} without requiring it, via {Path}";
        }

        internal sealed class Result
        {
            /// <summary>Per service, each reached entry id with one call path (innermost first).</summary>
            internal readonly Dictionary<string, Dictionary<string, string>> Reached = new Dictionary<string, Dictionary<string, string>>();
            internal readonly Dictionary<string, int> Roots = new Dictionary<string, int>();
            internal readonly List<Finding> Findings = new List<Finding>();
            /// <summary>Per service, declared entries the analysis did not see it reach (information only).</summary>
            internal readonly Dictionary<string, List<string>> Unreached = new Dictionary<string, List<string>>();
        }

        private sealed class Edge
        {
            internal MethodDefinition To;
            internal string GatedBy; // a service name when the edge is a delegate handed to that service's gate
            internal MethodDefinition Dispatch; // the virtual or interface method, when the edge is one of its implementations
        }

        /// <summary>
        /// Analyses <paramref name="volundDll"/> against <paramref name="catalog"/>. Tests pass other needs, links or shared
        /// paths to show that a dropped requirement, a dropped link or a mirrored list is caught.
        /// </summary>
        internal static Result Analyse(string volundDll, Catalog catalog, SharedPath[] shared = null,
            Func<Dependency, IReadOnlyList<Need>> needs = null, IReadOnlyList<ServiceLink> links = null)
        {
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(volundDll)));
            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(volundDll, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
            ModuleDefinition module = assembly.MainModule;
            // Only the library itself has services to attribute; the coverage tests' fixture assemblies have none.
            if (module.GetType("Volund.Registry.ServiceCatalog") == null)
            {
                var none = new Result();
                foreach (Service s in catalog.Services) { none.Reached[s.Id] = new Dictionary<string, string>(); none.Roots[s.Id] = 0; none.Unreached[s.Id] = new List<string>(); }
                return none;
            }
            var analysis = new Analysis(module, catalog, shared ?? Shared, needs ?? (e => e.Needs), links ?? catalog.Links);
            return analysis.Run();
        }

        private sealed class Analysis
        {
            private readonly ModuleDefinition _module;
            private readonly Catalog _catalog;
            private readonly HashSet<string> _serviceIds;
            private readonly Dictionary<string, string> _catalogFields = new Dictionary<string, string>();
            private readonly Dictionary<string, Dependency> _byHandle;
            private readonly List<MethodDefinition> _methods;
            private readonly Dictionary<MethodDefinition, List<Edge>> _edges = new Dictionary<MethodDefinition, List<Edge>>();
            private readonly Dictionary<MethodDefinition, HashSet<string>> _direct = new Dictionary<MethodDefinition, HashSet<string>>();
            private readonly Dictionary<MethodDefinition, HashSet<FieldDefinition>> _reads = new Dictionary<MethodDefinition, HashSet<FieldDefinition>>();
            private readonly Dictionary<FieldDefinition, HashSet<string>> _bindings = new Dictionary<FieldDefinition, HashSet<string>>();
            private readonly Dictionary<string, HashSet<MethodDefinition>> _roots = new Dictionary<string, HashSet<MethodDefinition>>();
            private readonly Dictionary<MethodDefinition, List<MethodDefinition>> _implementations = new Dictionary<MethodDefinition, List<MethodDefinition>>();
            private readonly Dictionary<string, List<MethodDefinition>> _byName = new Dictionary<string, List<MethodDefinition>>();

            private readonly SharedPath[] _shared;
            private readonly Func<Dependency, IReadOnlyList<Need>> _needs;
            private readonly IReadOnlyList<ServiceLink> _links;

            internal Analysis(ModuleDefinition module, Catalog catalog, SharedPath[] shared, Func<Dependency, IReadOnlyList<Need>> needs, IReadOnlyList<ServiceLink> links)
            {
                _module = module;
                _catalog = catalog;
                _shared = shared;
                _needs = needs;
                _links = links;
                _serviceIds = new HashSet<string>(catalog.Services.Select(s => s.Id));
                foreach (FieldInfo f in typeof(ServiceCatalog).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                    if (f.GetValue(null) is Service s) _catalogFields[f.Name] = s.Id;
                _byHandle = catalog.Entries.ToDictionary(e => e.Handle);
                _methods = module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();
                foreach (string id in _serviceIds) _roots[id] = new HashSet<MethodDefinition>();
                foreach (MethodDefinition m in module.GetTypes().SelectMany(t => t.Methods))
                {
                    if (!_byName.TryGetValue(m.Name, out var list)) _byName[m.Name] = list = new List<MethodDefinition>();
                    list.Add(m);
                }
            }

            private static TypeDefinition Resolve(TypeReference t)
            {
                try { return t?.Resolve(); }
                catch { return null; }
            }

            private static MethodDefinition Resolve(MethodReference m)
            {
                try { return m?.Resolve(); }
                catch { return null; }
            }

            private static FieldDefinition Resolve(FieldReference f)
            {
                try { return f?.Resolve(); }
                catch { return null; }
            }

            private string ServiceOf(Instruction i)
            {
                if (i.OpCode == OpCodes.Ldstr && i.Operand is string s && _serviceIds.Contains(s)) return s;
                if (i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f && f.DeclaringType.FullName == "Volund.Registry.ServiceCatalog" &&
                    _catalogFields.TryGetValue(f.Name, out string id)) return id;
                return null;
            }

            private string EntryOf(FieldReference f)
            {
                if (!f.DeclaringType.Namespace.StartsWith("Volund.Registry", StringComparison.Ordinal)) return null;
                return _byHandle.TryGetValue(f.DeclaringType.Name + "." + f.Name, out Dependency d) ? d.Id : null;
            }

            private static bool IsGate(MethodReference r)
            {
                string type = r.DeclaringType.FullName;
                return type == "Volund.ServiceGate" || type == "Volund.Api" && (r.Name == "Require" || r.Name == "IsUsable") ||
                       type == "Volund.ServiceStates" && r.Name == "Fault" || type == "Volund.Game.Hooks";
            }

            private static bool IsGeneratedType(TypeDefinition t) => t.Name.Contains("<");

            private void Implementations()
            {
                foreach (TypeDefinition t in _module.GetTypes())
                {
                    foreach (MethodDefinition m in t.Methods.Where(x => x.IsVirtual))
                    {
                        for (TypeDefinition b = Resolve(t.BaseType); b != null && b.Module == _module; b = Resolve(b.BaseType))
                            foreach (MethodDefinition bm in b.Methods.Where(x => x.IsVirtual && x.Name == m.Name && x.Parameters.Count == m.Parameters.Count))
                                Add(_implementations, bm, m);
                        for (TypeDefinition x = t; x != null && x.Module == _module; x = Resolve(x.BaseType))
                            foreach (InterfaceImplementation it in x.Interfaces)
                            {
                                TypeDefinition iface = Resolve(it.InterfaceType);
                                if (iface == null || iface.Module != _module) continue;
                                foreach (MethodDefinition im in iface.Methods.Where(y => (y.Name == m.Name || m.Name.EndsWith("." + y.Name, StringComparison.Ordinal)) &&
                                    y.Parameters.Count == m.Parameters.Count))
                                    Add(_implementations, im, m);
                            }
                    }
                }
            }

            private static void Add<TK, TV>(Dictionary<TK, List<TV>> map, TK key, TV value)
            {
                if (!map.TryGetValue(key, out var list)) map[key] = list = new List<TV>();
                if (!list.Contains(value)) list.Add(value);
            }

            private static HashSet<TV> Set<TK, TV>(Dictionary<TK, HashSet<TV>> map, TK key)
            {
                if (!map.TryGetValue(key, out var set)) map[key] = set = new HashSet<TV>();
                return set;
            }

            private void Scan(MethodDefinition m)
            {
                bool constructor = m.IsConstructor;
                var edges = _edges[m] = new List<Edge>();
                var pending = new HashSet<string>();
                var delegates = new List<MethodDefinition>();
                var mentioned = new HashSet<string>();
                var tokens = new HashSet<TypeDefinition>();
                string lastService = null;
                bool gate = false;
                foreach (Instruction i in m.Body.Instructions)
                {
                    string service = ServiceOf(i);
                    if (service != null)
                    {
                        lastService = service;
                        mentioned.Add(service);
                        delegates.Clear();
                    }
                    if (i.OpCode == OpCodes.Ldtoken && i.Operand is TypeReference token && Resolve(token) is TypeDefinition tt && tt.Module == _module) tokens.Add(tt);
                    if (i.Operand is FieldReference fr)
                    {
                        string entry = EntryOf(fr);
                        // Asking whether an entry resolved uses no game member.
                        bool check = i.Next?.Operand is MethodReference next && next.Name == "get_Resolved" &&
                                     next.DeclaringType.FullName == "Volund.Registry.Dependency";
                        if (entry != null && !check)
                        {
                            pending.Add(entry);
                            if (!constructor) Set(_direct, m).Add(entry);
                        }
                        else if (Resolve(fr) is FieldDefinition fd && fd.Module == _module)
                        {
                            if (i.OpCode == OpCodes.Stsfld || i.OpCode == OpCodes.Stfld)
                            {
                                if (pending.Count > 0 && HoldsBinding(fd)) Set(_bindings, fd).UnionWith(pending);
                                pending.Clear();
                            }
                            else Set(_reads, m).Add(fd);
                        }
                    }
                    if (i.Operand is MethodReference mr)
                    {
                        if (IsGate(mr))
                        {
                            gate = true;
                            if (lastService != null && mr.DeclaringType.FullName == "Volund.ServiceGate")
                                foreach (MethodDefinition d in delegates)
                                {
                                    _roots[lastService].Add(d);
                                    _gated.Add(d);
                                    edges.Add(new Edge { To = d, GatedBy = lastService });
                                }
                            delegates.Clear();
                            continue;
                        }
                        MethodDefinition md = Resolve(mr);
                        if (md == null || md.Module != _module) continue;
                        if (i.OpCode == OpCodes.Ldftn || i.OpCode == OpCodes.Ldvirtftn)
                        {
                            delegates.Add(md);
                            edges.Add(new Edge { To = md });
                            continue;
                        }
                        edges.Add(new Edge { To = md });
                        if ((i.OpCode == OpCodes.Callvirt || md.IsAbstract || md.DeclaringType.IsInterface) && _implementations.TryGetValue(md, out var impls))
                            foreach (MethodDefinition impl in impls) edges.Add(new Edge { To = impl, Dispatch = md });
                        if (i.OpCode == OpCodes.Newobj && IsGeneratedType(md.DeclaringType) &&
                            md.DeclaringType.Interfaces.Any(x => x.InterfaceType.Name.StartsWith("IEnumerator", StringComparison.Ordinal) || x.InterfaceType.Name == "IAsyncStateMachine"))
                            foreach (MethodDefinition x in md.DeclaringType.Methods) edges.Add(new Edge { To = x });
                    }
                    // A method named in a string: by a type token in the same method, or in its own type (patches by name).
                    if (i.OpCode == OpCodes.Ldstr && i.Operand is string name && _byName.TryGetValue(name, out var named))
                    {
                        foreach (MethodDefinition target in named)
                        {
                            TypeDefinition owner = target.DeclaringType;
                            bool sameType = false;
                            for (TypeDefinition x = m.DeclaringType; x != null; x = x.DeclaringType) sameType |= x == owner;
                            if (sameType || tokens.Contains(owner)) edges.Add(new Edge { To = target });
                        }
                    }
                }
                if (gate && mentioned.Count == 1 && m.DeclaringType.FullName != "Volund.Game.VolundPlugin") Set(_singles, m).Add(mentioned.First());
            }

            private readonly Dictionary<MethodDefinition, HashSet<string>> _singles = new Dictionary<MethodDefinition, HashSet<string>>();
            // Delegates handed to a service's gate belong to that service alone, whatever else they check inside.
            private readonly HashSet<MethodDefinition> _gated = new HashSet<MethodDefinition>();

            // A field that can hold a binding: not a flag, number, text or installed hook (reading those uses no member).
            private static bool HoldsBinding(FieldDefinition field)
            {
                TypeReference t = field.FieldType;
                if (t.IsPrimitive || t.MetadataType == MetadataType.String || t.FullName == "Volund.Game.Hook") return false;
                TypeDefinition d = Resolve(t);
                return d == null || !d.IsEnum;
            }

            internal Result Run()
            {
                Implementations();
                foreach (MethodDefinition m in _methods) Scan(m);
                foreach (var (m, services) in _singles)
                    if (!_gated.Contains(m))
                        foreach (string s in services) _roots[s].Add(m);
                foreach (SharedPath boundary in _shared.Where(p => p.Owner != null))
                {
                    // A boundary renamed away stops applying, and the findings it hid come back.
                    foreach (MethodDefinition m in _methods.Where(m => m.DeclaringType.FullName + "::" + m.Name == boundary.Target))
                        _roots[boundary.Owner].Add(m);
                }
                var owners = new Dictionary<MethodDefinition, HashSet<string>>();
                foreach (var (s, roots) in _roots)
                    foreach (MethodDefinition r in roots) Set(owners, r).Add(s);

                var result = new Result();
                foreach (string service in _serviceIds.OrderBy(s => s, StringComparer.Ordinal))
                {
                    var reached = new Dictionary<string, string>();
                    var via = new Dictionary<MethodDefinition, MethodDefinition>();
                    var seen = new HashSet<MethodDefinition>(_roots[service]);
                    var queue = new Queue<MethodDefinition>(_roots[service]);
                    string[] narrowed = _shared.Where(p => p.Owner == null && p.Services.Contains(service)).Select(p => p.Target).ToArray();

                    while (queue.Count > 0)
                    {
                        MethodDefinition m = queue.Dequeue();
                        string Path()
                        {
                            var parts = new List<string>();
                            MethodDefinition x = m;
                            for (int n = 0; x != null && n < 8; n++, via.TryGetValue(x, out x)) parts.Add(x.DeclaringType.Name + "." + x.Name);
                            return string.Join(" <- ", parts);
                        }
                        if (_direct.TryGetValue(m, out var direct))
                            foreach (string e in direct) if (!reached.ContainsKey(e)) reached[e] = Path();
                        if (_reads.TryGetValue(m, out var reads))
                            foreach (FieldDefinition f in reads)
                                if (_bindings.TryGetValue(f, out var entries))
                                    foreach (string e in entries) if (!reached.ContainsKey(e)) reached[e] = Path() + " [" + f.DeclaringType.Name + "." + f.Name + "]";
                        if (!_edges.TryGetValue(m, out var edges)) continue;
                        foreach (Edge edge in edges)
                        {
                            if (edge.GatedBy != null && edge.GatedBy != service) continue;
                            if (owners.TryGetValue(edge.To, out var owner) && !owner.Contains(service)) continue;
                            if (edge.Dispatch != null && narrowed.Any(t => edge.Dispatch.DeclaringType.FullName.StartsWith(t, StringComparison.Ordinal)) &&
                                !OwnsType(edge.To.DeclaringType, service)) continue;
                            if (seen.Add(edge.To))
                            {
                                via[edge.To] = m;
                                queue.Enqueue(edge.To);
                            }
                        }
                    }
                    result.Reached[service] = reached;
                    result.Roots[service] = _roots[service].Count;
                }
                Compare(result);
                return result;
            }

            // A type belongs to a service when it, or the type it is nested in, holds one of the service's roots
            // (the adapters nest their subject classes: CreatureBodies.Creature, LooseBodies.Loose).
            private bool OwnsType(TypeDefinition type, string service)
            {
                TypeDefinition outer = type;
                while (outer.DeclaringType != null) outer = outer.DeclaringType;
                return _roots[service].Any(r =>
                {
                    TypeDefinition t = r.DeclaringType;
                    while (t.DeclaringType != null) t = t.DeclaringType;
                    return t == outer;
                });
            }

            private void Compare(Result result)
            {
                foreach (Service service in _catalog.Services)
                {
                    var allowed = new HashSet<string>(_catalog.Entries.Where(e => _needs(e).Any(n => n.Service == service)).Select(e => e.Id));
                    foreach (Service required in Required(service))
                        allowed.UnionWith(_catalog.Entries.Where(e => _needs(e).Any(n => n.Service == required)).Select(e => e.Id));
                    foreach (var (entry, path) in result.Reached[service.Id].OrderBy(p => p.Key, StringComparer.Ordinal))
                        if (!allowed.Contains(entry) && !_catalog.Entries.Any(e => e.Id == entry && e.IsWatchOnly))
                            result.Findings.Add(new Finding { Service = service.Id, Entry = entry, Path = path });
                    result.Unreached[service.Id] = _catalog.Entries.Where(e => _needs(e).Any(n => n.Service == service) && !result.Reached[service.Id].ContainsKey(e.Id))
                        .Select(e => e.Id).ToList();
                    if (Strict.Contains(service.Id))
                        foreach (Dependency e in _catalog.Entries.Where(e => result.Unreached[service.Id].Contains(e.Id)))
                            if (!e.IsWatchOnly && e.Kind != DependencyKind.Assumption && !(e is NamedKeyDependency))
                                result.Findings.Add(new Finding { Service = service.Id, Entry = e.Id });
                }
            }

            // Every service this one requires, directly or through a chain of required links.
            private IEnumerable<Service> Required(Service service)
            {
                var found = new HashSet<Service>();
                var stack = new Stack<Service>(new[] { service });
                while (stack.Count > 0)
                {
                    Service at = stack.Pop();
                    foreach (ServiceLink l in _links.Where(l => l.Dependent == at && l.Kind == NeedKind.Required))
                        if (found.Add(l.Dependency)) stack.Push(l.Dependency);
                }
                return found;
            }
        }
    }
}

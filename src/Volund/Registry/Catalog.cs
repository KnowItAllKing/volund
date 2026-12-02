using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Volund.Registry.Dependencies;

namespace Volund.Registry
{
    /// <summary>The services Volund offers. Each dependency declares which of these need it.</summary>
    internal static class ServiceCatalog
    {
        internal static readonly Service ServerRecords = new Service(ServiceNames.ServerRecords, "World-backed character progress and latches.");
        internal static readonly Service BodyHolds = new Service(ServiceNames.BodyHolds, "Replicated timed body holds.");
        internal static readonly Service OwnerRequests = new Service(ServiceNames.OwnerRequests, "Requests to a loaded body owner.");
        internal static readonly Service AdminListGuard = new Service(ServiceNames.AdminListGuard, "Protect the server admin list.");
        internal static readonly Service PeerChannel = new Service(ServiceNames.PeerChannel, "Direct connection channels and admin checks.");
        internal static readonly Service Growth = new Service(ServiceNames.Growth, "Persistent credit on native maturity clocks.");

        internal static readonly Service DamageCredit = new Service(ServiceNames.DamageCredit, "Owner-side hit contributions and kill reports.");
        internal static readonly Service Health = new Service(ServiceNames.Health, "Damage, healing and lethal-hit attribution on the character owner.");

        internal static readonly Service SurfaceFootprints = new Service(ServiceNames.SurfaceFootprints, "Support and clearance for upright and oriented player volumes.");
        internal static readonly Service OrientedPresentation = new Service(ServiceNames.OrientedPresentation, "Lease-scoped visual orientation, replication and local camera pivot.");
        internal static readonly Service TraversalInput = new Service(ServiceNames.TraversalInput, "Lease-scoped traversal controls and action gates.");

        internal static readonly Service PlayerContacts = new Service(ServiceNames.PlayerContacts, "Character collisions on the local player.");

        internal static readonly Service PlayerSpeed = new Service(ServiceNames.PlayerSpeed, "Speed factors on the local player's native jog and sprint speed.");

        internal static readonly Service PlayerPose = new Service(ServiceNames.PlayerPose,
            "The low-slide pose (crouched, not sneaking), the crouch-key claim and the native crouch latch of the local player.");

        internal static readonly Service Motion = new Service(ServiceNames.Motion,
            "Owned-player motion: replacing or adjusting the local player's walking and swimming movement.");

        internal static readonly Service LooseBodies = new Service(ServiceNames.LooseBodies, "Experimental owned loose-body movement and path queries.");

        internal static readonly Service Bodies = new Service(ServiceNames.Bodies, "Experimental locomotion claims on owned dynamic creatures.");

        internal static readonly Service Wind = new Service(ServiceNames.Wind,
            "Additive wind: pushing the local player while vanilla walking or airborne movement runs.");

        internal static readonly Service TestInput = new Service(ServiceNames.TestInput,
            "Test input: replacing the local player's movement direction from an automated scenario.");

        internal static readonly Service Diagnostics = new Service(ServiceNames.Diagnostics,
            "Diagnostics: game version for reports and the in-game probes that check data-side dependencies.");

        internal static readonly Service Items = new Service(ServiceNames.Items, "Experimental owner-checked inventory edits.");

        internal static readonly Service EquipCompletion = new Service(ServiceNames.EquipCompletion, "Native timed equip completion.");

        internal static readonly Service WorldClock = new Service(ServiceNames.WorldClock, "World time, schedule inputs and server sleep limits.");

        internal static IReadOnlyList<Service> All { get; } = new[] { Motion, Wind, TestInput, Diagnostics, Health, Items, Bodies, LooseBodies, EquipCompletion, PlayerContacts, PlayerSpeed, PlayerPose, SurfaceFootprints, OrientedPresentation, TraversalInput, Growth, PeerChannel, AdminListGuard, OwnerRequests, WorldClock, DamageCredit, ServerRecords, BodyHolds };

        /// <summary>
        /// Every service that builds on another service, in one place. A dependent's status follows its dependencies,
        /// at start-up, in the offline checker and after a fault in mid-session; its registry entries list only what
        /// its own code reaches beyond them (held by <c>volund-check coverage</c>). Must stay acyclic.
        /// </summary>
        internal static IReadOnlyList<ServiceLink> Links { get; } = new[]
        {
            ServiceLink.Requires(OwnerRequests, PeerChannel, "requests and answers travel on the peer channel"),
            ServiceLink.Requires(ServerRecords, PeerChannel, "record reads, pushes and latches travel on the peer channel"),
            ServiceLink.Requires(BodyHolds, PeerChannel, "hold requests, renewals and releases travel on the peer channel"),
            ServiceLink.Uses(BodyHolds, Bodies, "holds on creatures are refused"),
            ServiceLink.Uses(BodyHolds, LooseBodies, "holds on dropped items are refused"),
            ServiceLink.Requires(DamageCredit, Health, "contributions are observed in health's damage path"),
            ServiceLink.Uses(DamageCredit, PeerChannel, "kill reports are not delivered"),
            ServiceLink.Uses(DamageCredit, OwnerRequests, "requested hits are unavailable"),
        };
    }

    /// <summary>
    /// The dependency registry: every declared dependency on the game, gathered from the declaration classes. Built
    /// once; invalid declarations (duplicate ids, bad ids, no service, unknown watch targets) throw at build time and
    /// fail the unit tests, never a player's game.
    /// </summary>
    internal sealed class Catalog
    {
        /// <summary>Every class holding real declarations. Add a new class here when adding a service's dependencies.</summary>
        internal static readonly Type[] DeclarationClasses =
        {
            typeof(GrowthDependencies),
            typeof(NetDependencies),
            typeof(RecordDependencies),
            typeof(OwnerDependencies),
            typeof(MotionDependencies),
            typeof(HealthDependencies),
            typeof(BodyDependencies),
            typeof(LocationComponents),
            typeof(LooseDependencies),
            typeof(WindDependencies),
            typeof(TestInputDependencies),
            typeof(DiagnosticsDependencies),
            typeof(ItemDependencies),
            typeof(PlayerDependencies),
            typeof(SurfaceDependencies),
            typeof(PresentationDependencies),
            typeof(TraversalDependencies),
            typeof(ClockDependencies),
            typeof(CreditDependencies),
            typeof(HoldDependencies),
        };

        private static Catalog s_main;

        /// <summary>The real registry.</summary>
        internal static Catalog Main => s_main ?? (s_main = Build(ServiceCatalog.All, ServiceCatalog.Links, DeclarationClasses));

        private static readonly Regex s_idPattern = new Regex("^[a-z0-9]+([.-][a-z0-9]+)*$");

        private Catalog(IReadOnlyList<Service> services, IReadOnlyList<ServiceLink> links, IReadOnlyList<Dependency> entries)
        {
            Services = services;
            Links = links;
            Entries = entries;
        }

        internal IReadOnlyList<Service> Services { get; }
        /// <summary>Which services build on which (see <see cref="ServiceCatalog.Links"/>).</summary>
        internal IReadOnlyList<ServiceLink> Links { get; }
        internal IReadOnlyList<Dependency> Entries { get; }

        internal Dependency Find(string id) => Entries.FirstOrDefault(e => e.Id == id);

        /// <summary>
        /// Collects every <c>static readonly Dependency</c> field of the given classes, in declaration order, and
        /// validates them. Also used by tests to build a registry for a synthetic game.
        /// </summary>
        internal static Catalog Build(IReadOnlyList<Service> services, params Type[] declarationClasses) =>
            Build(services, Array.Empty<ServiceLink>(), declarationClasses);

        internal static Catalog Build(IReadOnlyList<Service> services, IReadOnlyList<ServiceLink> links, params Type[] declarationClasses)
        {
            var entries = new List<Dependency>();
            foreach (Type cls in declarationClasses)
            {
                foreach (FieldInfo f in cls.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                             .Where(f => typeof(Dependency).IsAssignableFrom(f.FieldType))
                             .OrderBy(f => f.MetadataToken))
                {
                    if (!(f.GetValue(null) is Dependency d))
                        throw new InvalidOperationException($"{cls.Name}.{f.Name} is null.");
                    d.Handle = cls.Name + "." + f.Name;
                    entries.Add(d);
                }
            }
            Validate(services, links, entries);
            return new Catalog(services, links, entries);
        }

        private static void Validate(IReadOnlyList<Service> services, IReadOnlyList<ServiceLink> links, List<Dependency> entries)
        {
            var problems = new List<string>();
            foreach (ServiceLink link in links)
            {
                if (!services.Contains(link.Dependent) || !services.Contains(link.Dependency)) problems.Add($"link {link} ({link.DeclaredAt}): unknown service.");
                if (link.Dependent == link.Dependency) problems.Add($"link {link} ({link.DeclaredAt}): a service cannot build on itself.");
                if (string.IsNullOrWhiteSpace(link.Loses)) problems.Add($"link {link} ({link.DeclaredAt}): missing what the dependent loses.");
            }
            if (links.GroupBy(l => (l.Dependent, l.Dependency)).Any(g => g.Count() > 1)) problems.Add("a service link is declared twice.");
            foreach (Service s in services)
            {
                // Depth-first walk: a link chain that returns to its start is a cycle.
                var stack = new Stack<(Service At, int Depth)>();
                stack.Push((s, 0));
                while (stack.Count > 0)
                {
                    var (at, depth) = stack.Pop();
                    foreach (ServiceLink l in links.Where(l => l.Dependent == at))
                    {
                        if (l.Dependency == s) { problems.Add($"service {s.Id}: its links form a cycle."); stack.Clear(); break; }
                        if (depth < services.Count) stack.Push((l.Dependency, depth + 1));
                    }
                }
            }
            var ids = new HashSet<string>();
            foreach (Dependency d in entries)
            {
                string who = $"{d.Handle} ({d.DeclaredAt})";
                if (d.Id == null || !s_idPattern.IsMatch(d.Id)) problems.Add($"{who}: id '{d.Id}' must be lower case words joined by '.' or '-'.");
                else if (!ids.Add(d.Id)) problems.Add($"{who}: duplicate id '{d.Id}'.");
                if (string.IsNullOrWhiteSpace(d.Why)) problems.Add($"{who}: missing 'why'.");
                if (d.Needs.Count == 0) problems.Add($"{who}: belongs to no service.");
                foreach (Need n in d.Needs)
                    if (!services.Contains(n.Service)) problems.Add($"{who}: unknown service '{n.Service?.Id}'.");
                if (d.Needs.Select(n => n.Service).Distinct().Count() != d.Needs.Count) problems.Add($"{who}: a service is listed twice.");
                if (d is AssemblyTypeTarget t && (string.IsNullOrEmpty(t.Assembly) || string.IsNullOrEmpty(t.DeclaringType)))
                    problems.Add($"{who}: assembly and type are required.");
                if (d is MemberDependency m && string.IsNullOrEmpty(m.Name)) problems.Add($"{who}: member name is required.");
                if (d is AssumptionDependency a)
                {
                    if (string.IsNullOrWhiteSpace(a.Scenario)) problems.Add($"{who}: an assumption must name the scenario that verifies it.");
                    foreach (Dependency w in a.Watch)
                        if (w == null || !entries.Contains(w)) problems.Add($"{who}: watches an entry that is not in the registry.");
                }
            }
            if (problems.Count > 0)
                throw new InvalidOperationException("Invalid dependency registry:\n  " + string.Join("\n  ", problems));
        }
    }
}

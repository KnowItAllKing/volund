using System.Collections.Generic;
using System.Linq;
using Volund.Registry;

namespace Volund.Checking
{
    /// <summary>
    /// Turns entry results into per-service states. The rule: a service is <see cref="ServiceState.Disabled"/> when
    /// any entry it requires failed, <see cref="ServiceState.Degraded"/> when only entries it uses optionally failed,
    /// and <see cref="ServiceState.Available"/> otherwise. Entries not yet checkable (deferred probes, assumptions,
    /// offline-unverifiable names) never count against a service. A failed entry affects only the services that list it,
    /// and then, through <see cref="Follow"/>, the services that build on those (<see cref="ServiceCatalog.Links"/>).
    /// </summary>
    internal static class ServiceStatusRules
    {
        internal static ServiceStatus Evaluate(Service service, IEnumerable<EntryResult> results)
        {
            var failures = new List<DependencyFailure>();
            foreach (EntryResult r in results)
            {
                if (!r.IsFailure) continue;
                foreach (Need n in r.Entry.Needs)
                {
                    if (n.Service != service) continue;
                    failures.Add(new DependencyFailure(r.Entry.Id, n.Kind == NeedKind.Required, r.Entry.Expected, r.Found,
                        r.Detail, EntryOutcomes.Name(r.Outcome), r.Entry.DeclaredAt));
                }
            }
            ServiceState state = failures.Any(f => f.Required) ? ServiceState.Disabled
                : failures.Count > 0 ? ServiceState.Degraded
                : ServiceState.Available;
            return new ServiceStatus(service.Id, state, failures, Explain(service.Id, state, failures));
        }

        internal static List<ServiceStatus> EvaluateAll(IEnumerable<Service> services, IReadOnlyList<EntryResult> results) =>
            services.Select(s => Evaluate(s, results)).ToList();

        /// <summary>
        /// Applies the service links to each service's own status. A service whose required dependency is not usable is
        /// <see cref="ServiceState.Disabled"/>; one whose optional dependency is not usable is at most
        /// <see cref="ServiceState.Degraded"/>; a dependency still <see cref="ServiceState.Pending"/> keeps a usable
        /// dependent pending. Each such dependency adds one failure with outcome <c>dependency</c>, naming the service
        /// and quoting its summary. Dependencies are resolved first, so a chain is followed to its end. Links naming a
        /// service that is not in <paramref name="own"/> are ignored. Body holds need at least one usable body provider.
        /// </summary>
        internal static List<ServiceStatus> Follow(IReadOnlyList<ServiceStatus> own, IReadOnlyList<ServiceLink> links)
        {
            if (links == null || links.Count == 0) return own.ToList();
            var byName = new Dictionary<string, ServiceStatus>();
            foreach (ServiceStatus s in own) byName[s.Service] = s;
            var done = new Dictionary<string, ServiceStatus>();
            ServiceStatus Resolve(string name, int depth)
            {
                if (done.TryGetValue(name, out ServiceStatus r)) return r;
                ServiceStatus mine = byName[name];
                var unusable = new List<(ServiceLink Link, ServiceStatus Status)>();
                foreach (ServiceLink link in links)
                {
                    if (link.Dependent.Id != name || !byName.ContainsKey(link.Dependency.Id) || depth > links.Count) continue;
                    ServiceStatus dependency = Resolve(link.Dependency.Id, depth + 1);
                    if (!dependency.IsUsable) unusable.Add((link, dependency));
                }
                return done[name] = Combine(mine, unusable);
            }
            return own.Select(s => Resolve(s.Service, 0)).ToList();
        }

        private static ServiceStatus Combine(ServiceStatus own, List<(ServiceLink Link, ServiceStatus Status)> unusable)
        {
            if (unusable.Count == 0) return own;
            bool pending = unusable.Any(u => u.Status.State == ServiceState.Pending);
            bool IsBodyProvider(string service) => service == ServiceNames.Bodies || service == ServiceNames.LooseBodies;
            // Both providers are useful independently. Losing both rules out every hold.
            bool noBodyProvider = own.Service == ServiceNames.BodyHolds &&
                unusable.Count(u => IsBodyProvider(u.Status.Service) && u.Status.State != ServiceState.Pending) == 2;
            bool Required((ServiceLink Link, ServiceStatus Status) u) =>
                u.Link.Kind == NeedKind.Required || (noBodyProvider && IsBodyProvider(u.Status.Service));
            var failures = new List<DependencyFailure>(own.Failures);
            foreach (var (link, dependency) in unusable)
            {
                string expected = noBodyProvider && IsBodyProvider(dependency.Service)
                    ? "bodies or loose-bodies usable"
                    : $"service {dependency.Service} usable";
                failures.Add(new DependencyFailure(dependency.Service, Required((link, dependency)), expected,
                    dependency.State.ToString().ToLowerInvariant(), $"{Capital(link.Loses)}. {dependency.Summary}", "dependency", link.DeclaredAt));
            }
            var required = unusable.Where(u => Required(u) && u.Status.State != ServiceState.Pending).ToList();
            string names = string.Join(", ", unusable.Select(u => $"{u.Status.Service} ({u.Status.State.ToString().ToLowerInvariant()})"));
            switch (own.State)
            {
                case ServiceState.Available:
                case ServiceState.Degraded:
                    if (required.Count != 0)
                    {
                        string reason = noBodyProvider
                            ? "it needs a usable body provider (bodies or loose-bodies)"
                            : $"it builds on {Join(required)}, which is not usable";
                        return new ServiceStatus(own.Service, ServiceState.Disabled, failures,
                            $"{own.Service}: disabled; {reason}: " + string.Join(" ", required.Select(u => u.Status.Summary)));
                    }
                    if (pending)
                        return new ServiceStatus(own.Service, ServiceState.Pending, failures, $"{own.Service}: pending until {names} is checked.");
                    return new ServiceStatus(own.Service, ServiceState.Degraded, failures,
                        $"{own.Service}: degraded; " + string.Join("; ", unusable.Select(u => $"{u.Link.Loses} while {u.Status.Service} is {u.Status.State.ToString().ToLowerInvariant()}")) +
                        (own.State == ServiceState.Degraded ? ". " + own.Summary : "."));
                case ServiceState.Disabled:
                    return new ServiceStatus(own.Service, ServiceState.Disabled, failures, own.Summary + $" It also builds on {names}, which is not usable.");
                default:
                    return own;
            }
        }

        private static string Join(IEnumerable<(ServiceLink Link, ServiceStatus Status)> links) => string.Join(" and ", links.Select(l => l.Status.Service));
        private static string Capital(string text) => string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);

        private static string Explain(string id, ServiceState state, List<DependencyFailure> failures)
        {
            switch (state)
            {
                case ServiceState.Available: return $"{id}: available.";
                case ServiceState.Degraded:
                    return $"{id}: degraded; optional dependencies failed: {string.Join(", ", failures.Select(f => f.EntryId))}.";
                default:
                    return $"{id}: disabled; required dependencies failed: {string.Join(", ", failures.Where(f => f.Required).Select(f => f.EntryId))}" +
                           (failures.Any(f => !f.Required) ? $" (optional also failed: {string.Join(", ", failures.Where(f => !f.Required).Select(f => f.EntryId))})" : "") + ".";
            }
        }
    }
}

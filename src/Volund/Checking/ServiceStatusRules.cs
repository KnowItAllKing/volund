using System.Collections.Generic;
using System.Linq;
using Volund.Registry;

namespace Volund.Checking
{
    /// <summary>
    /// Turns entry results into per-service states. The rule: a service is <see cref="ServiceState.Disabled"/> when
    /// any entry it requires failed, <see cref="ServiceState.Degraded"/> when only entries it uses optionally failed,
    /// and <see cref="ServiceState.Available"/> otherwise. Entries not yet checkable (deferred probes, assumptions,
    /// offline-unverifiable names) never count against a service. A failed entry affects only the services that list it.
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

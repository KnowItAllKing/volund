using System;
using System.Collections.Generic;
using Volund.Registry;

namespace Volund.Checking
{
    internal static class HealthRewrite
    {
        internal static int CallIndex<T>(IReadOnlyList<T> code, Predicate<T> calls, MethodDependency method, int count)
        {
            int found = 0;
            int last = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (!calls(code[i])) continue;
                found++;
                last = i;
            }
            if (found != count) throw new InvalidOperationException($"Expected {count} calls to {method.Id}, found {found}.");
            return last;
        }

        internal static void SwitchOff(string part, string what, Exception e) => ServiceStates.Degrade(ServiceNames.Health, part, what, e);

        internal static List<T> ApplyPart<T>(MethodDependency part, List<T> original, Func<List<T>> rewrite)
        {
            if (ServiceStates.NamesPart(ServiceNames.Health, part.Id) || !ServiceStates.UsableWithoutTestOutages(ServiceNames.Health)) return original;
            try { return rewrite(); }
            catch (Exception e)
            {
                SwitchOff(part.Id, "matching " + part.Id + " IL", e);
                return original;
            }
        }

        internal static List<T> Apply<T>(MethodDependency target, List<T> original, Func<List<T>> rewrite)
        {
            if (!Api.IsUsable(ServiceNames.Health)) return original;
            try { return rewrite(); }
            catch (Exception e)
            {
                ServiceStates.Fault(ServiceNames.Health, "matching " + target.Id + " IL", e);
                return original;
            }
        }
    }
}

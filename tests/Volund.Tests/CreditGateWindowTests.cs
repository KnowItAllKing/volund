using System.Reflection;
using System.Runtime.Loader;

namespace Volund.Tests;

public class CreditGateWindowTests
{
    [Fact]
    public void AcceptCreditBeforeRequestsOpenIsUnavailable()
    {
        string output = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration);
        string bepinex = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RegistryTests.Managed)), "bepinex");
        var context = new AssemblyLoadContext("credit-gate-window", isCollectible: true);
        context.Resolving += (loader, name) => new[] { output, RegistryTests.Managed, bepinex }
            .Select(folder => Path.Combine(folder, name.Name + ".dll")).Where(File.Exists)
            .Select(loader.LoadFromAssemblyPath).FirstOrDefault();
        try
        {
            var volund = context.LoadFromAssemblyPath(Path.Combine(output, "Volund.dll"));
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var states = volund.GetType("Volund.ServiceStates", throwOnError: true);
            var status = volund.GetType("Volund.ServiceStatus", throwOnError: true);
            var available = Enum.Parse(volund.GetType("Volund.ServiceState", throwOnError: true), "Available");
            var names = (IReadOnlyList<string>)volund.GetType("Volund.Api", throwOnError: true).GetProperty("Services").GetValue(null);
            states.GetMethod("Reset", flags).Invoke(null, new object[] { names, null });
            var published = Array.CreateInstance(status, names.Count);
            for (int i = 0; i < names.Count; i++)
                published.SetValue(Activator.CreateInstance(status, BindingFlags.Instance | BindingFlags.NonPublic, null,
                    new[] { names[i], available, null, names[i] + ": available." }, null), i);
            states.GetMethod("Publish", flags).Invoke(null, new object[] { published, false });

            var accept = volund.GetType("Volund.Health", throwOnError: true).GetMethod("AcceptCredit", flags);
            var source = Activator.CreateInstance(accept.GetParameters()[0].ParameterType, "test", "gate", 0);
            var thrown = Assert.Throws<TargetInvocationException>(() => accept.Invoke(null, new[] { source, null }));
            Assert.Equal("Volund.ServiceUnavailableException", thrown.InnerException?.GetType().FullName);
        }
        finally
        {
            context.Unload();
        }
    }
}

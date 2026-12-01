using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using Volund.Contracts;
using Volund.Control;
using C = Volund.Contracts;

namespace Volund.Tests;

public class PortableAdapterTests
{
    [Theory]
    [InlineData(typeof(global::Volund.BodyMode), typeof(C.BodyMode))]
    [InlineData(typeof(global::Volund.FallMode), typeof(C.FallMode))]
    [InlineData(typeof(global::Volund.MotionPose), typeof(C.MotionPose))]
    [InlineData(typeof(global::Volund.MotionBranch), typeof(C.MotionBranch))]
    public void AdapterEnumCastsPreserveEveryNamedValue(Type native, Type portable)
    {
        Assert.Equal(Enum.GetNames(native), Enum.GetNames(portable));
        foreach (string name in Enum.GetNames(native))
            Assert.Equal(Convert.ToInt32(Enum.Parse(native, name)), Convert.ToInt32(Enum.Parse(portable, name)));
    }

    [Fact]
    public void CompiledGameAdapterPreservesEachVectorComponentBothWays()
    {
        // Load only the managed value type and adapter, without initializing the plugin or Unity.
        string root = RegistryTests.RepoRoot();
        var context = new AssemblyLoadContext("portable-vector-test", isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(Path.Combine(RegistryTests.Managed, "UnityEngine.CoreModule.dll"));
            string output = Path.Combine(root, "src", "Volund", "bin", RegistryTests.Configuration);
            context.LoadFromAssemblyPath(Path.Combine(output, "Volund.Contracts.dll"));
            var adapter = context.LoadFromAssemblyPath(Path.Combine(output, "Volund.dll"))
                .GetType("Volund.Game.ContractAdapter", throwOnError: true);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var v = new Vector3(-1.25f, 0.5f, 31f);
            var unity = adapter.GetMethod("Write", flags).Invoke(null, new object[] { v });
            var type = unity.GetType();
            Assert.Equal(v.X, (float)type.GetField("x").GetValue(unity));
            Assert.Equal(v.Y, (float)type.GetField("y").GetValue(unity));
            Assert.Equal(v.Z, (float)type.GetField("z").GetValue(unity));
            Assert.Equal(v, (Vector3)adapter.GetMethod("Read", flags).Invoke(null, new[] { unity }));
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void WaterContactOnlyDegradesMotionWhenUnavailable()
    {
        var need = Assert.Single(Registry.Dependencies.MotionDependencies.WaterContact.Needs);
        Assert.Equal(ServiceNames.Motion, need.Service.Id);
        Assert.Equal(Registry.NeedKind.Optional, need.Kind);
    }

    [Theory]
    [InlineData(MotionEnd.Blocked, Refusal.Blocked)]
    [InlineData(MotionEnd.WorldLeft, Refusal.NotOwner)]
    [InlineData(MotionEnd.OwnershipLost, Refusal.NotOwner)]
    public void RefusalUsesTheAuthorityDecision(MotionEnd end, Refusal expected)
    {
        var arbiter = new MotionArbiter(null, null) { Authority = _ => end };
        var admission = arbiter.TryStart(new object(), new Source("test", "body"), null, null, out _);
        Assert.Equal(expected, admission.Reason(arbiter.LastAuthority));
    }
}

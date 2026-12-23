using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class PeerAdmissionWiringTests
{
    [Fact]
    public void TickAsksAdmitsForTheNumberBeforeRegisteringItsLink()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var tick = BranchWalk.WithoutNops(dll.GetType("Volund.Game.PeerNetwork").Methods.Single(m => m.Name == "Tick"));
        int reconcileAt = tick.IndexOf(Assert.Single(tick, i => Describe(i) == "callvirt PeerTable`2::Reconcile"));
        Assert.Equal(new[] { "ldarg.0", "ldfld PeerNetwork.Protocol" }, tick.Skip(reconcileAt - 2).Take(2).Select(Describe));

        var reconcile = dll.GetType("Volund.Net.PeerTable`2").Methods.Single(m => m.Name == "Reconcile");
        Assert.Equal("PeerProtocol", reconcile.Parameters[2].ParameterType.Name);
        var code = BranchWalk.WithoutNops(reconcile);

        var add = Assert.Single(code, i => i.Operand is MethodReference m && m.Name == "Add" &&
            m.DeclaringType.Name == "Dictionary`2" && Describe(code[code.IndexOf(i) - 3]) == "ldfld PeerTable`2.connected");
        int addAt = code.IndexOf(add);
        string number = Load(code[addAt - 2]);
        Assert.StartsWith("ldloc ", number);

        var admits = Assert.Single(code, i => Describe(i) == "callvirt PeerProtocol::Admits");
        int admitsAt = code.IndexOf(admits);
        Assert.True(admitsAt < addAt, "Admits must be asked before connected.Add");
        Assert.Equal(new[] { "ldarg.3", number }, code.Skip(admitsAt - 2).Take(2).Select(Load));
        var stored = Assert.Single(code, i => i.OpCode.Name.StartsWith("stloc") && "ldloc " + LocalIndex(i) == number);
        Assert.True(code.IndexOf(stored) < admitsAt, "Admits must read the number the loop stored");

        int refused = BranchWalk.Land(code, admitsAt + 1, top: false);
        Assert.True(refused > addAt, $"a refused number must skip connected.Add, but lands at {refused}");
        int admitted = BranchWalk.Land(code, admitsAt + 1, top: true);
        Assert.True(admitted < addAt, $"an admitted number must reach connected.Add, but lands at {admitted}");
        Assert.DoesNotContain(code.Skip(admitted).Take(addAt - admitted),
            i => i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw);

        var skips = code.Take(admitsAt)
            .SelectMany(i => BranchWalk.Targets(code, i).Select(target => (At: code.IndexOf(i), Target: target)))
            .SelectMany(b => new[] { false, true }.Select(top => (b.At, Lands: BranchWalk.Land(code, b.Target, top))))
            .Where(b => b.Lands > admitsAt && b.Lands <= addAt)
            .ToList();
        Assert.True(skips.Count == 0, "no branch before Admits may land between Admits and connected.Add, but " +
            string.Join(", ", skips.Select(b => $"the branch at {b.At} lands at {b.Lands}")));
    }

    [Fact]
    public void TickStoresTheLocalNumberBeforeTheServerNumberOnEveryPath()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(dll.GetType("Volund.Game.PeerNetwork").Methods.Single(m => m.Name == "Tick"));

        int localAt = code.IndexOf(Assert.Single(code, i => Describe(i) == "stfld PeerProtocol.Local"));
        Assert.Equal(new[] { "ldarg.0", "ldfld PeerNetwork.Protocol", "call BodyPeers::get_Local" },
            code.Skip(localAt - 3).Take(3).Select(Describe));
        int numberAt = code.IndexOf(Assert.Single(code, i => Describe(i) == "callvirt PeerProtocol::ServerNumber"));
        int serverAt = code.IndexOf(Assert.Single(code, i => Describe(i) == "stfld PeerProtocol.Server"));
        Assert.True(localAt < numberAt && numberAt < serverAt,
            $"Local must be stored before ServerNumber is asked and Server is stored, but they are at {localAt}, {numberAt} and {serverAt}");

        Assert.DoesNotContain(code.Skip(localAt).Take(serverAt - localAt + 1),
            i => i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw);
        var into = code.Where(i => BranchWalk.Targets(code, i).Any(target => target > localAt && target <= serverAt)).ToList();
        Assert.True(into.Count == 0, "no branch may land after the Local store and reach the Server store, but " +
            string.Join(", ", into.Select(i => $"the branch at {code.IndexOf(i)} does")));
    }

    [Fact]
    public void TickStoresTheServerNumberThroughServerNumberBeforeThePeerLoop()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var tick = dll.GetType("Volund.Game.PeerNetwork").Methods.Single(m => m.Name == "Tick");
        var code = BranchWalk.WithoutNops(tick);

        int serverAt = code.IndexOf(Assert.Single(code, i => Describe(i) == "ldfld PeerNetwork.server"));
        var flag = code.Skip(serverAt).First(i => i.OpCode.FlowControl == FlowControl.Next && i.OpCode.Name.StartsWith("stloc"));
        string load = "ldloc " + LocalIndex(flag);

        var store = Assert.Single(code, i => Describe(i) == "stfld PeerProtocol.Server");
        int storeAt = code.IndexOf(store);
        Assert.Equal(new[]
        {
            "ldarg.0", "ldfld PeerNetwork.Protocol", "ldarg.0", "ldfld PeerNetwork.Protocol", "ldarg.0", "ldfld PeerNetwork.world",
            load, "call BodyPeers::Server", load, "callvirt PeerProtocol::ServerNumber", "stfld PeerProtocol.Server",
        }, code.Skip(storeAt - 10).Take(11).Select(i => i.OpCode.Name.StartsWith("ldloc") ? "ldloc " + LocalIndex(i) : Describe(i)));
        Assert.Single(code, i => Describe(i) == "call BodyPeers::Server");
        Assert.True(code.IndexOf(flag) < storeAt, "the server flag must be read before the store");

        int peersAt = code.IndexOf(Assert.Single(code, i => Describe(i) == "ldfld PeerNetwork.peers"));
        int reconcileAt = code.IndexOf(Assert.Single(code, i => Describe(i) == "callvirt PeerTable`2::Reconcile"));
        Assert.True(storeAt < peersAt && peersAt < reconcileAt, "the server number must be stored before the peer loop");
    }

    [Fact]
    public void OnlyTheFrameHandlerReadsTheConnectionTableWithoutAskingTheSocket()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var network = dll.GetType("Volund.Game.PeerNetwork");
        var code = network.Methods.Concat(network.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions.Select(i => (Method: Source(m), Text: Describe(i)))).ToList();
        string[] Methods(string text) => code.Where(c => c.Text == text).Select(c => c.Method).Distinct().Order().ToArray();

        Assert.Equal(new[] { "HasRoute", "Transmit" }, Methods("callvirt PeerTable`2::TryGetOpen"));
        Assert.Equal(new[] { "ConnectedCharacters", "FindReady" }, Methods("callvirt PeerTable`2::IsReadyAndOpen"));
        Assert.Equal(new[] { "Link" }, Methods("callvirt PeerTable`2::TryGet"));
        Assert.Equal(new[] { ".ctor" }, Methods("ldfld PeerNetwork.ready"));
        Assert.Equal(new[] { ".ctor" }, Methods("ldfld PeerNetwork.open"));
        Assert.Equal(new[] { ".ctor" }, Methods("ldsfld NetDependencies.RpcConnected"));
        Assert.DoesNotContain(code, c => c.Text.EndsWith("::IsConnected") || c.Text.EndsWith("::IsReady"));
        Assert.Equal(new[] { ".ctor", "HasRoute", "Link", "Tick", "Transmit", "ConnectedCharacters", "FindReady" }.Order(),
            code.Where(c => c.Text.EndsWith("ld PeerNetwork.connected")).Select(c => c.Method).Distinct().Order());
    }

    private static string Source(MethodDefinition method)
    {
        int end = method.Name.StartsWith('<') ? method.Name.IndexOf('>') : -1;
        return end > 1 ? method.Name[1..end] : method.Name;
    }

    private static int LocalIndex(Instruction i) => i.OpCode.Code switch
    {
        Code.Stloc_0 or Code.Ldloc_0 => 0,
        Code.Stloc_1 or Code.Ldloc_1 => 1,
        Code.Stloc_2 or Code.Ldloc_2 => 2,
        Code.Stloc_3 or Code.Ldloc_3 => 3,
        _ => ((VariableDefinition)i.Operand).Index,
    };

    private static string Load(Instruction i) =>
        i.OpCode.Name.StartsWith("ldloc") && !i.OpCode.Name.StartsWith("ldloca") ? "ldloc " + LocalIndex(i) : Describe(i);

    private static string Describe(Instruction i) => i.Operand switch
    {
        FieldReference f => $"{i.OpCode} {f.DeclaringType.Name}.{f.Name}",
        MethodReference m => $"{i.OpCode} {m.DeclaringType.Name}::{m.Name}",
        VariableDefinition v => $"{i.OpCode} V_{v.Index}",
        _ => i.OpCode.ToString(),
    };
}

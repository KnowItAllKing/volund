using Mono.Cecil;
using Volund.Registry;

namespace Volund.Tests;

[Collection(SerialState.Name)]
public class QueuedEquipTests : IDisposable
{
    private static readonly Source Owner = new("example.equip", "outage");
    private readonly object owner = new(), item = new(), action = new();

    public QueuedEquipTests()
    {
        ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
        ServiceStates.Publish(ServiceCatalog.All.Select(s => new ServiceStatus(s.Id, ServiceState.Available, null, s.Id + ": available.")).ToArray());
        TestOutages.Start(new[] { "valheim.exe", TestOutages.Argument }, headless: false);
    }

    public void Dispose()
    {
        TestOutages.Start(Array.Empty<string>(), headless: false);
        ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
    }

    [Fact]
    public void AnOutageRecordsNoCompletionAndTakesNone()
    {
        var queue = new QueuedEquip();
        using (TestOutages.Inject(Owner, ServiceNames.EquipCompletion, "probe"))
        {
            queue.Begin(owner, item, action);
            Assert.False(queue.Take(owner, item, action));
        }
        Assert.False(queue.Take(owner, item, action));
        queue.End();

        queue.Begin(owner, item, action);
        using (TestOutages.Inject(Owner, ServiceNames.EquipCompletion, "probe"))
            Assert.False(queue.Take(owner, item, action));
        queue.End();

        queue.Begin(owner, item, action);
        Assert.True(queue.Take(owner, item, action));
        Assert.False(queue.Take(owner, item, action));
        queue.End();
    }

    [Fact]
    public void ItemsRecordsAndTakesQueuedEquipsThroughTheGatedQueue()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var items = dll.GetType("Volund.Items");
        bool Calls(string method, string name) => items.Methods.Single(m => m.Name == method).Body.Instructions.Any(i =>
            i.Operand is MethodReference m && m.DeclaringType.FullName == "Volund.QueuedEquip" && m.Name == name);
        Assert.True(Calls("FinishQueuedEquip", "Begin"), "FinishQueuedEquip records the completion outside QueuedEquip.Begin.");
        Assert.True(Calls("TakeEquipCompletion", "Take"), "TakeEquipCompletion answers outside QueuedEquip.Take.");
    }
}

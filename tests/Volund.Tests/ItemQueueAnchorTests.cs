using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class ItemQueueAnchorTests
{
    [Fact]
    public void QueueOnlyContactsAreIndependentOfItemRecords()
    {
        foreach (string id in new[] { "items.action-item", "items.advance-queue" })
            Assert.Equal(ServiceNames.EquipCompletion, Assert.Single(Registry.Catalog.Main.Find(id).Needs).Service.Id);
        var equip = Registry.Catalog.Main.Find("items.equip").Needs.Select(n => n.Service.Id);
        Assert.Contains(ServiceNames.Items, equip);
        Assert.Contains(ServiceNames.EquipCompletion, equip);
    }

    [Fact]
    public void EquipAtQueueCompletionLoadsTheItemFromOneActionLocal()
    {
        string path = Path.Combine(RegistryTests.Managed, "assembly_valheim.dll");
        if (!File.Exists(path)) return;
        using var module = ModuleDefinition.ReadModule(path);
        var body = module.GetType("Player").Methods.Single(m => m.Name == "UpdateActionQueue").Body.Instructions;
        var call = Assert.Single(body, i => i.Operand is MethodReference m && m.Name == "EquipItem");
        Assert.Equal(Code.Ldc_I4_1,call.Previous.OpCode.Code);
        var item = Assert.IsAssignableFrom<FieldReference>(call.Previous.Previous.Operand);
        Assert.Equal("Player/MinorActionData",item.DeclaringType.FullName);
        Assert.Equal("m_item",item.Name);
        Assert.StartsWith("ldloc",call.Previous.Previous.Previous.OpCode.Name);
    }
}

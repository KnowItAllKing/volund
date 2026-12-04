using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Registry;

namespace Volund.Tests;

public class RecordRegistryTests
{
    // An entry the record service binds must disable it when the entry breaks, or the offline report overstates it.
    [Fact]
    public void EveryEntryTheRecordServiceBindsRequiresTheService()
    {
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
        Assert.True(File.Exists(dll), $"{dll} is missing: build src/Volund first.");
        using var module = ModuleDefinition.ReadModule(dll);
        var service = module.GetType("Volund.Game.RecordService");
        var types = new List<TypeDefinition> { service };
        for (int i = 0; i < types.Count; i++) types.AddRange(types[i].NestedTypes);
        var handles = types.SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Where(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f && f.DeclaringType.Namespace == "Volund.Registry.Dependencies")
            .Select(i => ((FieldReference)i.Operand).DeclaringType.Name + "." + ((FieldReference)i.Operand).Name).ToHashSet();
        var entries = Catalog.Main.Entries.Where(e => handles.Contains(e.Handle)).ToList();
        Assert.Equal(handles.Count, entries.Count);
        Assert.True(entries.Count > 50, $"only {entries.Count} bindings found");
        var missing = entries.Where(e => !e.RequiredBy.Any(s => s.Id == ServiceNames.ServerRecords)).Select(e => e.Id).ToList();
        Assert.Empty(missing);
    }
}

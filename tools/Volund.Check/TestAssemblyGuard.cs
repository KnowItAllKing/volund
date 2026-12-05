using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace Volund.Check
{
    internal static class TestAssemblyGuard
    {
        internal static bool IsTestOnly(string name) =>
            name.StartsWith("Bench.", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Bench", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".Scenarios", StringComparison.OrdinalIgnoreCase) ||
            name.IndexOf(".Scenarios.", StringComparison.OrdinalIgnoreCase) >= 0;

        internal static string StagedFile(string path) =>
            IsTestOnly(Path.GetFileName(path)) ? "a test-only file is staged for release" : null;

        internal static List<string> Scan(byte[] image)
        {
            using var stream = new MemoryStream(image, writable: false);
            using var assembly = AssemblyDefinition.ReadAssembly(stream);
            var findings = new List<string>();
            if (IsTestOnly(assembly.Name.Name)) findings.Add($"test-only assembly {assembly.Name.Name}");
            foreach (var module in assembly.Modules)
                foreach (var reference in module.AssemblyReferences)
                    if (IsTestOnly(reference.Name)) findings.Add($"references test-only assembly {reference.Name}");
            return findings;
        }
    }
}

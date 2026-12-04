using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace Volund.Check
{
    /// <summary>
    /// Keeps in-game test code out of the release: the external test harness's assemblies (Bench.*) and scenario plugins
    /// (*.Scenarios) never ship, and no shipped assembly references them.
    /// </summary>
    internal static class TestAssemblyGuard
    {
        /// <summary>True for the name of a test-only assembly, or of a file built with one (.dll, .pdb, .xml, .deps.json).</summary>
        internal static bool IsTestOnly(string name) =>
            name.StartsWith("Bench.", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Bench", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".Scenarios", StringComparison.OrdinalIgnoreCase) ||
            name.IndexOf(".Scenarios.", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>A finding when a staged file is a test-only one by its name, else null.</summary>
        internal static string StagedFile(string path) =>
            IsTestOnly(Path.GetFileName(path)) ? "a test-only file is staged for release" : null;

        /// <summary>Findings for an assembly that is test-only or references a test-only assembly.</summary>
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

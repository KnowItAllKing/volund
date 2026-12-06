using System.Runtime.CompilerServices;

namespace Volund.Registry
{
    internal static class Declare
    {
        internal static TypeDependency Type(string id, string why, string assembly, string type, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new TypeDependency(id, why, needs, Where(file, line), assembly, type);

        internal static MethodDependency Method(string id, string why, string assembly, string type, string name,
            Scope scope, string returns, string[] parameters, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new MethodDependency(id, why, needs, Where(file, line), assembly, type, name, scope, returns, parameters);

        internal static FieldDependency Field(string id, string why, string assembly, string type, string name,
            Scope scope, string fieldType, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new FieldDependency(id, why, needs, Where(file, line), assembly, type, name, scope, fieldType);

        internal static FieldDependency Constant(string id, string why, string assembly, string type, string name,
            string fieldType, Need[] needs, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new FieldDependency(id, why, needs, Where(file, line), assembly, type, name, Scope.Static, fieldType)
                { FingerprintConstant = true };

        internal static PropertyDependency Property(string id, string why, string assembly, string type, string name,
            Scope scope, string propertyType, bool get, bool set, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new PropertyDependency(id, why, needs, Where(file, line), assembly, type, name, scope, propertyType, get, set);

        internal static NamedKeyDependency AnimatorParameter(string id, string why, string name, AnimatorParameterType type,
            string landmarkAssembly, string landmarkType, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.AnimatorParameter, id, why, needs, Where(file, line), name, type,
                landmarkAssembly, landmarkType);

        internal static NamedKeyDependency CreatureAnimatorParameter(string id, string why, string name, AnimatorParameterType type,
            string landmarkAssembly, string landmarkType, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.AnimatorParameter, id, why, needs, Where(file, line), name, type,
                landmarkAssembly, landmarkType, creatureOnly: true);

        internal static NamedKeyDependency Prefab(string id, string why, string name, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.Prefab, id, why, needs, Where(file, line), name, null, null, null);

        internal static NamedKeyDependency Environment(string id, string why, string name, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.Environment, id, why, needs, Where(file, line), name, null, null, null);

        internal static AssumptionDependency Assumption(string id, string why, string statement, string scenario,
            Dependency[] watch, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new AssumptionDependency(id, why, needs, Where(file, line), statement, scenario, watch);

        internal static T WatchOnly<T>(this T entry) where T : Dependency
        {
            entry.IsWatchOnly = true;
            return entry;
        }

        internal static string Where(string file, int line)
        {
            string path = (file ?? "").Replace('\\', '/');
            foreach (string root in new[] { "/src/", "/tests/", "/tools/" })
            {
                int at = path.LastIndexOf(root, System.StringComparison.Ordinal);
                if (at >= 0)
                {
                    path = path.Substring(at + 1);
                    break;
                }
            }
            return path + ":" + line;
        }
    }
}

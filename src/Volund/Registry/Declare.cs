using System.Runtime.CompilerServices;

namespace Volund.Registry
{
    /// <summary>
    /// Factory for dependency declarations. Each call records the file and line it was made from, so every report
    /// can point at the declaration. Use only to initialise <c>static readonly</c> fields in a declaration class
    /// listed in <see cref="Catalog.DeclarationClasses"/>.
    /// </summary>
    internal static class Declare
    {
        internal static TypeDependency Type(string id, string why, string assembly, string type, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new TypeDependency(id, why, needs, Where(file, line), assembly, type);

        /// <summary>A method with an exact signature. Parameter strings take an optional <c>ref</c>/<c>out</c>/<c>in</c> prefix.</summary>
        internal static MethodDependency Method(string id, string why, string assembly, string type, string name,
            Scope scope, string returns, string[] parameters, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new MethodDependency(id, why, needs, Where(file, line), assembly, type, name, scope, returns, parameters);

        /// <summary>A field with an exact type.</summary>
        internal static FieldDependency Field(string id, string why, string assembly, string type, string name,
            Scope scope, string fieldType, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new FieldDependency(id, why, needs, Where(file, line), assembly, type, name, scope, fieldType);

        internal static FieldDependency Constant(string id, string why, string assembly, string type, string name,
            string fieldType, Need[] needs, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new FieldDependency(id, why, needs, Where(file, line), assembly, type, name, Scope.Static, fieldType)
                { FingerprintConstant = true };

        /// <summary>A property with an exact type; <paramref name="get"/>/<paramref name="set"/> say which accessors must exist.</summary>
        internal static PropertyDependency Property(string id, string why, string assembly, string type, string name,
            Scope scope, string propertyType, bool get, bool set, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new PropertyDependency(id, why, needs, Where(file, line), assembly, type, name, scope, propertyType, get, set);

        /// <summary>
        /// An animator parameter on the player's animator. <paramref name="landmarkType"/> names a game type whose
        /// code holds the parameter name as a string literal (checked offline); pass null if none does.
        /// </summary>
        internal static NamedKeyDependency AnimatorParameter(string id, string why, string name, AnimatorParameterType type,
            string landmarkAssembly, string landmarkType, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.AnimatorParameter, id, why, needs, Where(file, line), name, type,
                landmarkAssembly, landmarkType);

        /// <summary>
        /// An animator parameter the game writes on every Character but only creature controllers carry (see
        /// <see cref="NamedKeyDependency.CreatureOnly"/>): its absence on the local player's animator is normal.
        /// </summary>
        internal static NamedKeyDependency CreatureAnimatorParameter(string id, string why, string name, AnimatorParameterType type,
            string landmarkAssembly, string landmarkType, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.AnimatorParameter, id, why, needs, Where(file, line), name, type,
                landmarkAssembly, landmarkType, creatureOnly: true);

        /// <summary>A prefab registered with the game's scene, looked up by name once a world is loaded.</summary>
        internal static NamedKeyDependency Prefab(string id, string why, string name, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.Prefab, id, why, needs, Where(file, line), name, null, null, null);

        /// <summary>A weather environment known to the environment manager, looked up by name once a world is loaded.</summary>
        internal static NamedKeyDependency Environment(string id, string why, string name, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new NamedKeyDependency(DependencyKind.Environment, id, why, needs, Where(file, line), name, null, null, null);

        /// <summary>
        /// A behavioural assumption only an in-game scenario can verify. <paramref name="watch"/> lists the method
        /// entries whose body changes mean <paramref name="scenario"/> must be re-run.
        /// </summary>
        internal static AssumptionDependency Assumption(string id, string why, string statement, string scenario,
            Dependency[] watch, Need[] needs,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
            new AssumptionDependency(id, why, needs, Where(file, line), statement, scenario, watch);

        /// <summary>
        /// Marks a declaration whose game method Volund never calls or patches: a rule Volund mirrors, so a change to its
        /// body needs review. The reach check expects no code to reach it.
        /// </summary>
        internal static T WatchOnly<T>(this T entry) where T : Dependency
        {
            entry.IsWatchOnly = true;
            return entry;
        }

        /// <summary>Turns a compiler-supplied absolute path into a repository-relative one (from <c>src/</c> or <c>tests/</c>).</summary>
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

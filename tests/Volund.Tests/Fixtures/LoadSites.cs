// Compiled and inspected as IL. The tests never load this library or run its methods.
using System;
using System.Reflection;
using System.Runtime.Loader;
using HarmonyLib;

[BepInEx.BepInPlugin("example.guard", "Guard fixture", "1.0.0")]
public static class LoadSites
{
    public static object LoadName(string name) => Assembly.Load(name);
    public static object LoadIdentity(AssemblyName name) => Assembly.Load(name);
    public static object LoadBytes(byte[] bytes) => Assembly.Load(bytes);
    public static object LoadSymbols(byte[] bytes, byte[] symbols) => Assembly.Load(bytes, symbols);
    public static object LoadPath(string path) => Assembly.LoadFrom(path);
    public static object LoadPathWithHash(string path, byte[] hash) =>
        Assembly.LoadFrom(path, hash, System.Configuration.Assemblies.AssemblyHashAlgorithm.SHA256);
    public static object LoadFile(string path) => Assembly.LoadFile(path);
    public static object LoadUnsafe(string path) => Assembly.UnsafeLoadFrom(path);
    public static object LoadPartial(string name) => Assembly.LoadWithPartialName(name);
    public static object ReflectionLoad(string name) => Assembly.ReflectionOnlyLoad(name);
    public static object ReflectionBytes(byte[] bytes) => Assembly.ReflectionOnlyLoad(bytes);
    public static object ReflectionPath(string path) => Assembly.ReflectionOnlyLoadFrom(path);
    public static object LoadModule(Assembly a, string name, byte[] bytes) => a.LoadModule(name, bytes);
    public static object ModuleWithSymbols(Assembly a, string name, byte[] bytes, byte[] symbols) =>
        a.LoadModule(name, bytes, symbols);
    public static object DomainIdentity(AppDomain domain, AssemblyName name) => domain.Load(name);
    public static object DomainBytes(AppDomain domain, byte[] bytes) => domain.Load(bytes);
    public static object DomainSymbols(AppDomain domain, byte[] bytes, byte[] symbols) => domain.Load(bytes, symbols);
    public static object DomainLoad(AppDomain domain, string name) => domain.Load(name);
    public static object DomainCreate(AppDomain domain, string name) => domain.CreateInstance(name, "Fixture");
    public static object DomainExecute(AppDomain domain, string path) => domain.ExecuteAssembly(path);
    public static int DomainExecuteArgs(AppDomain domain, string path, string[] args) => domain.ExecuteAssembly(path, args);
    public static int DomainExecuteHash(AppDomain domain, string path, string[] args, byte[] hash) =>
        domain.ExecuteAssembly(path, args, hash, System.Configuration.Assemblies.AssemblyHashAlgorithm.SHA256);
    public static int DomainExecuteName(AppDomain domain, string name) => domain.ExecuteAssemblyByName(name);
    public static int DomainExecuteNameArgs(AppDomain domain, string name, string[] args) => domain.ExecuteAssemblyByName(name, args);
    public static int DomainExecuteIdentity(AppDomain domain, AssemblyName name, string[] args) => domain.ExecuteAssemblyByName(name, args);
    public static object ContextPath(AssemblyLoadContext context, string path) => context.LoadFromAssemblyPath(path);
    public static object ContextStream(AssemblyLoadContext context, System.IO.Stream stream) => context.LoadFromStream(stream);
    public static object ContextLoad(AssemblyLoadContext context, AssemblyName name) => context.LoadFromAssemblyName(name);
    public static object ActivateFrom(string path) => Activator.CreateInstanceFrom(path, "Fixture");
    public static object Activate(string name) => Activator.CreateInstance(name, "Fixture");

    public static Type Named(string s) => Type.GetType(s);
    public static Type NamedThrow(string s) => Type.GetType(s, false);
    public static Type NamedCase(string s) => Type.GetType(s, false, false);
    public static Type NamedResolvers(string s) => Type.GetType(s, null, null);
    public static Type NamedResolversThrow(string s) => Type.GetType(s, null, null, false);
    public static Type NamedResolversCase(string s) => Type.GetType(s, null, null, false, false);
    public static Type ReflectionNamed(string s) => Type.ReflectionOnlyGetType(s, false, false);
    public static Type HarmonyNamed(string s) => AccessTools.TypeByName(s);
    public static object HarmonyTraverse(string s) => Traverse.CreateWithType(s);
    public static object HarmonyMethod(string s) => AccessTools.Method(s);
    public static bool BepInExLoader(AssemblyName name, string path, out Assembly result) =>
        BepInEx.Utility.TryResolveDllAssembly(name, path, out result);
    public static bool BepInExMetadata(AssemblyName name, string path, Mono.Cecil.ReaderParameters parameters, out Mono.Cecil.AssemblyDefinition result) =>
        BepInEx.Utility.TryResolveDllAssembly(name, path, parameters, out result);
    public static object ReflectionInvoke(Type type, string method) =>
        type.InvokeMember(method, BindingFlags.InvokeMethod, null, null, null);
    public static object ConstructorInvoke(ConstructorInfo constructor) => constructor.Invoke(null);
    public static Delegate MethodDelegate(MethodInfo method, Type type) => method.CreateDelegate(type);
    public static object DynamicDelegate(Delegate method) => method.DynamicInvoke();
    public static object ReflectedLoad(string name) =>
        typeof(Assembly).GetMethod(nameof(Assembly.Load), new[] { typeof(string) }).Invoke(null, new object[] { name });
    public static Delegate NamedDelegate() =>
        Delegate.CreateDelegate(typeof(Func<string, Assembly>), typeof(Assembly), nameof(Assembly.Load));
    public static string SimpleQualifiedName() => "Fixture.Type, Fixture";
    public static object HarmonyCall(string name) => CodeInstruction.Call(name);
    public static object UnreviewedTypedCall(Type type, string name) => CodeInstruction.Call(type, name);
    public static object HarmonyFieldReference(string name) => AccessTools.FieldRefAccess<object, int>(name);
    public static object HarmonyStructReference(string name) => AccessTools.StructFieldRefAccess<int, int>(name);
    public static int HarmonyStaticReference(string name) => AccessTools.StaticFieldRefAccess<object, int>(name);
    public static object Create(Assembly a, string name) => a.CreateInstance(name);
    public static Assembly Satellite(Assembly a, System.Globalization.CultureInfo culture) => a.GetSatelliteAssembly(culture);
    public static Type ModuleType(Module module, string name) => module.GetType(name);
    public static Type[] ModuleTypes(Module module) => module.GetTypes();
    public static Type[] ModuleFind(Module module, TypeFilter filter) => module.FindTypes(filter, null);
    public static Type[] Exported(Assembly a) => a.GetExportedTypes();
    public static object Defined(Assembly a) => a.DefinedTypes;
    public static object ExportedProperty(Assembly a) => a.ExportedTypes;
    public static object HarmonyAllTypes() => AccessTools.AllTypes();
    public static object HarmonyAssemblyTypes(Assembly a) => AccessTools.GetTypesFromAssembly(a);
    [System.Runtime.InteropServices.DllImport("fixture-native")]
    public static extern int NativeFixture();
    public static string QualifiedVersion() => "Fixture.Type, Fixture, Version=1.0.0.0";
    public static string QualifiedCulture() => "Fixture.Type, Fixture, Culture=neutral";
    public static Type[] AllTypes(Assembly a) => a.GetTypes();

    // Both members are permitted only at specific callers in Volund.dll.
    public static Type OtherAssemblyLookup(Assembly a, string name) => a.GetType(name, false);
    public static Delegate OtherMethodBinding(Type type, MethodInfo method) => Delegate.CreateDelegate(type, null, method);
}

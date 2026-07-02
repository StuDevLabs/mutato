using System.Reflection;
var dir = Path.GetFullPath(args[0]);
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{ var p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(p) ? Assembly.LoadFrom(p) : null; };
var core = Assembly.LoadFrom(Path.Combine(dir, "TUnit.Core.dll"));
foreach (var tn in new[] { "TUnit.Core.ITestEntrySource", "TUnit.Core.TestEntrySource`1", "TUnit.Core.TestEntry`1", "TUnit.Core.TestEntryFilterData" })
{
    var t = core.GetType(tn)!;
    Console.WriteLine($"== {t.FullName}");
    foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        Console.WriteLine($"   prop {p.PropertyType.Name} {p.Name}");
    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName))
        Console.WriteLine($"   {m.ReturnType.Name} {m.Name}({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))})");
    foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        Console.WriteLine($"   field {f.FieldType.Name} {f.Name}");
}
// And the actual runtime shape of Sources.TestEntries
var testAsm = Assembly.LoadFrom(Path.Combine(dir, "SampleLib.Tests.dll"));
System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);
var entries = (System.Collections.IDictionary)core.GetType("TUnit.Core.Sources")!.GetField("TestEntries")!.GetValue(null)!;
foreach (System.Collections.DictionaryEntry kv in entries)
    Console.WriteLine($"key: {kv.Key} ({kv.Key!.GetType().Name})  value: {kv.Value!.GetType().Name}");

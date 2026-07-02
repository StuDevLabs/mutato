using System.Reflection;
using System.Runtime.CompilerServices;
var dir = Path.GetFullPath(args[0]);
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{ var p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(p) ? Assembly.LoadFrom(p) : null; };
var testAsm = Assembly.LoadFrom(Path.Combine(dir, "SampleLib.Tests.dll"));
RuntimeHelpers.RunModuleConstructor(testAsm.ManifestModule.ModuleHandle);
var core = Assembly.Load(new AssemblyName("TUnit.Core"));
var entries = (System.Collections.IDictionary)core.GetType("TUnit.Core.Sources")!.GetField("TestEntries")!.GetValue(null)!;
var iface = core.GetType("TUnit.Core.ITestEntrySource")!;
foreach (System.Collections.DictionaryEntry kv in entries)
{
    var src = kv.Value!;
    var metas = (System.Collections.IEnumerable)iface.GetMethod("Materialize")!.Invoke(src, [0, "s"])!;
    foreach (var meta in metas)
    {
        var t = meta.GetType();
        Console.WriteLine($"meta type: {t.FullName}");
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            object? v = null; try { v = p.GetValue(meta); } catch { v = "(threw)"; }
            if (p.PropertyType.Name.StartsWith("Func") || p.PropertyType.Name.Contains("Delegate"))
                Console.WriteLine($"   {p.PropertyType.Name} {p.Name} = {(v is null ? "NULL" : "set")} {(p.DeclaringType != t ? $"(from {p.DeclaringType!.Name})" : "")}");
        }
        // Also declared-only methods on the concrete type
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName))
            Console.WriteLine($"   method {m.ReturnType.Name} {m.Name}({string.Join(",", m.GetParameters().Select(x => x.ParameterType.Name))})");
        return;
    }
}

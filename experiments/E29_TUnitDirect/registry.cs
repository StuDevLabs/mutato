// Where does SourceRegistrar store test entries? Dump candidate static stores.
using System.Reflection;
var dir = Path.GetFullPath(args[0]);
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{ var p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(p) ? Assembly.LoadFrom(p) : null; };
var core = Assembly.LoadFrom(Path.Combine(dir, "TUnit.Core.dll"));
foreach (var t in core.GetTypes().Where(t => t.FullName!.Contains("Source") || t.FullName.Contains("Registrar")))
{
    var fields = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    var props = t.GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    if (fields.Length == 0 && props.Length == 0) continue;
    Console.WriteLine($"== {t.FullName}");
    foreach (var f in fields) Console.WriteLine($"   {(f.IsPublic ? "public" : "internal")} static field {f.FieldType.Name} {f.Name}");
    foreach (var p in props) Console.WriteLine($"   {(p.GetMethod?.IsPublic == true ? "public" : "internal")} static prop {p.PropertyType.Name} {p.Name}");
}

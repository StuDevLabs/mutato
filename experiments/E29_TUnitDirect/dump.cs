// Dump TUnit.Engine / TUnit.Core type surfaces (public AND internal) to find the
// direct discovery/execution seams for a no-MTP warm host.
//   dotnet run experiments/E29_TUnitDirect/dump.cs -- <testDir> [nameFilter]
using System.Reflection;

var dir = Path.GetFullPath(args[0]);
var filter = args.Length > 1 ? args[1] : null;

AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};

foreach (var asmName in new[] { "TUnit.Engine", "TUnit.Core" })
{
    var asm = Assembly.LoadFrom(Path.Combine(dir, asmName + ".dll"));
    Console.WriteLine($"===== {asmName} =====");
    foreach (var t in asm.GetTypes()
                 .Where(t => !t.Name.StartsWith('<') && (t.IsClass || t.IsInterface))
                 .OrderBy(t => t.FullName))
    {
        if (filter is not null && !t.FullName!.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
        // Only surface types that smell like discovery/execution machinery.
        if (filter is null && !(t.FullName!.Contains("Discover") || t.FullName.Contains("Execut")
            || t.FullName.Contains("Runner") || t.FullName.Contains("Registrar")
            || t.FullName.Contains("Builder") || t.FullName.Contains("Framework")
            || t.FullName.Contains("Session") || t.FullName.Contains("Source"))) continue;
        Console.WriteLine($"{(t.IsPublic ? "public" : "internal")} {(t.IsInterface ? "interface" : "class")} {t.FullName}");
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Where(m => !m.IsSpecialName && m.DeclaringType == t))
        {
            var ps = string.Join(", ", m.GetParameters().Select(p => $"{Short(p.ParameterType)} {p.Name}"));
            Console.WriteLine($"    {(m.IsPublic ? "public" : "internal")}{(m.IsStatic ? " static" : "")} {Short(m.ReturnType)} {m.Name}({ps})");
        }
    }
}

static string Short(Type t)
{
    if (!t.IsGenericType) return t.Name;
    return t.Name.Split('`')[0] + "<" + string.Join(",", t.GetGenericArguments().Select(Short)) + ">";
}

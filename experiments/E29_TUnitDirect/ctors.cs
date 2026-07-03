// Print constructor signatures + properties for the types on the direct-host path.
//   dotnet run experiments/E29_TUnitDirect/ctors.cs -- <testDir>
using System.Reflection;

var dir = Path.GetFullPath(args[0]);
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
var engine = Assembly.LoadFrom(Path.Combine(dir, "TUnit.Engine.dll"));
var core = Assembly.LoadFrom(Path.Combine(dir, "TUnit.Core.dll"));

foreach (var name in new[]
{
    "TUnit.Engine.Framework.TUnitServiceProvider",
    "TUnit.Engine.Framework.TUnitTestFramework",
    "TUnit.Engine.Building.TestBuilderPipeline",
    "TUnit.Engine.Services.TestExecution.TestCoordinator",
    "TUnit.Engine.TestSessionCoordinator",
    "TUnit.Engine.TestExecutor",
    "TUnit.Engine.Services.TestDiscoveryService",
})
{
    var t = engine.GetType(name) ?? core.GetType(name);
    if (t is null) { Console.WriteLine($"{name}  -- NOT FOUND"); continue; }
    Console.WriteLine($"== {t.FullName}");
    foreach (var c in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        Console.WriteLine($"   .ctor({string.Join(", ", c.GetParameters().Select(p => $"{Short(p.ParameterType)} {p.Name}"))})");
}

// AbstractExecutableTest: full member surface (props + methods).
var aet = core.GetType("TUnit.Core.AbstractExecutableTest")!;
Console.WriteLine($"== {aet.FullName} (members)");
foreach (var p in aet.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
    Console.WriteLine($"   prop {Short(p.PropertyType)} {p.Name} {{ {(p.CanRead ? "get; " : "")}{(p.CanWrite ? "set; " : "")}}}");

static string Short(Type t)
{
    if (!t.IsGenericType) return t.Name;
    return t.Name.Split('`')[0] + "<" + string.Join(",", t.GetGenericArguments().Select(Short)) + ">";
}
// (appended) MTP ExecuteRequestContext + TestMetadata surfaces
var mtp = Assembly.Load(new AssemblyName("Microsoft.Testing.Platform"));
var erc = mtp.GetType("Microsoft.Testing.Platform.Extensions.TestFramework.ExecuteRequestContext")!;
Console.WriteLine($"== {erc.FullName}");
foreach (var c in erc.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
    Console.WriteLine($"   .ctor({string.Join(", ", c.GetParameters().Select(p => $"{Short(p.ParameterType)} {p.Name}"))})");
var tm = core.GetType("TUnit.Core.TestMetadata")!;
Console.WriteLine($"== {tm.FullName}");
foreach (var p in tm.GetProperties(BindingFlags.Public | BindingFlags.Instance))
    Console.WriteLine($"   prop {Short(p.PropertyType)} {p.Name}");

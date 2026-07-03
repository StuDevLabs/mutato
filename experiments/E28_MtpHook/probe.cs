// E28 spike: does the MTP "TestingPlatformBuilderHook" registration convention hold
// for xUnit v3 (Polly.Core.Tests) the way it does for TUnit (E16)?
// Usage: dotnet run probe.cs -- <path-to-test-dll>
using System.Reflection;

var testDll = args.Length > 0 ? args[0] : throw new ArgumentException("pass test dll path");
var dir = Path.GetDirectoryName(Path.GetFullPath(testDll))!;

AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var name = new AssemblyName(e.Name).Name!;
    var candidate = Path.Combine(dir, name + ".dll");
    return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
};

var testAsm = Assembly.LoadFrom(testDll);
Console.WriteLine($"Loaded: {testAsm.FullName}");

// 1) Look in the test assembly itself + every referenced assembly resolvable from the dir.
var assemblies = new List<Assembly> { testAsm };
foreach (var re in testAsm.GetReferencedAssemblies())
{
    try
    {
        var p = Path.Combine(dir, re.Name + ".dll");
        if (File.Exists(p)) assemblies.Add(Assembly.LoadFrom(p));
    }
    catch { }
}

Console.WriteLine($"Probing {assemblies.Count} assemblies for '*TestingPlatformBuilderHook' / SelfRegisteredExtensions...\n");
foreach (var asm in assemblies)
{
    Type[] types;
    try { types = asm.GetTypes(); }
    catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t is not null).ToArray()!; }
    catch { continue; }

    foreach (var t in types)
    {
        if (t.Name.Contains("TestingPlatformBuilderHook") || t.Name.Contains("SelfRegisteredExtensions"))
        {
            Console.WriteLine($"  [{asm.GetName().Name}] {t.FullName}  (public={t.IsPublic || t.IsNestedPublic})");
            foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                Console.WriteLine($"      static {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))})");
        }
    }
}

// 2) Also check for an MTP entry point the generator emits (Program/entry hook).
Console.WriteLine("\nEntry point of test assembly: " + (testAsm.EntryPoint is { } ep ? $"{ep.DeclaringType?.FullName}.{ep.Name}" : "(none)"));

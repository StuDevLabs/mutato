// Dump the IL call graph of the generated MTP entry point + SelfRegisteredExtensions
// in a test assembly, to see how the framework (xUnit v3) registers with the builder.
// Usage: dotnet run dump.cs -- <path-to-test-dll>
#:package Mono.Cecil@0.11.6
using Mono.Cecil;

var testDll = args[0];
using var mod = ModuleDefinition.ReadModule(testDll);

void DumpMethod(MethodDefinition m, string indent = "  ")
{
    Console.WriteLine($"{indent}{m.DeclaringType.FullName}.{m.Name}:");
    if (!m.HasBody) { Console.WriteLine($"{indent}  (no body)"); return; }
    foreach (var ins in m.Body.Instructions)
        if (ins.Operand is MethodReference mr)
            Console.WriteLine($"{indent}  call {mr.DeclaringType.FullName}.{mr.Name}");
}

foreach (var t in mod.Types.SelectMany(t => new[] { t }.Concat(t.NestedTypes)))
{
    if (t.Name is "SelfRegisteredExtensions" || t.Name.Contains("EntryPoint"))
    {
        foreach (var m in t.Methods.Where(m => m.IsStatic))
            DumpMethod(m);
        Console.WriteLine();
    }
}

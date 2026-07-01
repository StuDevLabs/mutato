// Inspect the full TestPlatformTestFramework surface (all members incl. non-public)
// + its ctor and any "entry assembly"-ish dependency, to find how the test assembly
// is chosen and whether we can point it at an arbitrary one.
#:package Mono.Cecil@0.11.6
using Mono.Cecil;

var dll = args[0];
using var mod = ModuleDefinition.ReadModule(dll);
var t = mod.GetType("Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework");

Console.WriteLine("=== methods ===");
foreach (var m in t.Methods)
    Console.WriteLine($"  {(m.IsPublic ? "public " : m.IsAssembly ? "internal " : "private ")}{(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(", ", m.Parameters.Select(p => p.ParameterType.Name + " " + p.Name))})");

Console.WriteLine("\n=== fields ===");
foreach (var f in t.Fields)
    Console.WriteLine($"  {f.FieldType.FullName} {f.Name}");

// Where does RunAsync get the assembly? dump its IL calls
Console.WriteLine("\n=== RunAsync IL calls ===");
foreach (var m in t.Methods.Where(m => m.Name == "RunAsync" && m.HasBody))
    foreach (var ins in m.Body.Instructions)
        if (ins.Operand is MethodReference mr) Console.WriteLine($"  call {mr.DeclaringType.FullName}.{mr.Name}");

// also any async state machine MoveNext for RunAsync
foreach (var nested in t.NestedTypes.Where(n => n.Name.Contains("RunAsync")))
{
    Console.WriteLine($"\n=== {nested.Name}.MoveNext IL calls ===");
    foreach (var m in nested.Methods.Where(m => m.Name == "MoveNext" && m.HasBody))
        foreach (var ins in m.Body.Instructions)
            if (ins.Operand is MethodReference mr) Console.WriteLine($"  call {mr.DeclaringType.FullName}.{mr.Name}");
}

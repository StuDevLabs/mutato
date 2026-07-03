// Dump the RunAsync display-class lambdas to find where the test assembly comes from.
#:package Mono.Cecil@0.11.6
using Mono.Cecil;

using var mod = ModuleDefinition.ReadModule(args[0]);
var t = mod.GetType("Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework");
foreach (var nested in t.NestedTypes)
    foreach (var m in nested.Methods.Where(m => m.HasBody && m.Name.Contains("b__")))
    {
        Console.WriteLine($"--- {nested.Name}.{m.Name}");
        foreach (var ins in m.Body.Instructions)
            Console.WriteLine($"    {ins.OpCode} {ins.Operand}");
    }

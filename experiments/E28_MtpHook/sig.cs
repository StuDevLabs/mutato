// Inspect Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework public surface
// and the entry-point predicate, to design the MTP host invocation.
#:package Mono.Cecil@0.11.6
using Mono.Cecil;

var dir = args[0];

using (var mod = ModuleDefinition.ReadModule(Path.Combine(dir, "xunit.v3.mtp-v2.dll")))
{
    var t = mod.GetType("Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework");
    Console.WriteLine($"type: {t.FullName}  public={t.IsPublic}");
    foreach (var m in t.Methods.Where(m => m.IsPublic))
        Console.WriteLine($"  {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(", ", m.Parameters.Select(p => p.ParameterType.FullName + " " + p.Name))})");
}

// The entry point's arg predicate (<Main>b__0_0) — what decides MTP mode vs ConsoleRunner?
using (var mod = ModuleDefinition.ReadModule(Path.Combine(dir, "Polly.Core.Tests.dll")))
{
    var ep = mod.Types.SelectMany(t => new[] { t }.Concat(t.NestedTypes))
        .First(t => t.Name.Contains("EntryPoint"));
    foreach (var nested in ep.NestedTypes)
        foreach (var m in nested.Methods.Where(m => m.HasBody))
        {
            Console.WriteLine($"\n{nested.Name}.{m.Name}:");
            foreach (var ins in m.Body.Instructions)
                Console.WriteLine($"  {ins.OpCode} {ins.Operand}");
        }
}

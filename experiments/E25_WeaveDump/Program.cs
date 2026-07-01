using Mono.Cecil;
using Mono.Cecil.Cil;
using Mutator;

// Dump a method's IL before and after weaving, to see what breaks verification.
var dll = args[0];
var methodSubstr = args[1];

void Dump(string label, MethodDefinition m)
{
    Console.WriteLine($"\n===== {label}: {m.FullName} =====");
    foreach (var i in m.Body.Instructions)
        Console.WriteLine($"  IL_{i.Offset:X4}: {i.OpCode}{(i.Operand is null ? "" : " " + Fmt(i.Operand))}");
    foreach (var h in m.Body.ExceptionHandlers)
        Console.WriteLine($"  .handler {h.HandlerType} try[{h.TryStart?.Offset:X4}..{h.TryEnd?.Offset:X4}) handler[{h.HandlerStart?.Offset:X4}..{h.HandlerEnd?.Offset:X4})");
}
static string Fmt(object o) => o switch
{
    Instruction ins => $"IL_{ins.Offset:X4}",
    _ => o.ToString() ?? ""
};

// original
using (var m0 = ModuleDefinition.ReadModule(dll, new ReaderParameters { InMemory = true }))
{
    var mm = m0.GetTypes().SelectMany(t => t.Methods).First(x => x.FullName.Contains(methodSubstr) && x.HasBody);
    Dump("ORIGINAL", mm);
}

// woven
using (var m1 = ModuleDefinition.ReadModule(dll, new ReaderParameters { InMemory = true }))
{
    var scanned = MutationScanner.Scan(m1);
    SchemataWriter.Weave(m1, scanned);
    var mm = m1.GetTypes().SelectMany(t => t.Methods).First(x => x.FullName.Contains(methodSubstr) && x.HasBody);
    Console.WriteLine($"\n(mutants in this method: {scanned.Count(s => s.Method.FullName.Contains(methodSubstr))})");
    Dump("WOVEN", mm);
}

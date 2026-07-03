using Mono.Cecil;
using Mono.Cecil.Cil;
using Mutator;

// E22 — does Cecil WriteSymbols produce a CORRECT pdb through the weave?
//
// CecilInstrumenter used to DELETE the pdb after weaving, on the theory the
// rewritten IL no longer matches it. We've now flipped it to WriteSymbols=true.
// The hazard: Cecil sequence points are keyed by IL offset, and the weave shifts
// every offset — so a naive write could misalign "line N" onto our injected IL.
//
// This test instruments E15_Target with the PRODUCTION engine and checks that,
// in the WRITTEN pdb, every source line still sits on the SAME opcode it sat on
// before weaving. If the pdb were misaligned, "line 43" (the `div`) would land on
// an injected ldc.i4/call instead — and this test would fail.

var baseDir = AppContext.BaseDirectory;
string Dll(string n) => Path.Combine(baseDir, n);
var input = Dll("E15_Target.dll");
var output = Dll("E15_Target.SymInstrumented.dll");

Console.WriteLine("=== E22: Cecil WriteSymbols correctness through the weave ===\n");

// Ground truth: (line -> opcode) for each non-hidden sequence point, per method,
// read from the ORIGINAL assembly before any weaving.
var before = LineOpcodes(input);

// Instrument with the real engine (which now writes symbols).
var catalog = CecilInstrumenter.Instrument(input, output);
var pdb = Path.ChangeExtension(output, ".pdb");
Console.WriteLine($"Instrumented {catalog.Count} mutants. Woven pdb exists: {File.Exists(pdb)}\n");

if (!File.Exists(pdb))
{
    Console.WriteLine("FAIL: no pdb written.");
    return 1;
}

// Same map, read back from the WOVEN assembly's own written pdb.
var after = LineOpcodes(output);

int checkedLines = 0, aligned = 0;
var failures = new List<string>();
foreach (var (method, origLines) in before)
{
    if (!after.TryGetValue(method, out var wovenLines)) continue;
    foreach (var (line, origOp) in origLines)
    {
        checkedLines++;
        // A source line still maps into the woven method, and to the SAME opcode.
        if (wovenLines.TryGetValue(line, out var wovenOp) && wovenOp == origOp)
            aligned++;
        else
            failures.Add($"    {method} line {line}: was '{origOp}', woven pdb says " +
                         $"'{(wovenLines.TryGetValue(line, out var w) ? w : "<line missing>")}'");
    }
}

Console.WriteLine($"Sequence-point alignment: {aligned}/{checkedLines} lines land on their original opcode.");
foreach (var f in failures) Console.WriteLine(f);

// Spotlight the exception-region method, which is the trickiest weave.
Console.WriteLine("\nSafeDivide sequence points in the WOVEN pdb:");
foreach (var (line, op) in after["SafeDivide"].OrderBy(kv => kv.Key))
    Console.WriteLine($"    line {line,-3} -> {op}");

Console.WriteLine();
if (aligned == checkedLines)
{
    Console.WriteLine("PASS: the woven pdb is correctly aligned. WriteSymbols is a real win.");
    return 0;
}
Console.WriteLine("FAIL: the woven pdb is misaligned — sequence points need remapping across the weave.");
return 2;

// Build method -> (line -> first-seen opcode mnemonic) from a dll's own pdb.
static Dictionary<string, Dictionary<int, string>> LineOpcodes(string dll)
{
    var result = new Dictionary<string, Dictionary<int, string>>();
    using var module = ModuleDefinition.ReadModule(dll,
        new ReaderParameters { InMemory = true, ReadSymbols = true });

    foreach (var type in module.GetTypes())
        foreach (var m in type.Methods)
        {
            if (!m.HasBody) continue;
            var di = m.DebugInformation;
            if (di is null || !di.HasSequencePoints) continue;
            var map = new Dictionary<int, string>();
            foreach (var ins in m.Body.Instructions)
            {
                var sp = di.GetSequencePoint(ins);
                if (sp is null || sp.IsHidden) continue;
                // First instruction seen for a given start line wins (the point anchor).
                map.TryAdd(sp.StartLine, ins.OpCode.Name);
            }
            if (map.Count > 0) result[m.Name] = map;
        }
    return result;
}

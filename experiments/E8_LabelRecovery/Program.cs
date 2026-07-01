using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

// ============================================================================
// E8 — The pragmatic fix: keep the fast IL-driven scan, but ENRICH each IL
// mutation with source context (PDB span + the source text + a small bit of
// lowering-pattern recognition). This recovers most of what "IL alone loses":
//   * correct source LOCATION (line:col)
//   * correct source OPERATOR for the label (not the lowered opcode)
//   * REAL vs SYNTHETIC constant classification (drop compiler artifacts)
// Compound expressions where the span holds >1 operator are flagged as the
// genuine residue that wants Roslyn structural alignment.
// ============================================================================

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var dllPath = Path.Combine(root, "sample", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll");

var srcCache = new Dictionary<string, string[]>();
string[] Lines(string f) => srcCache.TryGetValue(f, out var l) ? l
    : (srcCache[f] = File.Exists(f) ? File.ReadAllLines(f) : Array.Empty<string>());

string SpanText(SequencePoint sp)
{
    if (sp.IsHidden) return "";
    var lines = Lines(sp.Document.Url);
    if (lines.Length == 0 || sp.StartLine > lines.Length) return "";
    if (sp.StartLine != sp.EndLine) return lines[sp.StartLine - 1];
    var line = lines[sp.StartLine - 1];
    int s = Math.Clamp(sp.StartColumn - 1, 0, line.Length), e = Math.Clamp(sp.EndColumn - 1, 0, line.Length);
    return line[s..e];
}

var relOps = new Regex(@"(>=|<=|==|!=|>|<)");

using var asm = AssemblyDefinition.ReadAssembly(dllPath, new ReaderParameters { ReadSymbols = true });

int fixedLabels = 0, droppedSynthetic = 0, compoundResidue = 0, total = 0;

foreach (var type in asm.MainModule.Types.Where(t => t.Namespace == "SampleLib"))
foreach (var m in type.Methods.Where(m => m.HasBody))
{
    var di = m.DebugInformation;
    var instrs = m.Body.Instructions;
    SequencePoint? lastSp = null;
    Console.WriteLine($"=== {type.Name}.{m.Name} ===");
    for (int idx = 0; idx < instrs.Count; idx++)
    {
        var ins = instrs[idx];
        var sp = di.GetSequencePoint(ins);
        if (sp is { IsHidden: false }) lastSp = sp;
        var owner = (sp is { IsHidden: false }) ? sp : lastSp;
        if (owner is null) continue;
        var span = SpanText(owner).Trim();
        var loc = $"{owner.StartLine}:{owner.StartColumn}";

        var code = ins.OpCode.Code;

        // --- comparison / branch: recover the real source operator -----------
        bool isCmp = code is Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un or Code.Ceq
            or Code.Blt or Code.Blt_S or Code.Ble or Code.Ble_S or Code.Bgt or Code.Bgt_S
            or Code.Bge or Code.Bge_S or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S;
        if (isCmp)
        {
            total++;
            var ops = relOps.Matches(span).Select(x => x.Value).Distinct().ToList();
            string ilLabel = ins.OpCode.Name;
            if (ops.Count == 1)
            {
                // Single operator in the span -> unambiguous recovery.
                Console.WriteLine($"  IL_{ins.Offset:X4} {ilLabel,-7} [{loc,6}]  source op = '{ops[0]}'   (IL-only would mislabel as raw '{ilLabel}')");
                fixedLabels++;
            }
            else
            {
                Console.WriteLine($"  IL_{ins.Offset:X4} {ilLabel,-7} [{loc,6}]  COMPOUND span '{span}' has ops [{string.Join(" ", ops)}] -> needs Roslyn alignment");
                compoundResidue++;
            }
            continue;
        }

        // --- integer literal: real (in source) vs synthetic (compiler) -------
        if (TryI4(ins, out int v))
        {
            total++;
            // Does the literal's textual value actually appear in the source span?
            bool real = Regex.IsMatch(span, $@"(?<![\w.]){Regex.Escape(v.ToString())}(?![\w])");
            if (real)
                Console.WriteLine($"  IL_{ins.Offset:X4} ldc({v},-7) [{loc,6}]  REAL literal in '{span}'  -> mutate");
            else
            {
                Console.WriteLine($"  IL_{ins.Offset:X4} ldc({v}) [{loc,6}]  SYNTHETIC (no '{v}' in '{span}')  -> drop");
                droppedSynthetic++;
            }
        }
    }
    Console.WriteLine();
}

Console.WriteLine("=== summary ===");
Console.WriteLine($"  comparison/branch + literal candidates examined: {total}");
Console.WriteLine($"  operator labels recovered from source (single-op spans): {fixedLabels}");
Console.WriteLine($"  synthetic constants dropped (principled, not heuristic): {droppedSynthetic}");
Console.WriteLine($"  compound-expression residue (wants Roslyn alignment): {compoundResidue}");

static bool TryI4(Instruction i, out int v)
{
    switch (i.OpCode.Code)
    {
        case Code.Ldc_I4_M1: v = -1; return true;
        case Code.Ldc_I4_0: v = 0; return true;
        case Code.Ldc_I4_1: v = 1; return true;
        case Code.Ldc_I4_2: v = 2; return true;
        case Code.Ldc_I4_3: v = 3; return true;
        case Code.Ldc_I4_4: v = 4; return true;
        case Code.Ldc_I4_5: v = 5; return true;
        case Code.Ldc_I4_6: v = 6; return true;
        case Code.Ldc_I4_7: v = 7; return true;
        case Code.Ldc_I4_8: v = 8; return true;
        case Code.Ldc_I4_S: v = (sbyte)i.Operand; return true;
        case Code.Ldc_I4: v = (int)i.Operand; return true;
        default: v = 0; return false;
    }
}

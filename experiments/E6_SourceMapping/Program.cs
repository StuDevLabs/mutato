using Mono.Cecil;
using Mono.Cecil.Cil;

// ============================================================================
// E6 — What does IL "lose" vs source? Map every IL mutation candidate back to
// its real source location + text via the PDB (Mono.Cecil sequence points),
// and expose the three concrete precision issues:
//   (A) lowering ambiguity  — IL opcode != source operator (e.g. >= shows as blt)
//   (B) synthesized constants — IL constants with no counterpart in the source
//   (C) source mapping        — recoverable: IL offset -> file:line:col
// ============================================================================

var asmPath = Path.GetFullPath(Path.Combine(
    AppContext.BaseDirectory, "..", "..", "..", "..", "..",
    "sample", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll"));
Console.WriteLine($"Analyzing: {asmPath}\n");

var rp = new ReaderParameters { ReadSymbols = true };
using var asm = AssemblyDefinition.ReadAssembly(asmPath, rp);

// Cache source files referenced by the PDB.
var sourceCache = new Dictionary<string, string[]>();
string[] Lines(string file)
{
    if (!sourceCache.TryGetValue(file, out var l))
        sourceCache[file] = l = File.Exists(file) ? File.ReadAllLines(file) : Array.Empty<string>();
    return l;
}

// Extract the source text covered by a sequence point span.
string SourceText(SequencePoint sp)
{
    if (sp.IsHidden) return "<hidden>";
    var lines = Lines(sp.Document.Url);
    if (lines.Length == 0 || sp.StartLine > lines.Length) return "<no source>";
    if (sp.StartLine == sp.EndLine)
    {
        var line = lines[sp.StartLine - 1];
        int s = Math.Clamp(sp.StartColumn - 1, 0, line.Length);
        int e = Math.Clamp(sp.EndColumn - 1, 0, line.Length);
        return line[s..e];
    }
    return lines[sp.StartLine - 1].Trim() + " …";
}

// Opcodes our IL scanner treats as mutation candidates.
bool IsMutationCandidate(Instruction i)
{
    var c = i.OpCode.Code;
    return c is Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Rem
        or Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un or Code.Ceq
        or Code.And or Code.Or
        or Code.Blt or Code.Blt_S or Code.Ble or Code.Ble_S
        or Code.Bgt or Code.Bgt_S or Code.Bge or Code.Bge_S
        or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S
        or Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S
        || IsI4Load(i);
}
bool IsI4Load(Instruction i) => i.OpCode.Code is
    Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_M1 or Code.Ldc_I4_0 or Code.Ldc_I4_1
    or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or Code.Ldc_I4_5
    or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8;

foreach (var type in asm.MainModule.Types.Where(t => t.Namespace == "SampleLib"))
{
    foreach (var m in type.Methods.Where(m => m.HasBody))
    {
        var di = m.DebugInformation;
        Console.WriteLine($"=== {type.Name}.{m.Name} ===");
        Instruction? lastReal = null;
        foreach (var i in m.Body.Instructions)
        {
            // Sequence point for THIS instruction, else inherit the last real one.
            var sp = di.GetSequencePoint(i);
            if (sp is { IsHidden: false }) lastReal = i;
            var owner = sp ?? (lastReal is null ? null : di.GetSequencePoint(lastReal));

            if (!IsMutationCandidate(i)) continue;

            string src = owner is null ? "<none>" : SourceText(owner);
            string loc = owner is null || owner.IsHidden ? "      "
                : $"{owner.StartLine}:{owner.StartColumn}";
            Console.WriteLine($"  IL_{i.Offset:X4} {i.OpCode.Name,-9} src[{loc,7}] = \"{src}\"");
        }
        Console.WriteLine();
    }
}

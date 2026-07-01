using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

// ============================================================================
// E9 — Characterize the mutation job on REAL code (Polly.Core), with the same
// operator set the engine uses, plus the Level-1 source enrichment from E8.
// Reports scale, operator distribution, the impact of skipping compiler-
// generated code, and the synthetic-constant / operator-method-call findings.
// ============================================================================

var dll = args.Length > 0 ? args[0]
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
        ".external", "Polly", "artifacts", "bin", "Polly.Core", "release_net8.0", "Polly.Core.dll"));
Console.WriteLine($"Scanning: {dll}\n");

var srcCache = new Dictionary<string, string[]>();
string[] Lines(string f) => srcCache.TryGetValue(f, out var l) ? l
    : (srcCache[f] = File.Exists(f) ? File.ReadAllLines(f) : Array.Empty<string>());
string Span(SequencePoint? sp)
{
    if (sp is null || sp.IsHidden) return "";
    var ls = Lines(sp.Document.Url);
    if (ls.Length == 0 || sp.StartLine > ls.Length) return "";
    if (sp.StartLine != sp.EndLine) return ls[sp.StartLine - 1];
    var line = ls[sp.StartLine - 1];
    int s = Math.Clamp(sp.StartColumn - 1, 0, line.Length), e = Math.Clamp(sp.EndColumn - 1, 0, line.Length);
    return line[s..e];
}

var rp = new ReaderParameters { ReadSymbols = true };
using var asm = AssemblyDefinition.ReadAssembly(dll, rp);

int types = 0, methods = 0, genMethods = 0;
var cat = new Dictionary<string, int>();
int literalsRaw = 0, literalsSynthetic = 0;
int arithOpcode = 0, arithCall = 0;   // op-method calls we'd currently miss
int withSeqPoint = 0, noSeqPoint = 0;
var perTypeArith = new Dictionary<string, int>();

bool IsCompilerGenerated(IMemberDefinition m) =>
    m.CustomAttributes.Any(a => a.AttributeType.Name == "CompilerGeneratedAttribute")
    || m.Name.Contains('<') || (m.DeclaringType?.Name.Contains('<') ?? false);

bool IsCmp(Code c) => c is Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un or Code.Ceq;
bool IsBranch(Code c) => c is Code.Blt or Code.Blt_S or Code.Ble or Code.Ble_S or Code.Bgt or Code.Bgt_S
    or Code.Bge or Code.Bge_S or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S
    or Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S;
bool IsArith(Code c) => c is Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Rem
    or Code.Add_Ovf or Code.Sub_Ovf or Code.Mul_Ovf;
bool IsLogical(Code c) => c is Code.And or Code.Or;
bool IsI4(Instruction i, out int v)
{
    switch (i.OpCode.Code)
    {
        case Code.Ldc_I4_M1: v = -1; return true;
        case Code.Ldc_I4_0: v = 0; return true; case Code.Ldc_I4_1: v = 1; return true;
        case Code.Ldc_I4_2: v = 2; return true; case Code.Ldc_I4_3: v = 3; return true;
        case Code.Ldc_I4_4: v = 4; return true; case Code.Ldc_I4_5: v = 5; return true;
        case Code.Ldc_I4_6: v = 6; return true; case Code.Ldc_I4_7: v = 7; return true;
        case Code.Ldc_I4_8: v = 8; return true;
        case Code.Ldc_I4_S: v = (sbyte)i.Operand; return true;
        case Code.Ldc_I4: v = (int)i.Operand; return true;
        default: v = 0; return false;
    }
}

foreach (var type in asm.MainModule.GetTypes())
{
    if (type.Namespace?.StartsWith("Polly") != true && !(type.Namespace ?? "").StartsWith("Polly")) { }
    types++;
    foreach (var m in type.Methods.Where(m => m.HasBody))
    {
        methods++;
        bool gen = IsCompilerGenerated(m) || IsCompilerGenerated(type);
        if (gen) { genMethods++; continue; }   // skip compiler-generated (async/iterator/lambda)

        var di = m.DebugInformation;
        SequencePoint? last = null;
        foreach (var ins in m.Body.Instructions)
        {
            var sp = di.GetSequencePoint(ins);
            if (sp is { IsHidden: false }) last = sp;
            var owner = (sp is { IsHidden: false }) ? sp : last;

            var c = ins.OpCode.Code;
            if (IsArith(c)) { cat["Arithmetic"] = cat.GetValueOrDefault("Arithmetic") + 1; arithOpcode++; perTypeArith[type.FullName] = perTypeArith.GetValueOrDefault(type.FullName) + 1; }
            else if (IsCmp(c)) cat["Comparison"] = cat.GetValueOrDefault("Comparison") + 1;
            else if (IsBranch(c)) cat["Branch"] = cat.GetValueOrDefault("Branch") + 1;
            else if (IsLogical(c)) cat["Logical"] = cat.GetValueOrDefault("Logical") + 1;
            else if (c == Code.Call && ins.Operand is MethodReference mr &&
                     (mr.Name is "op_Addition" or "op_Subtraction" or "op_Multiply" or "op_Division" || mr.Name == "Concat"))
                arithCall++;
            else if (IsI4(ins, out int v))
            {
                // Level-1 synthetic filter: is the literal actually in the source span?
                var span = Span(owner).Trim();
                bool real = span.Length > 0 && Regex.IsMatch(span, $@"(?<![\w.]){Regex.Escape(v.ToString())}(?![\w])");
                if (span.Length == 0) { /* no source -> unknown */ real = true; }
                if (real) { cat["Literal"] = cat.GetValueOrDefault("Literal") + 1; literalsRaw++; }
                else literalsSynthetic++;
                continue;
            }
            else continue;

            if (owner is { IsHidden: false }) withSeqPoint++; else noSeqPoint++;
        }
    }
}

int totalMutants = cat.Values.Sum();
Console.WriteLine("=== scale ===");
Console.WriteLine($"  types: {types}   methods with bodies: {methods}   (compiler-generated skipped: {genMethods})");
Console.WriteLine($"  total mutation points (engine operator set): {totalMutants}");
Console.WriteLine();
Console.WriteLine("=== by operator category ===");
foreach (var kv in cat.OrderByDescending(k => k.Value)) Console.WriteLine($"  {kv.Value,5}  {kv.Key}");
Console.WriteLine();
Console.WriteLine("=== Level-1 source enrichment impact ===");
Console.WriteLine($"  integer literals kept (real, in source):     {literalsRaw}");
Console.WriteLine($"  integer literals dropped (synthetic/lowered): {literalsSynthetic}  " +
    $"({(literalsRaw + literalsSynthetic == 0 ? 0 : 100.0 * literalsSynthetic / (literalsRaw + literalsSynthetic)):F0}% of int literals were noise)");
Console.WriteLine($"  comparison/branch points mapped to a source line: {withSeqPoint} (no seq point: {noSeqPoint})");
Console.WriteLine();
Console.WriteLine("=== operator-method calls the OPCODE scan would MISS (need call-target mutation) ===");
Console.WriteLine($"  +,-,*,/ / Concat as op_* calls: {arithCall}  (IL is more explicit here than source)");
Console.WriteLine();
Console.WriteLine("=== top types by arithmetic mutation density ===");
foreach (var kv in perTypeArith.OrderByDescending(k => k.Value).Take(12))
    Console.WriteLine($"  {kv.Value,4}  {kv.Key}");

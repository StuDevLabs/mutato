using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mono.Cecil;
using Mono.Cecil.Cil;

// ============================================================================
// E7 — The hybrid solution: select mutations at SOURCE level (Roslyn), then
// map each to its IL site via the PDB so it can be applied at runtime by the
// existing Harmony schemata engine.
//
//   Part 1: Roslyn enumerates clean, source-accurate mutations (correct
//           operator identity, no compiler-lowering noise).
//   Part 2: Cecil+PDB maps source line -> IL instructions.
//   Part 3: Join -> a manifest row {source description + IL (opcode,occurrence)}
//           that drives the runtime engine. Clean 1:1 maps vs compound lines
//           that need finer correlation are flagged.
// ============================================================================

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var srcPath = Path.Combine(root, "sample", "SampleLib", "Maths.cs");
var dllPath = Path.Combine(root, "sample", "SampleLib", "bin", "Release", "net10.0", "SampleLib.dll");

// ---------------------------------------------------------------------------
// Part 1 — Roslyn source-level mutation selection
// ---------------------------------------------------------------------------
var text = File.ReadAllText(srcPath);
var tree = CSharpSyntaxTree.ParseText(text);
var rootNode = tree.GetRoot();

var srcMutants = new List<SrcMutant>();
void Add(SyntaxToken tok, string cat, string repl, string ilCat)
{
    var ls = tok.GetLocation().GetLineSpan().StartLinePosition;
    srcMutants.Add(new SrcMutant(ls.Line + 1, ls.Character + 1, cat, tok.Text, repl, ilCat));
}

foreach (var node in rootNode.DescendantNodes())
{
    switch (node)
    {
        case BinaryExpressionSyntax b:
            var t = b.OperatorToken.Text;
            switch (t)
            {
                case "+": Add(b.OperatorToken, "Arithmetic", "-", "arith"); break;
                case "-": Add(b.OperatorToken, "Arithmetic", "+", "arith"); break;
                case "*": Add(b.OperatorToken, "Arithmetic", "/", "arith"); break;
                case "/": Add(b.OperatorToken, "Arithmetic", "*", "arith"); break;
                case "%": Add(b.OperatorToken, "Arithmetic", "*", "arith"); break;
                case ">": Add(b.OperatorToken, "Relational", ">=", "cmp"); Add(b.OperatorToken, "Relational", "<", "cmp"); break;
                case ">=": Add(b.OperatorToken, "Relational", ">", "cmp"); Add(b.OperatorToken, "Relational", "<", "cmp"); break;
                case "<": Add(b.OperatorToken, "Relational", "<=", "cmp"); Add(b.OperatorToken, "Relational", ">", "cmp"); break;
                case "<=": Add(b.OperatorToken, "Relational", "<", "cmp"); Add(b.OperatorToken, "Relational", ">", "cmp"); break;
                case "==": Add(b.OperatorToken, "Equality", "!=", "cmp"); break;
                case "!=": Add(b.OperatorToken, "Equality", "==", "cmp"); break;
                case "&&": Add(b.OperatorToken, "Logical", "||", "cmp"); break;
                case "||": Add(b.OperatorToken, "Logical", "&&", "cmp"); break;
            }
            break;

        case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NumericLiteralExpression):
            Add(lit.Token, "Literal", "(boundary)", "ldc"); break;

        case LiteralExpressionSyntax s when s.IsKind(SyntaxKind.StringLiteralExpression):
            Add(s.Token, "String", "\"\"", "ldstr"); break;
    }
}

Console.WriteLine($"=== Part 1: Roslyn selected {srcMutants.Count} source-level mutations (clean operators) ===");
foreach (var sm in srcMutants.OrderBy(m => m.Line).ThenBy(m => m.Col))
    Console.WriteLine($"  L{sm.Line,2}:{sm.Col,-2} {sm.Category,-10} '{sm.Original}' -> '{sm.Replacement}'");

// ---------------------------------------------------------------------------
// Part 2 — Cecil+PDB: map source line -> IL instructions (opcode + occurrence)
// ---------------------------------------------------------------------------
var ilByLine = new Dictionary<int, List<IlSite>>();
using (var asm = AssemblyDefinition.ReadAssembly(dllPath, new ReaderParameters { ReadSymbols = true }))
{
    foreach (var type in asm.MainModule.Types.Where(t => t.Namespace == "SampleLib"))
    foreach (var m in type.Methods.Where(m => m.HasBody))
    {
        var di = m.DebugInformation;
        var occ = new Dictionary<string, int>();
        SequencePoint? lastSp = null;
        foreach (var ins in m.Body.Instructions)
        {
            var sp = di.GetSequencePoint(ins);
            if (sp is { IsHidden: false }) lastSp = sp;
            int n = occ.TryGetValue(ins.OpCode.Name, out var c) ? c : 0;
            occ[ins.OpCode.Name] = n + 1;

            var owner = (sp is { IsHidden: false } ? sp : lastSp);
            if (owner is null) continue;
            var site = new IlSite(m.Name, ins.OpCode.Name, ins.OpCode.Code, n, ins.Offset);
            if (!ilByLine.TryGetValue(owner.StartLine, out var list))
                ilByLine[owner.StartLine] = list = new();
            list.Add(site);
        }
    }
}

// ---------------------------------------------------------------------------
// Part 3 — Join: source mutation -> IL site(s). The runtime engine consumes
// (method, opcode, occurrence). Flag clean 1:1 vs compound (needs correlation).
// ---------------------------------------------------------------------------
static bool Matches(string ilCat, Code code) => ilCat switch
{
    "arith" => code is Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Rem,
    "cmp" => code is Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un or Code.Ceq
        or Code.Blt or Code.Blt_S or Code.Ble or Code.Ble_S or Code.Bgt or Code.Bgt_S
        or Code.Bge or Code.Bge_S or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S
        or Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S,
    "ldc" => code is Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_0 or Code.Ldc_I4_1
        or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or Code.Ldc_I4_5
        or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8 or Code.Ldc_I4_M1,
    "ldstr" => code is Code.Ldstr,
    _ => false,
};

Console.WriteLine("\n=== Part 3: hybrid manifest (source mutation -> IL site) ===");
int clean = 0, compound = 0, unmapped = 0;
foreach (var sm in srcMutants.OrderBy(m => m.Line).ThenBy(m => m.Col))
{
    var sites = (ilByLine.TryGetValue(sm.Line, out var l) ? l : new())
        .Where(s => Matches(sm.ilCat, s.Code)).ToList();
    string verdict;
    if (sites.Count == 0) { verdict = "UNMAPPED (lowered/removed)"; unmapped++; }
    else if (sites.Count == 1) { verdict = $"OK  -> {sites[0].Method}: {sites[0].Op}#{sites[0].Occurrence} (IL_{sites[0].Offset:X4})"; clean++; }
    else { verdict = $"COMPOUND -> {sites.Count} candidates: {string.Join(", ", sites.Select(s => $"{s.Op}#{s.Occurrence}"))}"; compound++; }
    Console.WriteLine($"  L{sm.Line,2} {sm.Category,-10} '{sm.Original}'->'{sm.Replacement}'  {verdict}");
}

Console.WriteLine($"\n  mapping: {clean} clean 1:1, {compound} compound (need intra-expression correlation), {unmapped} unmapped");
Console.WriteLine($"  source-selected total: {srcMutants.Count}  (vs IL-only scanner: 68, Stryker: 32)");

record SrcMutant(int Line, int Col, string Category, string Original, string Replacement, string ilCat);
record IlSite(string Method, string Op, Code Code, int Occurrence, int Offset);

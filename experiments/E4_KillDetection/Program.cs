using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using E4;
using HarmonyLib;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.Messages;
using SampleLib;

// ============================================================================
// E4 — End-to-end kill detection.
//
//   1. Build a catalog of mutants (hand-coded here; auto-discovered in E5).
//   2. Harmony-patch each target method ONCE with the schemata transpiler.
//   3. Baseline run (ActiveId=0) -> all tests must pass, and we learn which
//      mutants are covered by the suite at all.
//   4. For each mutant: set ActiveId, run the suite in-process, classify
//      Killed / Survived / NoCoverage.
//   5. Report the mutation score.
//
// All progress goes to stderr/file because MTP owns stdout during RunAsync.
// ============================================================================

var log = new StreamWriter("/tmp/e4_report.txt") { AutoFlush = true };
void Say(string s) { Console.Error.WriteLine(s); log.WriteLine(s); }

MethodBase M(string name) =>
    typeof(Maths).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;

// Helpers to build mutated instruction sequences.
static IEnumerable<CodeInstruction> Op(OpCode op) => new[] { new CodeInstruction(op) };
static IEnumerable<CodeInstruction> GreaterOrEqualZero(CodeInstruction _) =>
    new[] { new CodeInstruction(OpCodes.Clt), new CodeInstruction(OpCodes.Ldc_I4_0), new CodeInstruction(OpCodes.Ceq) };
static IEnumerable<CodeInstruction> Branch(OpCode op, CodeInstruction original) =>
    new[] { new CodeInstruction(op, original.operand) };

// ---- Mutant catalog (ids are stable identities) --------------------------
var catalog = new List<Mutant>
{
    new() { Id = 1, Method = M("Compute"),    MatchOp = OpCodes.Add, Occurrence = 0, Mutated = _ => Op(OpCodes.Sub),  Description = "Compute: a + b  ->  a - b" },
    new() { Id = 2, Method = M("Compute"),    MatchOp = OpCodes.Mul, Occurrence = 0, Mutated = _ => Op(OpCodes.Div),  Description = "Compute: sum * 2  ->  sum / 2" },
    new() { Id = 3, Method = M("IsPositive"), MatchOp = OpCodes.Cgt, Occurrence = 0, Mutated = GreaterOrEqualZero,     Description = "IsPositive: x > 0  ->  x >= 0  (boundary)" },
    new() { Id = 4, Method = M("IsPositive"), MatchOp = OpCodes.Cgt, Occurrence = 0, Mutated = _ => Op(OpCodes.Clt),   Description = "IsPositive: x > 0  ->  x < 0" },
    new() { Id = 5, Method = M("SumTo"),      MatchOp = OpCodes.Add, Occurrence = 0, Mutated = _ => Op(OpCodes.Sub),  Description = "SumTo: total + i  ->  total - i" },
    new() { Id = 6, Method = M("SumTo"),      MatchOp = OpCodes.Cgt, Occurrence = 0, Mutated = _ => Op(OpCodes.Clt),   Description = "SumTo: loop bound i<=n  ->  i>=n" },
    new() { Id = 7, Method = M("Classify"),   MatchOp = OpCodes.Clt, Occurrence = 0, Mutated = _ => Op(OpCodes.Cgt),   Description = "Classify: score >= 50  ->  score <= 50" },
    new() { Id = 8, Method = M("InRange"),    MatchOp = OpCodes.Blt_S, Occurrence = 0, Mutated = o => Branch(OpCodes.Ble_S, o), Description = "InRange: x >= lo  ->  x > lo  (boundary)" },
    new() { Id = 9, Method = M("Discount"),   MatchOp = OpCodes.Cgt, Occurrence = 0, Mutated = _ => Op(OpCodes.Clt),   Description = "Discount: qty > 10  ->  qty < 10  (UNTESTED)" },
};
MutantRegistry.Load(catalog);

// ---- Patch every target method once with the schemata transpiler ----------
var harmony = new Harmony("e4.mutation");
var transpiler = new HarmonyMethod(typeof(SchemataTranspiler), nameof(SchemataTranspiler.Transpiler));
var swPatch = Stopwatch.StartNew();
foreach (var method in MutantRegistry.Methods)
    harmony.Patch(method, transpiler: transpiler);
swPatch.Stop();
Say($"Patched {MutantRegistry.Methods.Count()} methods carrying {catalog.Count} mutants in {swPatch.Elapsed.TotalMilliseconds:F0} ms");

// ---- A reusable in-process test run ---------------------------------------
async Task<(int passed, int failed, int[] hits)> RunSuite()
{
    MutantContext.ResetCoverage();
    var collector = new Collector();
    var args = new[] { "--no-progress", "--no-banner" };
    ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(args);
    TUnit.Engine.Framework.TestingPlatformBuilderHook.AddExtensions(builder, args);
    builder.TestHost.AddDataConsumer(_ => collector);
    using ITestApplication app = await builder.BuildAsync();
    await app.RunAsync();
    return (collector.Passed, collector.Failed, MutantContext.HitSnapshot());
}

// ---- Baseline: original behaviour must be green ---------------------------
MutantContext.ActiveId = 0;
var swBase = Stopwatch.StartNew();
var baseline = await RunSuite();
swBase.Stop();
Say($"\nBaseline (ActiveId=0): passed={baseline.passed} failed={baseline.failed} " +
    $"({swBase.Elapsed.TotalMilliseconds:F0} ms)  covered mutant ids: [{string.Join(",", baseline.hits.OrderBy(x => x))}]");
if (baseline.failed != 0)
    Say("  !! WARNING: patched assembly is not green at ActiveId=0 — schemata bug.");

var coveredIds = baseline.hits.ToHashSet();

// ---- Per-mutant runs ------------------------------------------------------
Say($"\nRunning {catalog.Count} mutants:");
var swAll = Stopwatch.StartNew();
foreach (var m in catalog)
{
    if (!coveredIds.Contains(m.Id))
    {
        m.Status = MutantStatus.NoCoverage;
        Say($"  [{m.Id}] NO COVERAGE  {m.Description}");
        continue;
    }

    MutantContext.ActiveId = m.Id;
    var sw = Stopwatch.StartNew();
    var r = await RunSuite();
    sw.Stop();
    m.Status = r.failed > 0 ? MutantStatus.Killed : MutantStatus.Survived;
    var tag = m.Status == MutantStatus.Killed ? "KILLED  " : "SURVIVED";
    Say($"  [{m.Id}] {tag} (failed {r.failed}/{r.passed + r.failed}, {sw.Elapsed.TotalMilliseconds:F0} ms)  {m.Description}");
}
swAll.Stop();
MutantContext.ActiveId = 0;

// ---- Score ----------------------------------------------------------------
int killed = catalog.Count(m => m.Status == MutantStatus.Killed);
int survived = catalog.Count(m => m.Status == MutantStatus.Survived);
int noCov = catalog.Count(m => m.Status == MutantStatus.NoCoverage);
int covered = killed + survived;
int total = killed + survived + noCov;
double scoreCovered = covered == 0 ? 0 : 100.0 * killed / covered;
double scoreTotal = total == 0 ? 0 : 100.0 * killed / total;
Say($"\n=== Mutation report ===");
Say($"  killed={killed}  survived={survived}  no-coverage={noCov}");
Say($"  mutation score (covered code)  = {scoreCovered:F1}%   killed / (killed+survived)");
Say($"  mutation score (total)         = {scoreTotal:F1}%   killed / (killed+survived+no-coverage)");
Say($"  total mutant test time: {swAll.Elapsed.TotalMilliseconds:F0} ms for {covered} executed mutants " +
    $"(~{(covered == 0 ? 0 : swAll.Elapsed.TotalMilliseconds / covered):F0} ms/mutant)");
Say("=== E4 done ===");


// In-memory result collector.
internal sealed class Collector : IDataConsumer
{
    public int Passed, Failed;
    public string Uid => nameof(Collector);
    public string Version => "1.0.0";
    public string DisplayName => "collector";
    public string Description => "";
    public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    public Type[] DataTypesConsumed => new[] { typeof(TestNodeUpdateMessage) };
    public Task ConsumeAsync(IDataProducer p, IData value, CancellationToken ct)
    {
        var s = ((TestNodeUpdateMessage)value).TestNode.Properties.SingleOrDefault<TestNodeStateProperty>();
        if (s is PassedTestNodeStateProperty) Passed++;
        else if (s is FailedTestNodeStateProperty or ErrorTestNodeStateProperty or TimeoutTestNodeStateProperty) Failed++;
        return Task.CompletedTask;
    }
}

using System.Diagnostics;
using Mono.Cecil;
using Mutator;

// ============================================================================
// E17 — the NEW Cecil engine vs REAL Polly.Core + its REAL xUnit v3 tests,
// scoped to Polly.Retry.RetryHelper. This is E10 (the Harmony Polly run) redone
// on the static-rewrite engine.
//
// Polly's tests are now xUnit v3, which SELF-HOSTS (the test assembly is its own
// process). We can't set state inside it before it runs, so we select the active
// mutant with the MUTANT_ACTIVE_ID env var, which MutantContext's static ctor
// reads. That also gives us process isolation for free: each mutant is one test
// process; crash / non-zero exit / timeout => mutant KILLED, carry on.
//
//   Orchestrator: instrument Polly.Core.dll ON DISK once (CecilInstrumenter),
//                 drop Mutator.Runtime.dll beside it, then for each mutant launch
//                 the test exe with MUTANT_ACTIVE_ID set and read its exit code.
// No Harmony, no in-process test runner.
// ============================================================================

var testDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "..", ".external", "Polly",
    "artifacts", "bin", "Polly.Core.Tests", "debug_net8.0"));
var pollyCorePath = Path.Combine(testDir, "Polly.Core.dll");
var pristinePath = Path.Combine(testDir, "Polly.Core.orig.dll");
var testDll = Path.Combine(testDir, "Polly.Core.Tests.dll");
const string TestClass = "Polly.Core.Tests.Retry.RetryHelperTests";

void Say(string s) => Console.WriteLine(s);

// ---- Instrument Polly.Core.dll on disk (scoped to RetryHelper) -------------
var catalog = InstrumentPollyCore();
File.Copy(Path.Combine(AppContext.BaseDirectory, "Mutator.Runtime.dll"),
    Path.Combine(testDir, "Mutator.Runtime.dll"), overwrite: true);
// xUnit v3's host resolves assemblies from deps.json, so register the runtime there
// (the same trick real instrumentation tools use to inject a dependency).
PatchDepsJson(Path.Combine(testDir, "Polly.Core.Tests.deps.json"));
int resolved = catalog.Count(m => m.Source is not null);
Say($"=== E17: Polly.Retry.RetryHelper on the Cecil engine — {catalog.Count} mutants " +
    $"({resolved} mapped to source), self-hosted xUnit v3, process-isolated ===");

// Launch the test process with a given active mutant; return (crashed, failed, ms).
(bool crashed, bool failed, long ms) RunTests(int activeId, int timeoutMs = 90000)
{
    var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.ArgumentList.Add("exec"); psi.ArgumentList.Add(testDll);
    psi.ArgumentList.Add("-class"); psi.ArgumentList.Add(TestClass);
    psi.Environment["MUTANT_ACTIVE_ID"] = activeId.ToString();
    psi.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1";
    var sw = Stopwatch.StartNew();
    using var p = Process.Start(psi)!;
    p.StandardOutput.ReadToEnd();
    p.StandardError.ReadToEnd();
    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (true, true, sw.ElapsedMilliseconds); }
    sw.Stop();
    // xUnit v3 exit code: 0 = all passed; non-zero = failures/errors => killed.
    return (false, p.ExitCode != 0, sw.ElapsedMilliseconds);
}

// ---- Baseline (id=0) must be GREEN: proves the rewrite is behaviour-preserving.
var swAll = Stopwatch.StartNew();
var bl = RunTests(0);
Say($"Baseline (id=0): {(bl.crashed ? "CRASHED" : bl.failed ? "FAILED" : "passed")}  ({bl.ms} ms)");
if (bl.crashed || bl.failed) { Say("  ! baseline not green — aborting."); return; }
Say("  baseline GREEN — instrumented Polly.Core behaves as original with no active mutant.");

// ---- Per-mutant (process-isolated) ----------------------------------------
int killed = 0, survived = 0, crashedKilled = 0;
foreach (var m in catalog)
{
    var r = RunTests(m.Id);
    string status;
    if (r.crashed) { m.Status = MutantStatus.Killed; killed++; crashedKilled++; status = "KILLED*  (crash/timeout)"; }
    else if (r.failed) { m.Status = MutantStatus.Killed; killed++; status = "KILLED"; }
    else { m.Status = MutantStatus.Survived; survived++; status = "SURVIVED"; }
    m.TestMillis = r.ms;
    Say($"  [{m.Id,2}] {status,-26} {m.Location,-30} {m.Operator}: {m.Symbol}");
}
swAll.Stop();

var survivors = catalog.Where(m => m.Status == MutantStatus.Survived).ToList();
if (survivors.Count > 0)
{
    Say($"\n=== {survivors.Count} SURVIVING mutants (as code — the test gaps) ===");
    Say(MutantPresenter.RenderReport(survivors));
}

var htmlPath = "/tmp/polly-cecil-mutation-report.html";
File.WriteAllText(htmlPath, MutantPresenter.RenderHtml(catalog, "Polly.Core RetryHelper — Cecil engine"));

int denom = killed + survived;
Say("\n=== report ===");
Say($"  mutants    : {catalog.Count}");
Say($"  killed     : {killed}   (of which {crashedKilled} via process crash/timeout isolation)");
Say($"  survived   : {survived}");
Say($"  mutation score = {(denom == 0 ? 0 : 100.0 * killed / denom):F1}%");
Say($"  wall time  : {swAll.Elapsed.TotalSeconds:F1}s for {catalog.Count} isolated test processes");
Say($"  HTML report: {htmlPath}");
return;

// ---------------------------------------------------------------------------
IReadOnlyList<Mutant> InstrumentPollyCore()
{
    var dllPdb = Path.ChangeExtension(pollyCorePath, ".pdb");
    var pristinePdb = Path.ChangeExtension(pristinePath, ".pdb");

    bool alreadyWoven;
    using (var probe = ModuleDefinition.ReadModule(pollyCorePath, new ReaderParameters { InMemory = true }))
        alreadyWoven = probe.AssemblyReferences.Any(a => a.Name == "Mutator.Runtime");

    if (!alreadyWoven)
    {
        File.Copy(pollyCorePath, pristinePath, overwrite: true);
        if (File.Exists(dllPdb)) File.Copy(dllPdb, pristinePdb, overwrite: true);
    }

    return CecilInstrumenter.Instrument(pristinePath, pollyCorePath,
        new InstrumentOptions { TypeFilter = td => td.FullName == "Polly.Retry.RetryHelper" });
}

// Register Mutator.Runtime in the test app's deps.json so the framework-dependent
// host adds it to the trusted-platform set (present-in-dir alone isn't enough for
// an assembly the deps.json doesn't declare). Idempotent.
static void PatchDepsJson(string depsPath)
{
    var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(depsPath))!.AsObject();
    var lib = new System.Text.Json.Nodes.JsonObject
    {
        ["runtime"] = new System.Text.Json.Nodes.JsonObject { ["Mutator.Runtime.dll"] = new System.Text.Json.Nodes.JsonObject() },
    };
    foreach (var target in root["targets"]!.AsObject())
    {
        var tobj = target.Value!.AsObject();
        tobj["Mutator.Runtime/1.0.0"] = lib.DeepClone();
        foreach (var entry in tobj)
            if (entry.Key.StartsWith("Polly.Core.Tests/"))
            {
                var e = entry.Value!.AsObject();
                var deps = e["dependencies"]?.AsObject() ?? (System.Text.Json.Nodes.JsonObject)(e["dependencies"] = new System.Text.Json.Nodes.JsonObject());
                deps["Mutator.Runtime"] = "1.0.0";
            }
    }
    root["libraries"]!.AsObject()["Mutator.Runtime/1.0.0"] = new System.Text.Json.Nodes.JsonObject
    {
        ["type"] = "reference", ["serviceable"] = false, ["sha512"] = "",
    };
    File.WriteAllText(depsPath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
}

using System.Diagnostics;
using Mono.Cecil;
using Mutator;

// ============================================================================
// E18 — profile the mutation-INJECTION pipeline (one-time cost per run), broken
// into phases: read -> scan -> source-resolve -> weave -> write. This is NOT the
// per-mutant test-execution cost; it's the up-front instrumentation. Runs on
// SampleLib (tiny) and real Polly.Core (scoped + full) to show scaling.
//
// Each phase call mirrors CecilInstrumenter exactly.
// ============================================================================

var polly = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "..", ".external", "Polly",
    "artifacts", "bin", "Polly.Core.Tests", "debug_net8.0", "Polly.Core.dll"));
var sampleLib = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "..", "sample", "SampleLib", "bin", "Debug", "net10.0", "SampleLib.dll"));

const int Warmup = 5, Iters = 25;
Console.WriteLine($"(warmup {Warmup}, measured {Iters} iterations; showing MIN [stable] and avg per iteration)");

Func<TypeDefinition, bool> retryHelper = td => td.FullName == "Polly.Retry.RetryHelper";
Profile("SampleLib (all types)", sampleLib, null, true);
Profile("Polly.Core -> RetryHelper only", polly, retryHelper, true);
Profile("Polly.Core -> RetryHelper (NO symbols)", polly, retryHelper, false);
Profile("Polly.Core (ALL types)", polly, null, true);
Profile("Polly.Core (ALL types, NO symbols)", polly, null, false);

static void Profile(string label, string dll, Func<TypeDefinition, bool>? filter, bool useSymbols)
{
    if (!File.Exists(dll)) { Console.WriteLine($"\n### {label}: MISSING {dll}\n"); return; }
    bool hasPdb = useSymbols && File.Exists(Path.ChangeExtension(dll, ".pdb"));
    var outFile = Path.Combine(Path.GetTempPath(), "e18_" + Path.GetFileName(dll));

    var phases = new[] { "read (parse dll+pdb)", "scan (find mutants)", "source-resolve", "weave (splice IL)", "write (serialize)" };
    var sum = new double[5];
    var min = new double[5]; Array.Fill(min, double.MaxValue);
    int mutants = 0;
    long outSize = 0;

    for (int it = 0; it < Warmup + Iters; it++)
    {
        bool measure = it >= Warmup;
        var t = new double[5];
        var sw = Stopwatch.StartNew();

        var module = ModuleDefinition.ReadModule(dll, new ReaderParameters { InMemory = true, ReadSymbols = hasPdb });
        t[0] = sw.Elapsed.TotalMilliseconds; sw.Restart();

        var scanned = MutationScanner.Scan(module, filter);
        t[1] = sw.Elapsed.TotalMilliseconds; sw.Restart();

        var lineCache = new Dictionary<string, string[]>();
        if (hasPdb)
            foreach (var m in scanned)
                _ = SourceMapper.Resolve(m.Method, m.Target, lineCache);
        t[2] = sw.Elapsed.TotalMilliseconds; sw.Restart();

        SchemataWriter.Weave(module, scanned);
        t[3] = sw.Elapsed.TotalMilliseconds; sw.Restart();

        module.Write(outFile);
        t[4] = sw.Elapsed.TotalMilliseconds;

        module.Dispose();

        if (measure)
        {
            for (int p = 0; p < 5; p++) { sum[p] += t[p]; if (t[p] < min[p]) min[p] = t[p]; }
            mutants = scanned.Count;
            outSize = new FileInfo(outFile).Length;
        }
    }

    double totMin = min.Sum(), totAvg = sum.Sum() / Iters;
    Console.WriteLine($"\n### {label}");
    Console.WriteLine($"    input {new FileInfo(dll).Length / 1024.0:F0} KB -> output {outSize / 1024.0:F0} KB, " +
                      $"{mutants} mutants, {(hasPdb ? "PDB" : "no PDB")}");
    Console.WriteLine($"    {"phase",-22} {"min",8} {"avg",9}   %(of min)");
    for (int p = 0; p < 5; p++)
        Console.WriteLine($"    {phases[p],-22} {min[p],8:F2} {sum[p] / Iters,8:F2}ms  {min[p] / totMin * 100,5:F1}%");
    Console.WriteLine($"    {"TOTAL",-22} {totMin,8:F2} {totAvg,8:F2}ms" +
        (mutants > 0 ? $"   ({totMin / mutants * 1000:F0} µs/mutant, {mutants / totMin * 1000:F0} mutants/sec)" : ""));
}

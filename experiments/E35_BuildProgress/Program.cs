using System.Diagnostics;
using XenoAtom.MsBuildPipeLogger;

// E35: can XenoAtom.MsBuildPipeLogger give mutato live build-phase feedback (#158)?
//
// Two questions, in order of how much they can kill the idea:
//   1. What does attaching a central logger COST? A `/logger:` on a multi-node build is a
//      central logger, and MSBuild wraps it in a central FORWARDING logger that marshals
//      every event from every node back to node 0. Build time is a headline number in the
//      run summary, so a progress bar that makes builds slower is a bad trade.
//   2. What actually arrives? Which events, how many, and do they carry enough to say
//      something better than "building …" — at the verbosity mutato already uses.
//
//   bench <proj> [--reps N] [--tf X] [--v L]   alternate off/on builds, report the delta
//   watch <proj> [--tf X] [--v L]              one instrumented build, live progress + histogram
//   denom <proj> [--tf X]                      score candidate progress-bar denominators
//
// --v sets MSBuild's -verbosity. It matters more than it looks: `/logger:` loggers have no
// per-logger verbosity switch, so they inherit the global one, and MSBuild suppresses events
// at source based on the LOWEST verbosity any registered logger asked for. Turning the console
// down (which mutato can do for free — it discards that output) therefore also turns the pipe
// down. The question this mode answers is whether the events worth drawing survive the cut.

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: E35 (bench|watch|denom) <project> [--reps N] [--tf X]");
    return 1;
}

var mode = args[0];
var proj = Path.GetFullPath(args[1]);
var reps = ArgValue("--reps") is { } r ? int.Parse(r) : 3;
var tf = ArgValue("--tf");
var verbosity = ArgValue("--v");
// Extra MSBuild args, space-separated — for bisecting which of mutato's build flags
// (CscToolPath/UseSharedCompilation/-flp/…) interacts badly with an attached logger.
var extra = ArgValue("--extra")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
// Only the denom mode collects a full timeline; every other mode leaves this null and pays nothing.
Trace? trace = mode == "denom" ? new Trace() : null;

switch (mode)
{
    case "bench": Bench(); return 0;
    case "watch": Watch(); return 0;
    case "denom": Denom(); return 0;
    default: Console.Error.WriteLine($"unknown mode '{mode}'"); return 1;
}

string? ArgValue(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

// Alternate OFF/ON rather than running all-off then all-on: a warming disk cache or a
// background process otherwise lands entirely on one arm and reads as logger overhead.
void Bench()
{
    Console.WriteLine($"E35 bench: {Path.GetFileName(proj)}  ({reps} reps, alternating)");
    Console.WriteLine();

    var off = new List<double>();
    var on = new List<double>();
    var events = 0;

    for (var i = 0; i < reps; i++)
    {
        var (tOff, _) = RunBuild(withLogger: false);
        off.Add(tOff);
        var (tOn, stats) = RunBuild(withLogger: true);
        on.Add(tOn);
        events = stats?.Total ?? 0;
        Console.WriteLine($"  rep {i + 1}: off {tOff,6:F1}s   on {tOn,6:F1}s   ({events} events)");
    }

    Console.WriteLine();
    Console.WriteLine($"  off  min {off.Min():F1}s  median {Median(off):F1}s");
    Console.WriteLine($"  on   min {on.Min():F1}s  median {Median(on):F1}s");
    // Min-vs-min is the honest comparison for "what does this cost": the fastest run of each
    // arm is the one least polluted by unrelated machine noise.
    var delta = on.Min() - off.Min();
    Console.WriteLine($"  delta (min): {delta:+0.0;-0.0;0.0}s  ({delta / off.Min() * 100:+0.0;-0.0;0.0}%)  over {events} events");
}

void Watch()
{
    Console.WriteLine($"E35 watch: {Path.GetFileName(proj)}");
    var (elapsed, stats) = RunBuild(withLogger: true, live: true);
    Console.WriteLine();
    Console.WriteLine($"  built in {elapsed:F1}s");
    Console.WriteLine();
    Console.WriteLine("  event histogram:");
    foreach (var (name, count) in stats!.ByType.OrderByDescending(kv => kv.Value))
    {
        Console.WriteLine($"    {count,8}  {name}");
    }

    Console.WriteLine($"    {stats.Total,8}  TOTAL");
    Console.WriteLine();
    Console.WriteLine($"  projects seen: {stats.Projects.Count}");
    foreach (var p in stats.Projects.Take(40))
    {
        Console.WriteLine($"    {p}");
    }

    if (stats.Projects.Count > 40)
    {
        Console.WriteLine($"    … +{stats.Projects.Count - 40} more");
    }

    Console.WriteLine();
    Console.WriteLine($"  compile units (project × tfm): {stats.Units.Count}");
    foreach (var u in stats.Units.Order())
    {
        Console.WriteLine($"    {u}");
    }

    Console.WriteLine();
    Console.WriteLine("  passes (ProjectStarted.TargetNames):");
    foreach (var t in stats.PassTargets.Order())
    {
        Console.WriteLine($"    {t}");
    }

    Console.WriteLine();
    Console.WriteLine($"  CoreCompile targets: {stats.CoreCompiles}");
    Console.WriteLine($"  errors: {stats.Errors.Count}");
    foreach (var e in stats.Errors.Take(10))
    {
        Console.WriteLine($"    {e}");
    }
}

// Is there an honest denominator for a build-progress BAR? #158 concluded no, on the strength of
// ONE candidate — started (file, tfm) units, which mixes in restore-pass instances and TFMs that
// never compile. This mode scores the other candidates against the only thing that matters: how
// many CoreCompiles actually ran, and how early the would-be denominator stops moving. Restore
// FILES wins (exact, and settled within the first ~15% of the build), which is what the shipped
// bar uses.
void Denom()
{
    Console.WriteLine($"E35 denom: {Path.GetFileName(proj)}{(tf is null ? "" : $" -f {tf}")}");
    var (elapsed, _) = RunBuild(withLogger: true);
    var t = trace!;
    Console.WriteLine($"  built in {elapsed:F1}s");
    Console.WriteLine();

    // The truth the bar has to reach: one CoreCompile per (file, tfm) that really compiled.
    Console.WriteLine($"  ACTUAL compiles: {t.Compiles.Count} units over {t.CompileFiles.Count} files");
    Console.WriteLine();
    Console.WriteLine("  candidate denominators (final value / when it was first correct):");
    Report("restore files", t.RestoreFiles, t.CompileFiles.Count);
    Report("restore units (file×tfm)", t.RestoreUnits, t.Compiles.Count);
    Report("build-pass files", t.BuildFiles, t.CompileFiles.Count);
    Report("build-pass units (file×tfm)", t.BuildUnits, t.Compiles.Count);
    Console.WriteLine();

    // A bar is only worth drawing if it moves smoothly. Replay each compile against the
    // denominator AS IT STOOD at that moment — a denominator still growing mid-build makes the
    // bar jump backwards, which is worse than no bar.
    Console.WriteLine("  bar replay (compile n -> % against each candidate, live values):");
    Console.WriteLine($"    {"at",6}  {"compile",-34} {"restoreF",8} {"buildF",8} {"buildU",8}");
    foreach (var c in t.Compiles)
    {
        Console.WriteLine($"    {c.At,5:F1}s  {c.Label,-34} " +
            $"{Pct(c.DoneFiles, c.RestoreFilesThen),8} {Pct(c.DoneFiles, c.BuildFilesThen),8} {Pct(c.DoneUnits, c.BuildUnitsThen),8}");
    }

    static string Pct(int done, int total) => total > 0 ? $"{done}/{total}" : "-";

    void Report(string name, List<(double At, string Key)> seen, int target)
    {
        // When did this candidate last GROW? Everything after that point is a stable denominator,
        // which is the property that decides whether a bar built on it can jump backwards.
        var keys = new HashSet<string>();
        var settled = 0.0;
        foreach (var (at, key) in seen)
        {
            if (keys.Add(key))
            {
                settled = at;
            }
        }

        var distinct = keys.Count;
        var verdict = distinct == target ? "EXACT" : distinct > target ? $"over by {distinct - target}" : $"UNDER by {target - distinct}";
        Console.WriteLine($"    {name,-28} {distinct,4}  (target {target,3}, {verdict}; stops growing at {settled:F1}s of {elapsed:F1}s)");
    }
}

// Mirrors the shape of BuildTooling.BuildViaWrapper's command line (minus the csc redirect,
// which changes how long a compile takes but not what the logger costs to carry).
(double Elapsed, Stats? Stats) RunBuild(bool withLogger, bool live = false)
{
    var psi = new ProcessStartInfo("dotnet")
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(proj)!,
    };
    foreach (var a in new[] { "build", proj, "-c", "Debug" })
    {
        psi.ArgumentList.Add(a);
    }

    // --no-incremental (= /t:Rebuild) is the bench default so every rep is a full build, but
    // it also turns out to change the SUBMISSION shape (see README: one BuildFinished vs two),
    // which is exactly what the pipe transport is sensitive to. Hence the opt-out.
    if (!args.Contains("--incremental"))
    {
        psi.ArgumentList.Add("--no-incremental");
    }

    if (tf is not null)
    {
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(tf);
    }

    if (verbosity is not null)
    {
        psi.ArgumentList.Add($"-v:{verbosity}");
    }

    foreach (var a in extra)
    {
        psi.ArgumentList.Add(a);
    }

    Stats? stats = null;
    NamedPipeLoggerServer? server = null;
    Task? readTask = null;
    var cts = new CancellationTokenSource();

    if (withLogger)
    {
        stats = new Stats();
        // CreateUniquePipeName keeps the name inside the platform's socket-path budget — the
        // hand-rolled version of this was 105 chars on macOS and threw (README, finding #3).
        var pipeName = PipeLoggerServer.CreateUniquePipeName("e35-");
        server = new NamedPipeLoggerServer(pipeName, cts.Token);
        Wire(server, stats, live);
        psi.ArgumentList.Add($"/logger:{PipeLoggerServer.GetLoggerSpecification($"name={pipeName}")}");
        // ReadAll now drains the whole transport instead of stopping at the first BuildFinished,
        // so it is safe again for a build that runs several submissions.
        readTask = Task.Run(server.ReadAll);
    }

    var sw = Stopwatch.StartNew();
    var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    sw.Stop();

    if (readTask is not null)
    {
        // Required now the server serves every submission: it cannot know the last client has been
        // and gone, so without this the reader waits for a next one that never comes. StopListening
        // drains what was already received, which Dispose would discard.
        server!.StopListening();

        // Belt and braces: if the reader still does not finish (crash, logger never loaded),
        // cancel rather than hang the spike.
        if (!readTask.Wait(TimeSpan.FromSeconds(5)))
        {
            Console.Error.WriteLine("  ! ReadAll did not finish within 5s of process exit — cancelling");
            cts.Cancel();
            try { readTask.Wait(TimeSpan.FromSeconds(5)); } catch { /* best-effort */ }
        }

        server!.Dispose();
    }

    if (live)
    {
        Console.WriteLine();
    }

    if (p.ExitCode != 0)
    {
        Console.Error.WriteLine($"  ! build failed (exit {p.ExitCode})");
        Console.Error.WriteLine(stdout.Result[^Math.Min(3000, stdout.Result.Length)..]);
        Console.Error.WriteLine(stderr.Result);
        Environment.Exit(1);
    }

    return (sw.Elapsed.TotalSeconds, stats);
}

void Wire(NamedPipeLoggerServer server, Stats stats, bool live)
{
    var sw = Stopwatch.StartNew();
    var lastDraw = 0L;

    server.AnyEventRaised += e => stats.Count(e.GetType().Name);

    server.ProjectStarted += e =>
    {
        if (e.ProjectFile is not { Length: > 0 } f)
        {
            return;
        }

        stats.Projects.Add(Path.GetFileName(f));

        // A project file is NOT a unit of progress: MSBuild raises ProjectStarted once per
        // (pass × TFM), so Polly.Core.Tests reports 172 of these for 4 files. The pair that
        // does line up 1:1 with a compile is (file, TargetFramework) — TargetFramework rides
        // in as a global property on the inner build.
        var tfm = e.GlobalProperties.FirstOrDefault(p => p.Name == "TargetFramework").Value;
        stats.Units.Add($"{Path.GetFileNameWithoutExtension(f)}{(string.IsNullOrEmpty(tfm) ? "" : $" ({tfm})")}");
        // TargetNames is how a pass identifies itself — this is what would let the UI say
        // "restoring" before it says "building".
        stats.PassTargets.Add(e.TargetNames is { Length: > 0 } t ? t : "(default)");
        trace?.Project(sw.Elapsed.TotalSeconds, f, tfm, e.TargetNames, e.BuildEventContext);
    };

    server.TargetStarted += e =>
    {
        if (e.TargetName != "CoreCompile")
        {
            return;
        }

        stats.CoreCompiles++;
        trace?.Compile(sw.Elapsed.TotalSeconds, e.ProjectFile, e.BuildEventContext);
        if (!live)
        {
            return;
        }

        // A stand-in for what the real UI would draw: which project is compiling, how many
        // are done, elapsed. Throttled — CoreCompile is rare, but the same line in the real
        // UI will be fed by hotter events.
        var now = sw.ElapsedMilliseconds;
        if (now - lastDraw < 100)
        {
            return;
        }

        lastDraw = now;
        var name = e.ProjectFile is { Length: > 0 } f ? Path.GetFileNameWithoutExtension(f) : "?";
        Console.Write($"\r  compiling {name,-40} {stats.CoreCompiles}/{stats.Projects.Count} projects  {sw.Elapsed.TotalSeconds,5:F1}s   ");
    };

    server.ErrorRaised += e =>
        stats.Errors.Add($"{e.File}({e.LineNumber},{e.ColumnNumber}): error {e.Code}: {e.Message}");
}

static double Median(List<double> xs)
{
    var s = xs.Order().ToList();
    return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
}

/// <summary>
/// Timeline for the <c>denom</c> mode: every ProjectStarted and every CoreCompile, tagged with
/// when it arrived and what each candidate denominator stood at right then.
/// </summary>
sealed class Trace
{
    readonly Lock _gate = new();
    // ProjectContextId -> the (file, tfm) that context belongs to. TargetStarted carries no
    // TargetFramework of its own, so this is the only way to say WHICH inner build is compiling.
    readonly Dictionary<int, (string File, string? Tfm)> _contexts = [];

    public List<(double At, string Key)> RestoreFiles { get; } = [];
    public List<(double At, string Key)> RestoreUnits { get; } = [];
    public List<(double At, string Key)> BuildFiles { get; } = [];
    public List<(double At, string Key)> BuildUnits { get; } = [];
    public HashSet<string> CompileFiles { get; } = [];
    public List<CompileRow> Compiles { get; } = [];

    public void Project(double at, string file, string? tfm, string? targetNames, PipeBuildEventContext? ctx)
    {
        // Same heuristic the shipped UI uses: the restore submission names Restore-ish targets.
        var restore = targetNames?.Contains("Restore", StringComparison.OrdinalIgnoreCase) ?? false;
        lock (_gate)
        {
            if (ctx is { } c)
            {
                _contexts[c.ProjectContextId] = (file, tfm);
            }

            (restore ? RestoreFiles : BuildFiles).Add((at, file));
            (restore ? RestoreUnits : BuildUnits).Add((at, $"{file}|{tfm}"));
        }
    }

    public void Compile(double at, string? file, PipeBuildEventContext? ctx)
    {
        lock (_gate)
        {
            var (f, tfm) = ctx is { } c && _contexts.TryGetValue(c.ProjectContextId, out var hit)
                ? hit
                : (file ?? "?", null);
            CompileFiles.Add(f);
            Compiles.Add(new CompileRow(
                at,
                $"{Path.GetFileNameWithoutExtension(f)}{(tfm is null ? "" : $" ({tfm})")}",
                CompileFiles.Count,
                Compiles.Count + 1,
                RestoreFiles.Select(r => r.Key).Distinct().Count(),
                BuildFiles.Select(b => b.Key).Distinct().Count(),
                BuildUnits.Select(b => b.Key).Distinct().Count()));
        }
    }

    public readonly record struct CompileRow(
        double At, string Label, int DoneFiles, int DoneUnits,
        int RestoreFilesThen, int BuildFilesThen, int BuildUnitsThen);
}

sealed class Stats
{
    readonly Lock _gate = new();
    public Dictionary<string, int> ByType { get; } = [];
    public HashSet<string> Projects { get; } = [];
    /// <summary>Distinct (project file, TargetFramework) — the real unit of compile progress.</summary>
    public HashSet<string> Units { get; } = [];
    /// <summary>Distinct ProjectStarted.TargetNames, i.e. which passes the build ran.</summary>
    public HashSet<string> PassTargets { get; } = [];
    public List<string> Errors { get; } = [];
    public int CoreCompiles;
    public int Total { get; private set; }

    // ReadAll dispatches on one thread today, but the counters are also read from the main
    // thread while a build is in flight — lock rather than rely on that staying true.
    public void Count(string name)
    {
        lock (_gate)
        {
            ByType[name] = ByType.GetValueOrDefault(name) + 1;
            Total++;
        }
    }
}

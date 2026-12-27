using System.Diagnostics;
using System.Text.RegularExpressions;
using Mutato.Cli.Build;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;
using Mutato.Cli.Tracing;

namespace Mutato.Cli.Coverage;

/// <summary>What an overlapped second unmutated pass produced once its worker finished.</summary>
internal sealed record RecheckOutcome(RecheckResult? Recheck, string? RecheckFile, long PeakBytes,
    OutputFolderWrites? LateWrites, bool Aborted = false);

/// <summary>A second unmutated pass running in the background on the coverage worker while the sweep starts.
/// Disposing cancels the worker if the run stops before awaiting <see cref="Completion"/>.</summary>
internal sealed class PendingRecheck(string startLine, Task<RecheckOutcome> completion, Action cancel) : IDisposable
{
    public string StartLine => startLine;
    public Task<RecheckOutcome> Completion => completion;
    public bool IsCompleted => completion.IsCompleted;
    public void Cancel() => cancel();
    public void Dispose() => cancel();
}

/// <param name="SuiteWallMs">Measured wall time of the first (coverage) pass — one whole suite
/// run, unmutated. This is what a cold one-shot has to redo per mutant, so it is what
/// <see cref="ColdBudget"/> is sized from; see there for why the sum of per-test durations is
/// not a substitute.</param>
/// <param name="Cases">The test cases the worker announced it would run (READY): what the baseline progress
/// line counts against, 0 when the host can't count them up front. <see cref="Passed"/> counts results.</param>
internal sealed record BaselineOutcome(int Passed, int Failed, string CovFile,
    RecheckResult? Recheck, string? RecheckFile, double SuiteWallMs, IReadOnlyList<QuirkNotice> Quirks,
    bool RecheckSkipped = false, string? WorkerHost = null, TimeSpan SuiteCpu = default, long WorkerPeakBytes = 0,
    RecheckRecord? RememberedRecheck = null, int Cases = 0, long FirstPassPeakBytes = 0,
    SecondPassScope? RecheckScope = null, PendingRecheck? PendingRecheck = null);

/// <summary>What the second pass answers for on a run of part of the target (<c>--since</c>, <c>--files</c>,
/// <c>--filter</c>): <paramref name="Mutants"/>, the ones the run scores, from <paramref name="Tests"/>, the tests that
/// reach them. The warm lanes run no other test, so no other test's leaks or first touches can move a verdict.</summary>
internal sealed record SecondPassScope(IReadOnlySet<int> Mutants, IReadOnlyList<string> Tests)
{
    /// <summary>The scope of a run that scores <paramref name="mutants"/>, from its coverage pass.</summary>
    public static SecondPassScope Of(IReadOnlySet<int> mutants, IReadOnlyDictionary<int, string[]> coverage) =>
        new(mutants, [.. mutants.SelectMany(id => coverage.GetValueOrDefault(id) ?? [])
                .Where(uid => uid != CoverageMap.Sentinel)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)]);
}

/// <summary>The suite's unmutated run before the sweep: the coverage pass, the optional second pass, and what a red
/// one tells the user.</summary>
internal static partial class SuiteBaseline
{
    /// <summary>What a red baseline leaves the user to choose, the last lines of the run's failure: the failing
    /// tests by Class.Method (a test's cases are one name), then the explicit ways on — fix them, leave them out with
    /// --exclude-test, or their classes with --exclude-test-class, run without precompiled code when the suite had any,
    /// or, in a run of several suites,
    /// name the suites to run without this one. A red suite always stops the run.
    /// </summary>
    /// <param name="failed">The failed tests the coverage pass listed (<see cref="BaselineFailures.ReadFailed"/>), which
    /// can be fewer than <paramref name="failedCount"/>.</param>
    /// <param name="methods">The suite's test methods: a failed test's display name can be anything, so a flag that
    /// leaves it out by name is offered only when that name is one of them.</param>
    public static List<string> RedChoices(string suite, int failedCount,
        IReadOnlyList<BaselineFailures.FailedTest> failed, bool several, bool precompiled = false,
        IReadOnlyCollection<TestMethod>? methods = null)
    {
        const int named = 3;
        const int pasted = 10;
        // Class.Method: xUnit's name is qualified, TUnit's is the method's alone.
        static string Short(BaselineFailures.FailedTest t)
        {
            var name = t.Name.IndexOf('(') is > 0 and var paren ? t.Name[..paren] : t.Name;
            if (t.Class is not { Length: > 0 } cls)
            {
                return name;
            }
            var simple = cls[(cls.LastIndexOf('.') + 1)..];
            return name.StartsWith(cls + ".", StringComparison.Ordinal) ? $"{simple}.{name[(cls.Length + 1)..]}"
                : name.StartsWith(simple + ".", StringComparison.Ordinal) ? name
                    : $"{simple}.{name}";
        }

        var lines = new List<string>();
        var shorts = failed.Select(Short).ToList();
        var shown = shorts.Distinct(StringComparer.Ordinal).Take(named).ToList();
        if (shown.Count > 0)
        {
            var more = failedCount - shorts.Count(shown.Contains);
            lines.Add($"failing in {suite}: {string.Join(", ", shown)}{(more > 0 ? $", and {more:N0} more" : "")}");
        }

        var tests = failedCount == 1 ? "test" : "tests";
        lines.Add(
            $"the run stops on a red baseline. To go on, choose one and rerun (--baseline-only re-checks without mutating):");
        lines.Add($"  - fix the failing {tests}");
        if (failed.Count == failedCount && MethodsOf(failed, methods ?? []) is { Count: > 0 and <= pasted } byName)
        {
            lines.Add($"  - leave just {(byName.Count == 1 ? "that test" : "those tests")} out, every row of "
                + $"{(byName.Count == 1 ? "it" : "each")}: --exclude-test {ProjectPicker.Quote(string.Join(',', byName))}");
        }
        var classes = failed.Select(t => t.Class).OfType<string>().Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        lines.Add(failed.Count == failedCount && failed.All(t => t.Class is { Length: > 0 }) && classes is [var only]
            ? $"  - leave them out: --exclude-test-class {ProjectPicker.Quote(only)}"
            : classes.Count > 0
                ? $"  - leave them out: --exclude-test-class <class> for each class they are in ("
                    + string.Join(", ", classes.Take(named)) + (classes.Count > named ? ", …" : "") + ")"
                : $"  - leave them out: --exclude-test-class <class> for each class they are in");
        if (precompiled)
        {
            lines.Add("  - run without precompiled code: --no-precompile");
        }
        if (several)
        {
            lines.Add($"  - leave {suite} out: name the suites to run with --test-project");
        }
        return lines;
    }

    /// <summary>The failed tests as <c>--exclude-test</c> takes them, each once; empty when one can't be told from its
    /// display name, or holds a
    /// character the flag reads as its own (a comma, a *).</summary>
    private static List<string> MethodsOf(IReadOnlyList<BaselineFailures.FailedTest> failed,
        IReadOnlyCollection<TestMethod> methods)
    {
        var known = methods.Select(m => $"{TestSelection.Normalize(m.Class)}.{m.Method}").ToHashSet(
            StringComparer.Ordinal);
        var named = new List<string>();
        foreach (var t in failed)
        {
            if (t.Class is not { Length: > 0 } given)
            {
                return [];
            }

            var cls = TestSelection.Normalize(given);
            var simple = cls[(cls.LastIndexOf('.') + 1)..];
            // xUnit's name is qualified, TUnit's and NUnit's the method's alone; a row's arguments follow it. An F# name
            // can hold a parenthesis of its own, so the whole name is tried first.
            string[] names = t.Name.IndexOf('(') is > 0 and var paren ? [t.Name, t.Name[..paren]] : [t.Name];
            var match = names
                .SelectMany(n => new[] { given, cls, simple }.Select(prefix =>
                    n.StartsWith(prefix + ".", StringComparison.Ordinal) ? n[(prefix.Length + 1)..] : n))
                .Select(method => $"{cls}.{method}")
                .FirstOrDefault(known.Contains);
            if (match is null || match.AsSpan().ContainsAny(',', '*'))
            {
                return [];
            }

            named.Add(match);
        }

        return [.. named.Distinct(StringComparer.Ordinal)];
    }

    // The types csc-mutato and fsc-mutato compile into the code under test, as a failure would name them.
    [GeneratedRegex(@"(?<![\w.])Mutato\.(MutantContext|Mutation(Loop|Stack|Timeout|Envelope)Exception)\b")]
    private static partial Regex InjectedType();

    // The injected runtime failing in the test, rather than being found by it: its frame in a stack trace, its type
    // initializer, or one of its exceptions thrown.
    [GeneratedRegex(
        @"\bat Mutato\.MutantContext\.|type initializer for 'Mutato\.|(?<![\w.])Mutato\.Mutation(Loop|Stack|Timeout|Envelope)Exception:")]
    private static partial Regex InjectedRuntimeFailed();

    // A red baseline whose failure names the injected runtime. Usually the test scanned the library's own
    // assembly (an AOT or trimming guard reading its IL, a reflection or "no new types" check) and found mutato's code
    // compiled into it; on its own the failure reads as the user's regression. When that code failed instead, it is
    // mutato's bug, and a test to keep.
    public static string? InjectedCodeHint(IEnumerable<string> failures)
    {
        if (failures.FirstOrDefault(f => InjectedType().IsMatch(f)) is not { } failure)
        {
            return null;
        }

        var test = RunTrace.FailedTestIn(failure) ?? "a failing test";
        return InjectedRuntimeFailed().IsMatch(failure)
            ? $"{test} failed in mutato's injected runtime (Mutato.MutantContext), not in your code. If `dotnet test` "
              + "passes it, that is a mutato bug: please report it."
            : $"{test} names mutato's injected runtime (Mutato.MutantContext): the test inspected the instrumented "
              + "assembly and found the code mutato compiles into it, not yours. If `dotnet test` passes it, leave it "
              + "out with --exclude-test-class <its class>.";
    }

    /// <summary>The coverage pass on a single worker: run the whole suite once against the
    /// instrumented (but inert) target, recording the baseline verdict and which tests cover
    /// each mutant (written to the returned CovFile + its sidecars — see LoadCoverage).
    /// Null (after saying why, with the worker's stderr) when the worker fails to start, or the suite
    /// crashes or hangs it; null too, saying nothing, when <paramref name="abort"/> ends the pass.</summary>
    /// <param name="remembered">The run history's answer for the second pass, by the host the worker reports:
    /// when it gives one, the default pass isn't run.</param>
    /// <param name="mutants">The mutants a run of part of the target scores: the default second pass then runs only the
    /// tests that reach them. Null for the whole suite, as --recheck and a run of the whole target have it.</param>
    /// <param name="abort">Kills the coverage worker: a pass that runs the whole suite can take minutes, and nothing
    /// it would find is kept once the run is stopped.</param>
    /// <param name="overlapRecheck">When true, launch the second unmutated pass in the background on the same
    /// worker once pass 1 finishes green, returning immediately with <see cref="BaselineOutcome.PendingRecheck"/> so
    /// routing and the warm sweep can start beside it.</param>
    public static async Task<BaselineOutcome?> RunAsync(WorkerPool pool, RunUi ui, string testDir,
        RecheckMode recheckMode, Activity? run, int attempt, Func<string?, RecheckRecord?>? remembered = null,
        (string? Project, TestSelection? Selection) suite = default, IReadOnlySet<int>? mutants = null,
        CancellationToken abort = default, bool overlapRecheck = false)
    {
        ui.BaselineStarted();
        var firstPhase = RunTrace.Phase(run, "coverage.first", attempt: attempt);
        // What the coverage worker's own copy of the tests' folder holds before it starts: read again after the
        // pass, it says whether the suite writes there. The copy is held here, not by the worker, so a worker
        // killed mid-pass doesn't take it before it is read.
        var covFolder = pool.Folder.Fresh();
        var ownsResources = true;
        CancellationTokenRegistration stopOnAbort = default;
        try
        {
            var folderBefore = OutputFolderPrint.Take(covFolder.Dir);
            var covWorker = await pool.SpawnAsync(why: "coverage", folder: covFolder, abort: abort);
            if (covWorker is null)
            {
                firstPhase?.Stop();
                if (abort.IsCancellationRequested)
                {
                    // Stopped while it started (a Ctrl-C at a terminal reaches the worker too): the caller says so.
                    return null;
                }
                await ui.StopAsync();
                SetupLog.Refuse(WorkerPool.StartFailure(pool.LastStartStderr, suite.Project, suite.Selection,
                    Environment.CurrentDirectory));
                return null;
            }
            stopOnAbort = abort.Register(() => covWorker.Kill("aborted"));
            var covFile = RunTemp.Current.NewFile("coverage");
            // Time the COVER round-trip only: this is the one honest measurement of "how long does this
            // suite take to run once", and the cold phase's budgets are sized from it. Started after the
            // spawn (the worker's own startup is not suite time) and stopped before the optional --recheck
            // pass, so a second pass cannot double it.
            var suiteBegan = pool.Time.GetTimestamp();
            var cpuBefore = covWorker.Usage()?.Cpu;
            try
            {
                await covWorker.SendAsync($"COVER {covFile}");
            }
            catch when (abort.IsCancellationRequested)
            {
                // The abort killed the worker before the pass began: its pipe is closed.
                firstPhase?.Stop();
                return null;
            }
            // The worker streams throttled "PRG <completed>" heartbeats while the suite runs —
            // surface them as baseline progress (this pass runs the WHOLE suite; on slow suites
            // it is minutes of otherwise-dead air). QUIRK lines arrive just before COVERED.
            var quirks = new List<QuirkNotice>();

            void Progress(int done) => ui.BaselineProgress(done, covWorker.TestCount);

            var firstPassSilence = SuiteSilence.FirstPass;
            var firstObserver = RunTrace.ObservePass(firstPhase, pool.Time);
            var firstPass = await covWorker.ReadSuitePassAsync(
                CoverageResult.Parse, firstPassSilence, Progress, quirks.Add, firstObserver is null
                    ? null
                    : firstObserver.Line);
            var cov = firstPass.Reply;
            var suiteWall = pool.Time.GetElapsedTime(suiteBegan);
            // How busy the suite kept a core, which sizes the default lane count (LaneSizing).
            var afterFirst = covWorker.Usage();
            var suiteCpu = afterFirst is { } first && cpuBefore is { } before ? first.Cpu - before : default;
            firstObserver?.Finish(firstPass, firstPassSilence, cov?.Passed, cov?.Failed, covFile + ".fail",
                covWorker.ReportedHost, attempt);
            // The second unmutated pass rides the SAME worker, before BYE: the point is a
            // process that has already run the suite once, and a fresh worker would defeat that.
            RecheckResult? recheckResult = null;
            string? recheckFile = null;
            // A suite quirk that could not be applied (SuiteQuirks: e.g. a Verify too old to relax its
            // unique-prefix check) leaves the suite unable to run twice in one process — the failure the
            // second pass exists to measure. Run it then even unasked: the alternative is warm verdicts
            // falsely Killed with nothing on the page saying so.
            var unappliedQuirk = quirks.FirstOrDefault(q => q.Outcome != QuirkOutcome.Applied);
            var recheck = RecheckPolicy.Runs(recheckMode, suiteWall);
            var recheckSkipped = recheckMode == RecheckMode.Auto && !recheck;
            // A quirk that couldn't be applied always runs the pass: that is a suite this build may not be able to run twice.
            var rememberedRecheck = recheck && unappliedQuirk is null && cov is { Failed: 0 } && remembered is not null
                ? remembered(covWorker.ReportedHost)
                : null;
            if (rememberedRecheck is not null)
            {
                recheck = false;
                run?.SetTag("recheck_remembered", rememberedRecheck.CleanStreak);
            }
            if (recheckSkipped && unappliedQuirk is null && cov is { Failed: 0 })
            {
                ui.Note($"  ! recheck : skipped — the coverage pass took {suiteWall.TotalSeconds:F0}s, and the second pass would"
                      + $" add as much again (default runs it only under {RecheckPolicy.AutoCeiling.TotalSeconds:F0}s). Mutants that"
                      + " only execute on first touch may read as false survivors; --recheck runs it anyway");
            }
            SecondPassScope? scope = null;
            if ((recheck || unappliedQuirk is not null) && cov is { Failed: 0 } && mutants is not null
                && recheckMode != RecheckMode.On)
            {
                scope = SecondPassScope.Of(mutants, CoverageMap.Load(covFile).Map);
            }
            var willRunRecheck = (recheck || unappliedQuirk is not null) && cov is { Failed: 0 }
                && scope is not { Tests.Count: 0 } && !abort.IsCancellationRequested;
            if (willRunRecheck)
            {
                var what = scope is null
                    ? "the suite"
                    : $"the {scope.Tests.Count:N0} test(s) that reach this run's mutants";
                var startLine = recheck
                    ? $"  second unmutated pass (recheck; --no-recheck skips it): re-running {what} in the same process …"
                    : $"  second unmutated pass (as --recheck): {unappliedQuirk!.Detail} — checking {what} can run twice in one process …";

                if (overlapRecheck && cov is { Passed: > 0 } cOk)
                {
                    // Pass 1 already ran the whole suite in covFolder: detect any first-pass writes now, and keep warm
                    // workers in private copies until pass 2 confirms the suite does not write on a second invocation.
                    var writesAfterFirst = OutputFolderPrint.Diff(folderBefore, OutputFolderPrint.Take(covFolder.Dir));
                    pool.Folder.Writes = writesAfterFirst;
                    if (writesAfterFirst is null)
                    {
                        pool.Folder.WritesPending = true;
                    }
                    var firstPeak = afterFirst?.PeakBytes ?? 0;
                    var cancelled = 0;
                    var completion = Task.Run(() => RunOverlappedSecondPassAsync(covWorker, covFolder, folderBefore,
                        writesAfterFirst is not null, pool, ui, run, attempt, suiteWall, scope, firstPeak, stopOnAbort,
                        () => abort.IsCancellationRequested || Volatile.Read(ref cancelled) != 0));
                    var pending = new PendingRecheck(startLine, completion, () =>
                    {
                        Interlocked.Exchange(ref cancelled, 1);
                        covWorker.Kill("cancelled");
                    });
                    // Ownership of covFolder, stopOnAbort and covWorker has moved to the background pass.
                    ownsResources = false;
                    return new BaselineOutcome(cOk.Passed, cOk.Failed, covFile, null, null,
                        suiteWall.TotalMilliseconds, quirks, recheckSkipped, covWorker.ReportedHost, suiteCpu, firstPeak,
                        rememberedRecheck, covWorker.TestCount, firstPeak, scope, pending);
                }

                ui.RecheckStarted(startLine);
                (recheckResult, recheckFile) = await RunSecondPassAsync(covWorker, pool, ui, run, attempt, suiteWall,
                    scope, reportProgress: true, () => abort.IsCancellationRequested);
            }
            if (firstPass.Hung)
            {
                covWorker.Kill("hung");
            }

            // Both passes have run in the worker's copy, so what they wrote is there to see.
            if (cov is not null)
            {
                pool.Folder.Writes = OutputFolderPrint.Diff(folderBefore, OutputFolderPrint.Take(covFolder.Dir));
            }

            // Read after the first pass too: a second pass that hangs kills the worker, and its peak with it.
            var peakBytes = Math.Max(afterFirst?.PeakBytes ?? 0, covWorker.Usage()?.PeakBytes ?? 0);
            await covWorker.ByeAsync();
            if (abort.IsCancellationRequested)
            {
                // The worker was killed, not crashed: the caller says the run stopped.
                return null;
            }
            if (cov is not { } c)
            {
                await ui.StopAsync();
                var stderr = await covWorker.StderrTailAsync();
                SetupLog.Refuse(firstPass.Hung
                    ? $"coverage pass hung and its worker was killed: {SuiteSilence.Describe(firstPassSilence, firstPass.Running)}. Worker stderr:"
                        + Environment.NewLine + (stderr ?? "  (no stderr captured)")
                    : BaselineFailures.CrashMessage(stderr, testDir, Environment.CurrentDirectory, suite.Project));
                return null;
            }
            return new BaselineOutcome(c.Passed, c.Failed, covFile, recheckResult, recheckFile,
                suiteWall.TotalMilliseconds, quirks, recheckSkipped, covWorker.ReportedHost, suiteCpu, peakBytes,
                rememberedRecheck, covWorker.TestCount, afterFirst?.PeakBytes ?? 0, scope);
        }
        finally
        {
            if (ownsResources)
            {
                stopOnAbort.Dispose();
                covFolder.Dispose();
            }
        }
    }

    private static async Task<(RecheckResult? Result, string? File)> RunSecondPassAsync(Worker covWorker,
        WorkerPool pool, RunUi ui, Activity? run, int attempt, TimeSpan suiteWall, SecondPassScope? scope,
        bool reportProgress, Func<bool> cancelled)
    {
        RecheckResult? recheckResult = null;
        var recheckFile = RunTemp.Current.NewFile("recheck");
        var secondPhase = RunTrace.Phase(run, "coverage.second", attempt: attempt);
        try
        {
            if (scope is not null)
            {
                WorkerProtocol.WritePart(recheckFile, scope.Tests);
                secondPhase?.SetTag("tests", scope.Tests.Count);
            }
            await covWorker.SendAsync($"{(scope is null ? "RECHECK" : "RECHECKPART")} {recheckFile}");
            var secondPassSilence = SuiteSilence.SecondPass(suiteWall);
            var secondObserver = RunTrace.ObservePass(secondPhase, pool.Time);
            var secondPass = await covWorker.ReadSuitePassAsync(
                RecheckResult.Parse, secondPassSilence,
                reportProgress ? done => ui.BaselineProgress(done, scope?.Tests.Count ?? covWorker.TestCount) : null,
                observe: secondObserver is null ? null : secondObserver.Line);
            recheckResult = secondPass.Reply;
            secondObserver?.Finish(secondPass, secondPassSilence, recheckResult?.Passed, recheckResult?.Failed,
                recheckFile + ".fail", covWorker.ReportedHost, attempt);
            if (secondPass.Hung && !cancelled())
            {
                covWorker.Kill("hung");
                ui.Note($"  ! second unmutated pass hung and its worker was killed: "
                    + SuiteSilence.Describe(secondPassSilence, secondPass.Running));
            }
        }
        catch { /* a dead worker on the second pass must not lose the first pass's coverage */ }
        finally
        {
            secondPhase?.Stop();
        }
        return (recheckResult, recheckFile);
    }

    private static async Task<RecheckOutcome> RunOverlappedSecondPassAsync(Worker covWorker,
        OutputFolderCopy covFolder, OutputFolderPrint folderBefore, bool writesAlreadyDetected, WorkerPool pool,
        RunUi ui, Activity? run, int attempt, TimeSpan suiteWall, SecondPassScope? scope, long firstPeakBytes,
        CancellationTokenRegistration stopOnAbort, Func<bool> cancelled)
    {
        try
        {
            var (result, file) = await RunSecondPassAsync(covWorker, pool, ui, run, attempt, suiteWall, scope,
                reportProgress: false, cancelled);
            var peakBytes = Math.Max(firstPeakBytes, covWorker.Usage()?.PeakBytes ?? 0);
            var wasAborted = cancelled();
            OutputFolderWrites? lateWrites = null;
            if (!writesAlreadyDetected && !wasAborted)
            {
                lateWrites = OutputFolderPrint.Diff(folderBefore, OutputFolderPrint.Take(covFolder.Dir));
                if (lateWrites is not null)
                {
                    // Set Writes before clearing WritesPending so no spawn observes both unset.
                    pool.Folder.Writes = lateWrites;
                }
                if (result is not null)
                {
                    pool.Folder.WritesPending = false;
                }
            }
            try
            {
                await covWorker.ByeAsync();
            }
            catch
            {
                covWorker.Kill("bye-failed");
            }
            return new RecheckOutcome(result, file, peakBytes, lateWrites, Aborted: wasAborted && result is null);
        }
        finally
        {
            stopOnAbort.Dispose();
            covFolder.Dispose();
        }
    }
}

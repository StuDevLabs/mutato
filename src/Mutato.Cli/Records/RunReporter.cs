using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>
/// The run process's side of a detached run: keeps the run's <c>status.json</c> current while the mutate
/// pipeline runs, through the phase hooks the orchestrator calls and the <see cref="ReportingRunUi"/> wrapped around
/// its UI. One per process, set by the hidden <c>--run-dir</c> flag the supervisor passes; absent (null) in every
/// ordinary run, where none of this happens.
/// </summary>
internal sealed class RunReporter : IDisposable
{
    /// <summary>The detached run this process is, or null for an ordinary run.</summary>
    public static RunReporter? Current
    {
        get => Volatile.Read(ref current);
        private set => Volatile.Write(ref current, value);
    }

    private static RunReporter? current;

    private readonly string runDir;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private readonly ITimer flush;
    private RunStatus status;
    private bool dirty;

    // Progress, fed by the UI's events; read by the flush.
    private long sweepBegan;
    private SweepEta? eta;
    private int mutants, warmDone, warmTotal, coldDone, coldTotal;
    private string? suite, nextSuite;

    private RunReporter(string runDir, RunStatus status, TimeProvider time)
    {
        this.runDir = runDir;
        this.status = status;
        this.time = time;
        sweepBegan = time.GetTimestamp();
        flush = time.CreateTimer(_ => Flush(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Starts reporting to <paramref name="runDir"/>, whose status the supervisor has already written.
    /// </summary>
    public static RunReporter Start(string runDir, TimeProvider time)
    {
        var initial = RunStore.Read(runDir) ?? throw new InvalidOperationException($"no run status in {runDir}");
        // The new reporter is returned, never Current read back: another reporter's Dispose could clear it in between.
        var reporter = new RunReporter(runDir, initial with { Phase = RunPhase.Setup }, time);
        Current = reporter;
        reporter.Flush(force: true);
        return reporter;
    }

    /// <summary>Where the run's HTML report goes when neither --html nor the config says.</summary>
    public string DefaultHtmlReport => Path.Combine(runDir, RunStore.HtmlReportName);

    /// <summary>Whether the run looks again at mutants of an earlier one (<c>mutato recheck</c>).</summary>
    public bool IsRecheck => status.Recheck is not null;

    public void Enter(string phase) => Update(s => s with { Phase = phase }, force: true);

    public void Problem(string problem) => Update(s => s with { Problem = problem }, force: true);

    public void SelectorMiss(string misses) =>
        Update(s => s with { Problem = RunProblem.SelectorMiss, SelectorMiss = misses }, force: true);

    public void SelectorsChecked(string? files) =>
        Update(s => s with { SelectorsChecked = true, Files = files }, force: true);

    public void NothingToMutate(string why, DiffScope? diff = null) =>
        Update(s => s with { NothingToMutate = why, Diff = diff }, force: true);

    public void Catalog(int total) => Interlocked.Exchange(ref mutants, total);

    /// <summary>The suite whose sweep starts next. Shown only from <see cref="SweepStarted"/>, together with that
    /// sweep's own counters: shown before it, it would label the last suite's counts with the next one's name.</summary>
    public void Suite(string? name) => Volatile.Write(ref nextSuite, name);

    /// <summary>Whether the run was asked to stop before it could hear the interrupt: a cancel writes its request before
    /// signalling, so a run whose process started after the signal still sees it here.</summary>
    public bool CancelRequested => RunStore.CancelRequested(runDir);

    public void SweepStarted(int warm, int cold, SweepEta sweepEta)
    {
        lock (gate)
        {
            suite = Volatile.Read(ref nextSuite);
            eta = sweepEta;
            warmTotal = warm;
            coldTotal = cold;
            warmDone = coldDone = 0;
            sweepBegan = time.GetTimestamp();
        }
        Enter(RunPhase.Scoring);
    }

    public void WarmFinished() => Interlocked.Increment(ref warmDone);

    public void WarmRequeued() => Interlocked.Decrement(ref warmDone);

    public void ColdQueued() => Interlocked.Increment(ref coldTotal);

    public void ColdFinished() => Interlocked.Increment(ref coldDone);

    public void Summary(RunSummary s)
    {
        lock (gate)
        {
            eta = null; // the sweep is over: nothing is left to estimate
        }
        Update(st => st with
        {
            Totals = new ResultTotals
            {
                Killed = s.Killed,
                Survived = s.Survived,
                NoCoverage = s.NoCoverage,
                Unverified = s.Unverified,
                Unconfirmed = s.Unconfirmed,
                Timeouts = s.Timeouts,
                Pending = s.Scored - s.Killed - s.Survived - s.NoCoverage - s.LeftOut,
                Score = Math.Round(SummaryRenderer.MeasuredScore(s).Score, 1),
                NoScore = s.NoScore,
            },
            Diff = s.Diff,
            BreakExcused = s.BreakExcused,
            Eta = null,
        }, force: true);
    }

    private void Update(Func<RunStatus, RunStatus> change, bool force = false)
    {
        lock (gate)
        {
            status = change(status);
            dirty = true;
        }
        if (force)
        {
            Flush(force: true);
        }
    }

    /// <summary>Writes the status when anything changed, with the progress as it is now. Never throws: a status that
    /// can't be written must not stop the run.</summary>
    private void Flush(bool force = false)
    {
        lock (gate)
        {
            var progress = new RunProgress
            {
                Mutants = Volatile.Read(ref mutants),
                WarmDone = Volatile.Read(ref warmDone),
                WarmTotal = warmTotal,
                ColdDone = Volatile.Read(ref coldDone),
                ColdTotal = Volatile.Read(ref coldTotal),
                Suite = Volatile.Read(ref suite),
            };
            var left = status.Phase == RunPhase.Scoring && eta?.Read(
                time.GetElapsedTime(sweepBegan).TotalMilliseconds) is { } r
                ? SweepEta.Describe(r)
                : status.Eta;
            if (!force && !dirty && progress == status.Progress && left == status.Eta)
            {
                return;
            }
            status = status with { Progress = progress.Mutants > 0 ? progress : null, Eta = left };
            dirty = false;
            var snapshot = status;
            // Written under the same lock it was taken under: a timer flush can't land an older snapshot over a newer
            // one written by an event in between.
            try
            {
                RunStore.Write(runDir, snapshot, time);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Out.Warn($"  ! run status not written: {e.Message}");
            }
        }
    }

    /// <summary>The HTML report is on disk: only now is its path the run's to give out.</summary>
    public void ReportWritten(string path) => Update(s => s with { Report = Path.GetFullPath(path) }, force: true);

    /// <summary>Writes the run's <c>results.json</c>. Never throws: the report is already written, and a results file
    /// that can't be written must not change the run's exit code.</summary>
    public void WriteResults(RunResults results)
    {
        // The summary that set the status totals never saw the mutants a disable comment took out: the results did.
        if (results.Totals.Ignored > 0)
        {
            Update(st => st.Totals is { } t ? st with { Totals = t with { Ignored = results.Totals.Ignored } } : st,
                force: true);
        }
        try
        {
            results.Write(runDir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Out.Warn($"  ! run results not written: {e.Message}");
        }
    }

    public void Dispose()
    {
        // The last word is this flush's: a timer flush still running is waited for first.
        flush.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Flush(force: true);
        // Only this reporter's own place: a later one set since stays.
        _ = Interlocked.CompareExchange(ref current, null, this);
    }
}

/// <summary>A run's UI with the detached run's reporter listening in: every event goes on to the UI unchanged, and
/// the reporter takes the counts it keeps in <c>status.json</c>.</summary>
internal sealed class ReportingRunUi(RunUi inner, RunReporter reporter) : RunUi
{
    public override void CatalogReady(string target, int total, int sourceMapped, string scope, int warm, int cold,
        int workers)
    {
        reporter.Catalog(total);
        inner.CatalogReady(target, total, sourceMapped, scope, warm, cold, workers);
    }

    public override void Catalog(IReadOnlyList<Mutant> catalog) => inner.Catalog(catalog);

    public override void CoverageKnown(IReadOnlyCollection<int> uncovered, IReadOnlyDictionary<int, int> covering) =>
        inner.CoverageKnown(uncovered, covering);

    public override bool WantsCoverage => inner.WantsCoverage;

    public override void Verdicts(RunOutcome outcome) => inner.Verdicts(outcome);

    public override void BaselineStarted()
    {
        reporter.Enter(RunPhase.Baseline);
        inner.BaselineStarted();
    }

    public override void BaselineProgress(int done, int total) => inner.BaselineProgress(done, total);

    public override void BaselineResult(bool green, int passed, int failed, int cases)
    {
        if (!green)
        {
            reporter.Problem(passed == 0 && failed == 0 ? RunProblem.BaselineEmpty : RunProblem.BaselineRed);
        }
        inner.BaselineResult(green, passed, failed, cases);
    }

    public override void Note(string line) => inner.Note(line);

    public override void SuiteCovering(string suite, int index, int count)
    {
        reporter.Suite($"{index + 1}/{count} {suite}");
        inner.SuiteCovering(suite, index, count);
    }

    public override void SuiteSweeping(string suite, int index, int count)
    {
        reporter.Suite($"{index + 1}/{count} {suite}");
        inner.SuiteSweeping(suite, index, count);
    }

    public override void RecheckStarted(string line, bool overlapped = false) => inner.RecheckStarted(line, overlapped);

    public override void RecheckFinished() => inner.RecheckFinished();

    public override void ColdSuiteStarted(Mutant m) => inner.ColdSuiteStarted(m);

    public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs, SweepEta eta)
    {
        reporter.SweepStarted(warmCovered, coldCount, eta);
        inner.SweepStarted(warmCovered, noCoverage, coldCount, coldHardKillMs, eta);
    }

    public override void WarmStarted(int lane, Mutant m) => inner.WarmStarted(lane, m);

    public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
        bool guardKill)
    {
        reporter.WarmFinished();
        inner.WarmFinished(lane, m, status, coopTimeout, hardKill, guardKill);
    }

    public override void WarmRequeued(int lane, Mutant m)
    {
        reporter.WarmRequeued();
        inner.WarmRequeued(lane, m);
    }

    public override void Respawn(int lane) => inner.Respawn(lane);

    public override void ColdQueued(Mutant m)
    {
        reporter.ColdQueued();
        inner.ColdQueued(m);
    }

    public override void ColdStarted(Mutant m) => inner.ColdStarted(m);

    public override void ColdFinished(Mutant m, MutantStatus status)
    {
        reporter.ColdFinished();
        inner.ColdFinished(m, status);
    }

    public override void WarmPhaseDone() => inner.WarmPhaseDone();

    public override Task SweepDone() => inner.SweepDone();

    public override void Summary(RunSummary summary)
    {
        reporter.Summary(summary);
        inner.Summary(summary);
    }

    public override void Report(string text) => inner.Report(text);

    public override Task StopAsync() => inner.StopAsync();
}

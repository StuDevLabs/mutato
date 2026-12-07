using System.Collections.Concurrent;
using System.Diagnostics;
using Mutato;

namespace Mutato.Cli;

/// <summary>
/// The orchestrator's presentation boundary (E31): the run reports structured
/// events; a UI decides how to show them. Two implementations — PlainRunUi
/// keeps today's line-oriented output exactly (piped/CI logs stay stable), and
/// LiveRunUi renders an inline live dashboard on an interactive terminal.
/// Everything before the mutant catalog (config, discovery, build) still
/// prints plain lines in both modes; those land in scrollback above the live
/// region, which spans baseline → warm/cold sweep and stops (keeping its final
/// frame) before the report tail.
/// </summary>
public abstract class RunUi : IAsyncDisposable
{
    /// <summary>Live on an interactive terminal unless opted out (--plain / NO_COLOR).</summary>
    public static RunUi Create(bool plainFlag)
    {
        RunUi ui = IsPlain(plainFlag) ? new PlainRunUi() : new LiveRunUi();
        // The window (--gui) and its recorded feed (--gui-feed) hear every event, and change none of the output.
        if (GuiSession.Current is { } gui)
        {
            ui = new GuiRunUi(ui, gui);
        }
        // A detached run (#641) keeps its status file current from the same events.
        return RunReporter.Current is { } reporter ? new ReportingRunUi(ui, reporter) : ui;
    }

    /// <summary>
    /// Whether this run renders line-oriented output rather than anything that rewrites the
    /// terminal. Shared with the build phase (<see cref="BuildProgress"/>), which draws before this
    /// boundary exists — one rule so both halves of a run agree, and one rule to opt out of.
    /// <para>
    /// The CI check is not redundant with the redirection checks: most CI captures stdout through a
    /// pipe, but agents that allocate a PTY (Buildkite, Jenkins, anything under <c>docker -t</c>)
    /// look interactive to <c>isatty</c> while nothing is watching the output live. <c>CI</c> is the
    /// de-facto env var for "no human at this terminal" and every major provider sets it.
    /// </para>
    /// </summary>
    public static bool IsPlain(bool plainFlag) =>
        plainFlag
        || Console.IsOutputRedirected
        || Environment.GetEnvironmentVariable("NO_COLOR") is { Length: > 0 }
        || Environment.GetEnvironmentVariable("CI") is { Length: > 0 }
        || !XenoAtom.Terminal.Terminal.IsInteractive;

    /// <summary>Invoked when the UI itself observes a Ctrl-C (the live dashboard's raw-mode
    /// input can swallow the SIGINT and deliver it as a key event instead). Set by the
    /// orchestrator before <see cref="CatalogReady"/>.</summary>
    public Action? AbortRequested
    {
        get; set;
    }

    // Catalog is ready; the sweep pipeline is about to start. Live mode starts its region here.
    public abstract void CatalogReady(
        string target,
        int total,
        int sourceMapped,
        string scope,
        int warm,
        int cold,
        int workers);
    /// <summary>The catalog <see cref="CatalogReady"/> counted, mutant by mutant, for a UI that draws each one (the
    /// window, docs/run-gui). Right after <see cref="CatalogReady"/>.</summary>
    public virtual void Catalog(IReadOnlyList<Mutant> catalog)
    {
    }

    /// <summary>A suite's coverage pass has routed its mutants: <paramref name="uncovered"/> no test reached, and
    /// <paramref name="covering"/> counts each reached mutant's covering tests. Once per suite, before its sweep.
    /// </summary>
    public virtual void CoverageKnown(IReadOnlyCollection<int> uncovered, IReadOnlyDictionary<int, int> covering)
    {
    }

    /// <summary>Whether anything reads <see cref="CoverageKnown"/>: only the window's feed does, so a run without one
    /// doesn't build its lists.</summary>
    public virtual bool WantsCoverage => false;

    /// <summary>The run's final verdicts, settled: what the report is made of. Just before <see cref="Summary"/>.
    /// </summary>
    public virtual void Verdicts(RunOutcome outcome)
    {
    }

    public abstract void BaselineStarted();
    /// <summary>Coverage-pass heartbeat: <paramref name="done"/> tests completed so far
    /// (<paramref name="total"/> is 0 when the host can't know it up front, e.g. MTP).</summary>
    public abstract void BaselineProgress(int done, int total);
    /// <param name="cases">The test cases the host ran, the unit <see cref="BaselineProgress"/> counts in
    /// (0 when the host can't count them up front); <paramref name="passed"/> counts results.</param>
    public abstract void BaselineResult(bool green, int passed, int failed, int cases);

    /// <summary>What a green baseline says it ran: test cases, the unit its progress line counted in and the later
    /// lines use ("843 measured cases"). A host that reports a result per theory row (VSTest, when the rows aren't
    /// discovered one by one) passes more results than cases, and a skipped case passes none, so the result count
    /// follows when it differs (#574: FluentValidation counted to 843, then said "894 tests").</summary>
    internal static string BaselineCount(int passed, int cases) =>
        cases <= 0 || cases == passed ? $"{passed} tests" : $"{cases} tests, {passed} passing results";
    /// <summary>Occasional informational line (budget guard armed, …).</summary>
    public abstract void Note(string line);
    /// <summary>A run with several suites (ADR 0002) starts <paramref name="suite"/>'s coverage pass, the
    /// <paramref name="index"/>th of <paramref name="count"/>: what follows, up to the next suite, is its.</summary>
    public virtual void SuiteCovering(string suite, int index, int count) =>
        Note($"  suite     : {index + 1}/{count} {suite} — coverage pass");
    /// <summary>A run with several suites starts <paramref name="suite"/>'s sweep. Its
    /// <see cref="SweepStarted"/> follows, and counts from zero: each suite's sweep is its own.</summary>
    public virtual void SuiteSweeping(string suite, int index, int count) =>
        Note($"  suite     : {index + 1}/{count} {suite} — sweep");
    /// <summary>The coverage pass is done and the second unmutated pass (the recheck) starts; its progress
    /// arrives through <see cref="BaselineProgress"/> like the first pass's. <paramref name="line"/> is what a
    /// line-oriented UI prints for it.</summary>
    public virtual void RecheckStarted(string line) => Note(line);
    /// <summary>A cold mutant whose fresh-worker try (<see cref="ColdStarted"/>) didn't settle it starts its
    /// full-suite run, and with it the hard-kill clock. Display only: nothing counts it.</summary>
    public virtual void ColdSuiteStarted(Mutant m)
    {
    }
    /// <param name="coldHardKillMs">Wall time at which an individual cold one-shot gets killed. Shown
    /// as the denominator of each in-flight cold mutant's clock, so a long wait has a visible end
    /// (<see cref="ColdBudget"/>).</param>
    /// <param name="eta">The sweep's time-left estimate, which the UI feeds the sweep's events and shows (#573).</param>
    public abstract void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs, SweepEta eta);
    public abstract void WarmStarted(int lane, Mutant m);
    /// <param name="status">The verdict the lane just recorded — passed in because the UI reads
    /// the ledger's answer, never the mutant (which carries no verdict state).</param>
    public abstract void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill);

    /// <summary>What a finished warm run adds to the live timeout and hard-kill tallies: nothing when it was held for
    /// the alone re-score (<see cref="MutantStatus.Pending"/>, #858/#854), which sends no live updates, so a reading
    /// alone that survives can't leave it on the tile.</summary>
    internal static (bool Timeout, bool HardKill) Tallied(MutantStatus status, bool coopTimeout, bool hardKill) =>
        status == MutantStatus.Pending ? (false, false) : (coopTimeout, hardKill);
    /// <summary>A timeout verdict is being WITHDRAWN: the lane recycled its worker on a burst of
    /// timeouts across distinct mutants, and this one goes back in the queue to be re-scored once
    /// in a fresh process (#297). Undoes the <see cref="WarmFinished"/> that already counted it,
    /// so a requeued mutant is tallied once — not twice, and never past the denominator.
    /// <paramref name="coopTimeout"/>: it was counted as a cooperative timeout; a deadline guard's kill beside other
    /// lanes (#854) is requeued too, counted Pending.</summary>
    public abstract void WarmRequeued(int lane, Mutant m, bool coopTimeout = true);
    public abstract void Respawn(int lane);
    /// <summary>A warm-first mutant got through its named tests and joins the cold phase mid-sweep
    /// (#387), so the cold total grows. Its <see cref="WarmFinished"/> counted the warm half.</summary>
    public abstract void ColdQueued(Mutant m);
    public abstract void ColdStarted(Mutant m);
    public abstract void ColdFinished(Mutant m, MutantStatus status);
    /// <summary>All warm workers drained (cold may still be running).</summary>
    public abstract void WarmPhaseDone();
    /// <summary>Sweep fully done; live mode stops its region (keeping the final frame).</summary>
    public abstract Task SweepDone();
    /// <summary>The structured end-of-run summary (score, outcomes, phases, workers).
    /// Each UI renders it its own way: colored ledger live, plain text piped.</summary>
    public abstract void Summary(RunSummary summary);
    /// <summary>Report-tail line (summary, survivors). May be multi-line.</summary>
    public abstract void Report(string text);
    /// <summary>Stop any live rendering NOW — called before error output on early-exit paths.</summary>
    public abstract Task StopAsync();

    /// <summary>Where a mutant lives, for display: the source position when the mutant maps back to
    /// one, else its IL-ish location.</summary>
    protected static string Location(Mutant m) => m.Source?.Where ?? m.Location;

    public async ValueTask DisposeAsync() => await StopAsync();
}

/// <summary>Today's output, unchanged: plain lines + a 5s heartbeat to stderr while the sweep runs —
/// warm counters first, then the cold tail (which is the longest silence a run has).</summary>
public sealed class PlainRunUi : RunUi
{
    private readonly Stopwatch _sweepSw = new();
    private CancellationTokenSource? _heartbeat;
    private Task? _heartbeatTask;
    private int _warmTotal, _done, _coopTimeouts, _hardKills, _respawns;
    private int _coldTotal, _coldDone, _coldHardKillMs;
    private volatile bool _warmDone;
    private SweepEta? _eta;
    /// <summary>In-flight cold one-shots, keyed by mutant id — read by the heartbeat thread while the
    /// cold tasks add and remove, hence concurrent.</summary>
    private readonly ConcurrentDictionary<int, (string Where, long StartTick)> _coldInFlight = new();

    public override void CatalogReady(
        string target,
        int total,
        int sourceMapped,
        string scope,
        int warm,
        int cold,
        int workers) =>
        Console.WriteLine(
            $"mutato: {total} mutants ({sourceMapped} source-mapped) in {scope} — {warm} warm, {cold} cold(.cctor), {workers} workers");

    private readonly Stopwatch _baselineSw = new();
    private long _baselineLastBeat;

    public override void BaselineStarted()
    {
        // Restarted: a run with several suites has a coverage pass for each (ADR 0002).
        _baselineSw.Restart();
        _baselineLastBeat = Environment.TickCount64; // first beat after a full 5s, not instantly
    }

    public override void BaselineProgress(int done, int total)
    {
        // Same 5s cadence as the warm-phase heartbeat, same stream (stderr).
        var now = Environment.TickCount64;
        var seen = Volatile.Read(ref _baselineLastBeat);
        if (now - seen >= 5000 && Interlocked.CompareExchange(ref _baselineLastBeat, now, seen) == seen)
        {
            Console.Error.WriteLine(
                $"  … baseline {done}{(total > 0 ? $"/{total}" : "")} tests  ({_baselineSw.Elapsed.TotalSeconds:F0}s)");
        }
    }

    public override void BaselineResult(bool green, int passed, int failed, int cases) =>
        Console.WriteLine(green
            ? $"  baseline green ({BaselineCount(passed, cases)})"
            : passed == 0 && failed == 0
                ? "  ! baseline ran NO tests"
                : $"  ! baseline NOT green: {passed} passed, {failed} failed");

    public override void Note(string line) => Console.WriteLine(line);

    public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs, SweepEta eta)
    {
        _eta = eta;
        _warmTotal = warmCovered;
        _coldTotal = coldCount;
        _coldHardKillMs = coldHardKillMs;
        // From zero: a run with several suites sweeps each in turn (ADR 0002), and a heartbeat counts its own.
        _done = _coopTimeouts = _hardKills = _respawns = _coldDone = 0;
        _warmDone = false;
        _coldInFlight.Clear();
        _sweepSw.Restart();
        _heartbeat = new CancellationTokenSource();
        var ct = _heartbeat.Token;
        _heartbeatTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(5000, ct);
                }
                catch
                {
                    break;
                }
                Console.Error.WriteLine(_warmDone ? ColdBeat() : WarmBeat());
            }
        });
    }

    private string WarmBeat() =>
        $"  … {Volatile.Read(ref _done)}/{_warmTotal} mutants  ({_sweepSw.Elapsed.TotalSeconds:F0}s{Left()}, {_coopTimeouts} coop-timeout, {_hardKills} hard-kill, {_respawns} respawn)";

    /// <summary>", ~12m left", ", 4786 queued, ~7m by prediction" while the recent pace doesn't bear the estimate out
    /// (#610), or nothing while there's no rate to read.</summary>
    private string Left() =>
        _eta?.Read(_sweepSw.Elapsed.TotalMilliseconds) is { } left ? $", {SweepEta.Describe(left)}" : "";

    /// <summary>Once the warm lanes drain, the only thing left is N full-suite subprocesses. Name the
    /// ones still running and clock each against the wall it will be killed at: "2 to go" with no
    /// further output is indistinguishable from a hang — which is how a working Polly run stuck at
    /// 379/381 for two minutes got reported.</summary>
    private string ColdBeat()
    {
        if (_eta?.Pass is { } pass)
        {
            // The cold runs are over, and a pass after them is what the run waits on (#772).
            return $"  … {pass.What} {pass.Done}/{pass.Count} done  ({_sweepSw.Elapsed.TotalSeconds:F0}s{Left()})";
        }

        var running = _coldInFlight.Values.OrderBy(v => v.StartTick).ToList();
        var line = $"  … cold {Volatile.Read(ref _coldDone)}/{_coldTotal} done";
        if (running.Count > 0)
        {
            var now = Environment.TickCount64;
            var named = string.Join(", ", running.Take(3).Select(v =>
                $"{v.Where} ({(now - v.StartTick) / 1000}s/{_coldHardKillMs / 1000}s)"));
            line += $", {running.Count} running: {named}" + (running.Count > 3 ? ", …" : "");
        }

        return $"{line}  ({_sweepSw.Elapsed.TotalSeconds:F0}s{Left()})";
    }

    public override void WarmStarted(int lane, Mutant m)
    {
    }

    public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill)
    {
        Interlocked.Increment(ref _done);
        _eta?.WarmFinished(m.Id, lane, _sweepSw.Elapsed.TotalMilliseconds);
        (coopTimeout, hardKill) = Tallied(status, coopTimeout, hardKill);
        if (coopTimeout)
        {
            Interlocked.Increment(ref _coopTimeouts);
        }

        if (hardKill)
        {
            Interlocked.Increment(ref _hardKills);
        }
    }

    // A coop-timeout's requeue unwinds both counters; a deadline guard's kill was counted Pending, so only one.
    public override void WarmRequeued(int lane, Mutant m, bool coopTimeout = true)
    {
        Interlocked.Decrement(ref _done);
        if (coopTimeout)
        {
            Interlocked.Decrement(ref _coopTimeouts);
        }

        _eta?.WarmRequeued(m.Id);
    }

    public override void Respawn(int lane) => Interlocked.Increment(ref _respawns);

    public override void ColdQueued(Mutant m)
    {
        Interlocked.Increment(ref _coldTotal);
        _eta?.ColdQueued();
    }

    public override void ColdStarted(Mutant m)
    {
        _coldInFlight[m.Id] = (Location(m), Environment.TickCount64);
        _eta?.ColdStarted(m.Id, _sweepSw.Elapsed.TotalMilliseconds);
    }

    public override void ColdFinished(Mutant m, MutantStatus status)
    {
        _coldInFlight.TryRemove(m.Id, out _);
        Interlocked.Increment(ref _coldDone);
        _eta?.ColdFinished(m.Id, _sweepSw.Elapsed.TotalMilliseconds);
    }

    public override void WarmPhaseDone()
    {
        _eta?.WarmPhaseDone(_sweepSw.Elapsed.TotalMilliseconds);
        _warmDone = true;
        // Keep beating while cold subprocesses are still out there — that tail can outlast the whole
        // warm phase. With none, there is nothing left to say, so stop as it always did.
        if (_coldTotal == 0)
        {
            _heartbeat?.Cancel();
        }
    }

    public override async Task SweepDone() => await StopAsync();

    public override void Summary(RunSummary summary)
    {
        foreach (var line in SummaryRenderer.Render(summary, color: false))
        {
            Console.WriteLine(line);
        }
    }

    public override void Report(string text) => Console.WriteLine(text);

    public override async Task StopAsync()
    {
        _heartbeat?.Cancel();
        if (_heartbeatTask is { } t)
        {
            try
            {
                await t;
            }
            catch { }
        }
        _heartbeatTask = null;
    }
}

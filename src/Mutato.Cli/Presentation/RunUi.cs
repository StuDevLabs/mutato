using System.Collections.Concurrent;
using Mutato.Cli.Model;
using Mutato.Cli.Records;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Presentation;

/// <summary>
/// The orchestrator's presentation boundary: the run reports structured
/// events; a UI decides how to show them. Two implementations — PlainRunUi
/// keeps line-oriented output stable for piped/CI logs, and
/// LiveRunUi renders an inline live dashboard on an interactive terminal.
/// Everything before the mutant catalog (config, discovery, build) still
/// prints plain lines in both modes; those land in scrollback above the live
/// region, which spans baseline → warm/cold sweep and stops (keeping its final
/// frame) before the report tail.
/// </summary>
internal abstract class RunUi : IAsyncDisposable
{
    /// <summary>Live on an interactive terminal unless opted out (--plain / NO_COLOR).</summary>
    public static RunUi Create(bool plainFlag, TimeProvider time)
    {
        RunUi ui = IsPlain(plainFlag) ? new PlainRunUi(time) : new LiveRunUi(time);
        // The window (--gui) and its recorded feed (--gui-feed) hear every event, and change none of the output.
        if (GuiSession.Current is { } gui)
        {
            ui = new GuiRunUi(ui, gui);
        }
        // A detached run keeps its status file current from the same events.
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
    /// follows when it differs.</summary>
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
    /// <summary>The coverage pass is done and the second unmutated pass (the recheck) starts. When
    /// <paramref name="overlapped"/> is false, its progress arrives through <see cref="BaselineProgress"/> like the
    /// first pass's; when true, it runs beside the sweep and ends with <see cref="RecheckFinished"/>.
    /// <paramref name="line"/> is what a line-oriented UI prints for it.</summary>
    public virtual void RecheckStarted(string line, bool overlapped = false) => Note(line);
    /// <summary>An overlapped second unmutated pass has finished.</summary>
    public virtual void RecheckFinished()
    {
    }
    /// <summary>A cold mutant whose fresh-worker try (<see cref="ColdStarted"/>) didn't settle it starts its
    /// full-suite run, and with it the hard-kill clock. Display only: nothing counts it.</summary>
    public virtual void ColdSuiteStarted(Mutant m)
    {
    }
    /// <param name="coldHardKillMs">Wall time at which an individual cold one-shot gets killed. Shown
    /// as the denominator of each in-flight cold mutant's clock, so a long wait has a visible end
    /// (<see cref="ColdBudget"/>).</param>
    /// <param name="eta">The sweep's time-left estimate, which the UI feeds the sweep's events and shows.</param>
    public abstract void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs, SweepEta eta);
    public abstract void WarmStarted(int lane, Mutant m);
    /// <param name="status">The verdict the lane just recorded — passed in because the UI reads
    /// the ledger's answer, never the mutant (which carries no verdict state).</param>
    /// <param name="guardKill">Killed by a deadline guard stopping a wait: a timeout by another name.</param>
    public abstract void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
        bool guardKill);

    /// <summary>What a finished warm run adds to the live timeout, hard-kill and guard-kill tallies: nothing when it was held for
    /// the alone re-score (<see cref="MutantStatus.Pending"/>), which sends no live updates, so a reading
    /// alone that survives can't leave it on the tile.</summary>
    internal static (bool Timeout, bool HardKill, bool GuardKill) Tallied(MutantStatus status, bool coopTimeout,
        bool hardKill, bool guardKill) =>
        status == MutantStatus.Pending ? (false, false, false) : (coopTimeout, hardKill, guardKill);
    /// <summary>A timeout verdict is being WITHDRAWN: the lane recycled its worker on a burst of
    /// timeouts across distinct mutants, and this one goes back in the queue to be re-scored once
    /// in a fresh process. Undoes the <see cref="WarmFinished"/> that already counted it,
    /// so a requeued mutant is tallied once — not twice, and never past the denominator.</summary>
    public abstract void WarmRequeued(int lane, Mutant m);
    public abstract void Respawn(int lane);
    /// <summary>A warm-first mutant got through its named tests and joins the cold phase mid-sweep, so the cold
    /// total grows. Its <see cref="WarmFinished"/> counted the warm half.</summary>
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
    /// <summary>A GitHub Actions workflow command. The runner reads it from standard output as a whole line and doesn't
    /// show it, so it goes there as it is in every UI, never into a card or a window's notes.</summary>
    public void WorkflowCommand(string command) => Console.Out.WriteLine(command);
    /// <summary>Stop any live rendering NOW — called before error output on early-exit paths.</summary>
    public abstract Task StopAsync();

    /// <summary>Where a mutant lives, for display: the source position when the mutant maps back to
    /// one, else its IL-ish location.</summary>
    protected static string Location(Mutant m) => m.Source?.Where ?? m.Location;

    public async ValueTask DisposeAsync() => await StopAsync();
}

/// <summary>Plain lines + a 5s heartbeat to stderr while the sweep runs —
/// warm counters first, then the cold tail (which is the longest silence a run has).</summary>
internal sealed class PlainRunUi(TimeProvider time) : RunUi
{
    private long _sweepBegan = time.GetTimestamp();
    private CancellationTokenSource? _heartbeat;
    private Task? _heartbeatTask;
    private int _warmTotal, _done, _coopTimeouts, _hardKills, _guardKills, _respawns;
    private int _coldTotal, _coldDone, _coldHardKillMs;
    private volatile bool _warmDone;
    private SweepEta? _eta;
    /// <summary>In-flight cold one-shots, keyed by mutant id — read by the heartbeat thread while the
    /// cold tasks add and remove, hence concurrent.</summary>
    private readonly ConcurrentDictionary<int, (string Where, long StartTick)> _coldInFlight = new();

    /// <summary>How often the heartbeat line is written while the sweep runs.</summary>
    internal static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(5);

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

    private long _baselineBegan = time.GetTimestamp();
    private long _baselineLastBeat;

    public override void BaselineStarted()
    {
        // Restarted: a run with several suites has a coverage pass for each (ADR 0002).
        _baselineBegan = time.GetTimestamp();
        _baselineLastBeat = Clock.NowMs(time); // first beat after a full 5s, not instantly
    }

    public override void BaselineProgress(int done, int total)
    {
        // Same 5s cadence as the warm-phase heartbeat, same stream (stderr).
        var now = Clock.NowMs(time);
        var seen = Volatile.Read(ref _baselineLastBeat);
        if (now - seen >= 5000 && Interlocked.CompareExchange(ref _baselineLastBeat, now, seen) == seen)
        {
            Console.Error.WriteLine(
                $"  … baseline {done}{(total > 0 ? $"/{total}" : "")} tests  ({time.GetElapsedTime(_baselineBegan).TotalSeconds:F0}s)");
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
        _done = _coopTimeouts = _hardKills = _guardKills = _respawns = _coldDone = 0;
        _warmDone = false;
        _coldInFlight.Clear();
        _sweepBegan = time.GetTimestamp();
        _heartbeat = new CancellationTokenSource();
        var ct = _heartbeat.Token;
        _heartbeatTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(HeartbeatEvery, time, ct);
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
        $"  … {Volatile.Read(ref _done)}/{_warmTotal} mutants  ({time.GetElapsedTime(_sweepBegan).TotalSeconds:F0}s{Left()}, {_coopTimeouts} coop-timeout, {_hardKills} hard-kill, {_guardKills} guard-kill, {_respawns} respawn)";

    /// <summary>", ~12m left", ", 4786 queued, ~7m by prediction" while the recent pace doesn't bear the estimate out,
    /// or nothing while there's no rate to read.</summary>
    private string Left() =>
        _eta?.Read(time.GetElapsedTime(_sweepBegan).TotalMilliseconds) is { } left ? $", {SweepEta.Describe(left)}" : "";

    /// <summary>Once the warm lanes drain, the only thing left is N full-suite subprocesses. Name the
    /// ones still running and clock each against the wall it will be killed at: "2 to go" with no
    /// further output is indistinguishable from a hang.</summary>
    private string ColdBeat()
    {
        if (_eta?.Pass is { } pass)
        {
            // The cold runs are over, and a pass after them is what the run waits on.
            return $"  … {pass.What} {pass.Done}/{pass.Count} done  ({time.GetElapsedTime(_sweepBegan).TotalSeconds:F0}s{Left()})";
        }

        var running = _coldInFlight.Values.OrderBy(v => v.StartTick).ToList();
        var line = $"  … cold {Volatile.Read(ref _coldDone)}/{_coldTotal} done";
        if (running.Count > 0)
        {
            var now = Clock.NowMs(time);
            var named = string.Join(", ", running.Take(3).Select(v =>
                $"{v.Where} ({(now - v.StartTick) / 1000}s/{_coldHardKillMs / 1000}s)"));
            line += $", {running.Count} running: {named}" + (running.Count > 3 ? ", …" : "");
        }

        return $"{line}  ({time.GetElapsedTime(_sweepBegan).TotalSeconds:F0}s{Left()})";
    }

    public override void WarmStarted(int lane, Mutant m) =>
        _eta?.WarmStarted(m.Id, lane, time.GetElapsedTime(_sweepBegan).TotalMilliseconds);

    public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
        bool guardKill)
    {
        Interlocked.Increment(ref _done);
        _eta?.WarmFinished(m.Id, lane, status == MutantStatus.Survived,
            time.GetElapsedTime(_sweepBegan).TotalMilliseconds);
        (coopTimeout, hardKill, guardKill) = Tallied(status, coopTimeout, hardKill, guardKill);
        if (coopTimeout)
        {
            Interlocked.Increment(ref _coopTimeouts);
        }

        if (hardKill)
        {
            Interlocked.Increment(ref _hardKills);
        }

        if (guardKill)
        {
            Interlocked.Increment(ref _guardKills);
        }
    }

    // Every requeue was a coop-timeout when it was counted, so both counters unwind.
    public override void WarmRequeued(int lane, Mutant m)
    {
        Interlocked.Decrement(ref _done);
        Interlocked.Decrement(ref _coopTimeouts);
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
        _coldInFlight[m.Id] = (Location(m), Clock.NowMs(time));
        _eta?.ColdStarted(m.Id, time.GetElapsedTime(_sweepBegan).TotalMilliseconds);
    }

    public override void ColdFinished(Mutant m, MutantStatus status)
    {
        _coldInFlight.TryRemove(m.Id, out _);
        Interlocked.Increment(ref _coldDone);
        _eta?.ColdFinished(m.Id, time.GetElapsedTime(_sweepBegan).TotalMilliseconds);
    }

    public override void WarmPhaseDone()
    {
        _eta?.WarmPhaseDone(time.GetElapsedTime(_sweepBegan).TotalMilliseconds);
        _warmDone = true;
        // Keep beating while cold subprocesses are still out there — that tail can outlast the whole
        // warm phase. With none, there is nothing left to say, so stop.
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

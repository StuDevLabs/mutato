using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

// The report tail: rendering only. The verdict arithmetic lives in RunOutcome (computed by
// the ledger's snapshot, unit-tested in Cli.Tests), and all four sinks — the stdout summary,
// the HTML report, the Stryker JSON and the MUTATE_TIMING TSV — consume that one outcome, so
// they cannot disagree. Returns the process exit code — see ExitCodes: survivors alone exit
// 0; only a score below thresholds.break exits 2.
internal static class RunReport
{
    public static int Write(RunUi ui, RunOutcome outcome, ReportContext ctx)
    {
        var (plan, sweep, t) = (ctx.Plan, ctx.Sweep, ctx.Times);
        ui.Report("");
        if (ctx.Aborted)
        {
            ui.Report(
                $"  ! run aborted — partial results below; {outcome.Pending} of {outcome.Scored} mutants were never scored");
        }
        else if (outcome.Pending > 0)
        {
            ui.Report(
                $"  ! {outcome.Pending} of {outcome.Scored} mutants were never scored, so the score leaves them out");
        }
        // The HTML report is the default artifact (.mutato/reports/mutation-report.html
        // unless --html points elsewhere; --no-html opts out). With it on, per-mutant
        // detail (survivor diffs, the hard-kill tail) moves off stdout — the report is
        // where mutants are read; --no-html keeps the full dumps (CI logs with no
        // artifact store). Nothing is created on disk until the report is written below.
        var htmlPath = plan.NoHtml
            ? null
            : plan.Html ?? RunReporter.Current?.DefaultHtmlReport
                ?? MutatoDir.DefaultHtmlReportPath(Directory.GetCurrentDirectory());
        // Every suite's scan (ADR 0002): the suite is idempotent only if each that ran its second pass is, and the trust
        // banner speaks for the scan that has the most to say.
        var scans = ctx.FirstTouches ?? [ctx.FirstTouch];
        var ranScans = scans.Where(f => f.Ran && !f.Unsupported).ToList();
        // A leak that spreads speaks over one confined to a class or two.
        var failing = ranScans.Where(f => !f.Idempotent).ToList();
        var trustScan = failing.FirstOrDefault(f => f.Leak is null)
            ?? failing.FirstOrDefault()
            ?? scans.FirstOrDefault(f => f.Remembered is not null)
            ?? scans[0];
        ui.Verdicts(outcome);
        var grouped = MutantIdioms.Groups(outcome.Survivors, ctx.TargetOf);
        var summary = new RunSummary(
            Scored: outcome.Scored, Killed: outcome.Killed, TimeoutCoop: sweep.Runs.TimeoutKilled, TimeoutHard: sweep.Runs.CrashKilled,
            Survived: outcome.Survived, NoCoverage: outcome.NoCoverage,
            Score: outcome.Score, ThresholdBreak: plan.ThresholdBreak, ThresholdHigh: plan.Config.Thresholds?.High,
            Workers: Math.Max(plan.Workers, sweep.Runs.LanesMax), Respawns: sweep.Runs.Respawns, WarmCovered: ctx.WarmCovered.Count,
            MsPerMutant: ctx.WarmCovered.Count > sweep.Runs.CrashKilled
                ? sweep.Runs.WarmMs / Math.Max(1, ctx.WarmCovered.Count - sweep.Runs.CrashKilled)
                : 0,
            Cold: ctx.ColdCount,
            BuildS: t.Build.TotalSeconds, CoverageS: (t.Coverage - t.Build).TotalSeconds,
            WarmS: (t.Warm - t.Coverage).TotalSeconds,
            ColdS: ctx.ColdCount > 0 ? Math.Max(0, (t.Total - t.Warm - t.Audit - t.Recheck).TotalSeconds) : 0,
            TotalS: t.Total.TotalSeconds,
            HardUnguarded: sweep.HardKills.Count(h => h.Ceiling == 0), HardGuarded: sweep.HardKills.Count(
                h => h.Ceiling > 0),
            DataKilled: outcome.DataKilled, DataDenom: outcome.DataDenom,
            AuditS: t.Audit.TotalSeconds, AuditSampled: ctx.Audit?.Sampled ?? 0, AuditDiverged: ctx.Audit?.Divergences.Count ?? 0,
            AuditFlaky: ctx.Audit?.Flaky.Count ?? 0,
            SuiteIdempotent: ranScans.Count > 0 ? ranScans.All(f => f.Idempotent) : null,
            FirstTouchFound: scans.Sum(f => f.Found), FirstTouchRerouted: scans.Sum(f => f.Rerouted),
            CandidatesCollected: ctx.Recovery?.Collected ?? 0, CandidatesKept: ctx.Recovery?.Kept ?? 0,
            CandidateFilesReverted: ctx.Recovery?.RevertedFiles ?? 0,
            HtmlPath: htmlPath is { } h
                ? Path.GetRelativePath(Directory.GetCurrentDirectory(), h) is { } rel && !rel.StartsWith(
                    "..",
                    StringComparison.Ordinal) ? rel : h
                : null,
            Aborted: ctx.Aborted,
            Untested: outcome.UntestedByFile(),
            FluentGrouped: grouped.Where(g => MutantIdioms.RepeatedCallee(g.Key.Idiom) is null).Sum(g => g.Count()),
            TableGrouped: grouped.Where(g => MutantIdioms.RepeatedCallee(g.Key.Idiom) is not null).Sum(g => g.Count()),
            RecheckSkippedS: ctx.RecheckSkippedS,
            Unverified: outcome.Unverified,
            Unconfirmed: outcome.Unconfirmed,
            UnconfirmedByUnstable: outcome.UnconfirmedByUnstable,
            Leak: failing is [{ Leak: { } leak }] ? leak : null,
            SystemicHardKills: sweep.Runs.SystemicHardKills,
            Alone: sweep.Alone,
            Unstable: sweep.Unstable,
            TimeoutGuard: sweep.Runs.GuardKilled,
            Diff: DiffScope.Of(plan),
            RecheckS: t.Recheck.TotalSeconds);
        ui.Summary(summary);
        if (ctx.Audit is { Clean: false } bad)
        {
            // Name the mutants. "Some verdicts are unreliable" is not actionable; "these ones flipped,
            // and here is the code they sit in" points straight at the shared state doing it — the
            // divergences cluster in whatever type caches at first touch.
            ui.Report("");
            ui.Report(
                $"  ! isolation audit: {bad.Divergences.Count} of {bad.Sampled} re-decided mutants changed verdict between passes.");
            ui.Report(
                "    Only the execution order changed, so these verdicts are not reproducible. Causes seen so far:");
            ui.Report("      · state in the code under test (or a dependency) that outlives one mutant — a cache, a");
            ui.Report("        singleton, a Lazy<T> populated at first touch (see the CSLA case in the doc below);");
            ui.Report("      · genuinely concurrent code whose outcome races (Polly.Core's pooled CompareExchange);");
            ui.Report("      · a test whose input is random, so the mutant is only sometimes observable.");
            ui.Report(
                "    Only the first is mutato's to fix; the other two are properties of the suite. Either way the");
            ui.Report("    verdict below is a coin flip, so treat it as unknown rather than as evidence:");
            foreach (var d in bad.Divergences.OrderBy(d => d.Mutant.Location).Take(20))
            {
                // A recheck after the audit (a shared failure, a snapshot file) can re-decide a mutant it sampled.
                var reported = outcome.StatusOf(d.Mutant);
                ui.Report(
                    $"      #{d.Mutant.Id,-5} {d.Mutant.Location,-32} {d.First} → {d.Second}   ({d.Mutant.Operator})"
                    + (reported != d.First ? $"   reported {reported}: re-decided after the audit" : ""));
            }
            if (bad.Divergences.Count > 20)
            {
                ui.Report($"      … and {bad.Divergences.Count - 20} more");
            }
            ui.Report(
                "    The audit observes, it does not re-score: reported verdicts are the first pass's, unless a recheck after it "
                + "re-decided one, as marked.");
            ui.Report("    See docs/REALWORLD-CSLA-ISOLATION.md for the mechanisms and the mitigations.");
        }
        if (ctx.Audit is { Flaky.Count: > 0 } fl)
        {
            // Separate voice on purpose: these flipped because their verdict was INFERRED from a
            // budget rather than observed from a test, so they say nothing about leaked state. Still
            // worth naming — a mutant parked on its budget boundary makes the score wobble run to
            // run, which is a timeout-tuning problem (or a real hang worth a cooperative hook).
            ui.Report("");
            ui.Report(
                $"  note      : {fl.Flaky.Count} audited mutant(s) flipped on timing, not isolation — verdict inferred from a budget, not observed:");
            foreach (var d in fl.Flaky.OrderBy(d => d.Mutant.Location).Take(10))
            {
                ui.Report(
                    $"      #{d.Mutant.Id,-5} {d.Mutant.Location,-32} {d.First} → {d.Second}   ({d.InferredReason})");
            }
        }
        if (sweep.Runs.Requeued > 0)
        {
            // Passed-count gate: would-be survivors whose covering tests under-ran the coverage set
            // (test-id drift). Each was re-checked once; those still short were scored Killed,
            // not Survived. Surfaced so a systematic drift is visible, not a silent score shift.
            ui.Report(
                $"  note      : {sweep.Runs.Requeued} would-be survivor(s) re-checked (covering tests under-ran); {sweep.Runs.UnderRanKilled} still short → scored Killed, not Survived (possible test-id drift)");
        }
        // The drift watch fired. Said out loud because a silently-absorbed slowdown inflates
        // the score — and because these counters
        // are the surface the CI guard asserts stay at zero. Two lines, not one, because the two
        // halves fire independently: requeue-once is unconditional on a coop-timeout, so a
        // squeeze produces requeues with no recycle at all.
        var rec = ctx.Sweep.Runs.Recycles;
        if (rec.Drift + rec.Burst > 0)
        {
            ui.Report($"  note      : drift watch recycled {rec.Drift + rec.Burst} warm worker(s) mid-sweep "
                + $"({rec.Drift} on sustained rerun drift, {rec.Burst} on a burst of timeouts across distinct mutants). "
                + "No budget was moved.");
        }

        if (rec.Requeued > 0)
        {
            ui.Report($"  note      : {rec.Requeued} timed-out mutant(s) re-scored once later in the sweep; "
                + $"{AloneRescore.AfterRequeue}. No budget was moved.");
        }
        // The totals behind the one live note above. The band this covers is the QUIET one —
        // a run can pile up ten thousand failed binds without the drift watch's 500 ms tolerance
        // ever clearing, which is precisely the case CI has a guard for.
        if (ctx.Binds is { Workers: > 0 } binds)
        {
            ui.Report($"  note      : {binds.Workers} warm worker(s) repeatedly failed to bind an assembly "
                + $"(worst: {binds.WorstName}, at least {binds.WorstCount:N0} times). Nothing caches a failed bind, so this "
                + "costs wall time and, at scale, fabricated timeout kills. Usually a version skew — no "
                + "verdict was changed and no worker was recycled on this account.");
        }
        if (ctx.Cold.Stalled > 0 || ctx.Cold.Deadline > 0)
        {
            // Same verdict as any other cold kill, different fact. A stall means the suite went
            // silent — no test failed, nothing completed — which is a mutant hanging where the woven
            // checkpoints cannot reach it, and worth knowing about rather than filing under "killed".
            var parts = new List<string>();
            if (ctx.Cold.Stalled > 0)
            {
                parts.Add($"{ctx.Cold.Stalled} stalled (no test completed inside the stall window)");
            }
            if (ctx.Cold.Deadline > 0)
            {
                parts.Add($"{ctx.Cold.Deadline} ran past the cold deadline");
            }
            ui.Report(
                $"  note      : {string.Join(", ", parts)} → scored Killed on an inferred verdict, not an observed failure");
        }
        if (!ctx.Aborted && ctx.WarmFirst is { Count: > 0 } warmFirst)
        {
            ui.Report(ctx.TypeInitFirst == 0
                ? $"  note      : {warmFirst.Count} mutant(s) also hit outside any test ran warm first: "
                    + $"{warmFirst.Count - ctx.Sweep.Runs.ColdConfirmations} killed there, "
                    + $"{ctx.Sweep.Runs.ColdConfirmations} went on to a cold full-suite run, the only thing that replays what ran "
                    + $"outside a test ({ctx.Sweep.Runs.WarmFirstRechecks} kill(s) read twice in a fresh worker)."
                // The type-initializer ones: a warm kill stands, and only the cold run runs every test that
                // reads what the initializer built.
                : $"  note      : {warmFirst.Count} mutant(s) also hit outside any test or run under a type initializer "
                    + $"({ctx.TypeInitFirst}) ran warm first: {warmFirst.Count - ctx.Sweep.Runs.ColdConfirmations} killed there, "
                    + $"{ctx.Sweep.Runs.ColdConfirmations} went on to a cold full-suite run, the only thing that replays what ran "
                    + $"outside a test or every test that reads what an initializer built ({ctx.Sweep.Runs.WarmFirstRechecks} "
                    + "kill(s) read twice in a fresh worker).");
        }
        if (ctx.Cold.CountConfirmed > 0)
        {
            ui.Report($"  note      : {ctx.Cold.CountConfirmed} cold run(s) came back green under fail-fast and passed as many "
                + "tests as the baseline, failing none, so they were called survivors without a re-run.");
        }
        if (!ctx.Aborted && ctx.OffFlow is { Count: > 0 } offFlow)
        {
            ui.Report(OffFlowNote(offFlow.Count, ctx.Sweep.Runs));
        }
        if (ctx.Cold.BailRechecks > 0)
        {
            var why = string.Join("; ", ctx.Cold.BailRecheckReasons.OrderByDescending(r => r.Value).ThenBy(r => r.Key)
                .Select(r => $"{r.Value}× {r.Key}"));
            ui.Report($"  note      : {ctx.Cold.BailRechecks} cold run(s) came back green under fail-fast and were re-run "
                + $"without it before being called survivors ({why}) — without a full count, a "
                + "green exit doesn't show that every test ran. Kills were not re-run; a bail cannot invent a failure.");
        }

        if (sweep.HardKills.Count > 0 && htmlPath is null)
        {
            ui.Report($"  hard-kill tail: {sweep.HardKills.Count(h => h.Ceiling == 0)} unguarded (envelope guard off: no covering test declared a Mutato.Testing budget), " +
                $"{sweep.HardKills.Count(h => h.Ceiling > 0)} guarded but under the envelope ceiling");
            foreach (var (m, _) in sweep.HardKills.OrderBy(h => h.M.Id))
            {
                ui.Report(
                    $"    #{m.Id,-4} {m.Location,-44} {m.Operator,-12} budget {sweep.BudgetOf.GetValueOrDefault(m.Id)}ms, {ctx.CovMap.GetValueOrDefault(m.Id)?.Length ?? 0} covering  {m.Symbol}");
            }
        }
        // Per-mutant timing dump (warm phase) for tail/variance analysis.
        if (Environment.GetEnvironmentVariable("MUTATE_TIMING") is
            {
                Length: > 0
            } suitesTimingFile && ctx.Timings is { } suites)
        {
            // A row per suite and mutant, each with what that suite's sweep budgeted, took and decided (ADR 0002).
            File.WriteAllLines(suitesTimingFile, suites
                .SelectMany(st => st.WarmCovered.Select(m => (st, m, v: st.Ledger[m.Id])))
                .OrderByDescending(x => x.v.Millis)
                .Select(x => $"{x.st.Suite}\t{x.m.Id}\t{x.m.Location}\t{x.m.Operator}\t"
                    + $"{x.st.CovMap.GetValueOrDefault(x.m.Id)?.Length ?? 0}\t{x.st.Stats.BudgetOf.GetValueOrDefault(x.m.Id)}\t"
                    + $"{x.v.Millis}\t{x.v.Status}\t{(x.st.Stats.HardKills.Any(h => h.M.Id == x.m.Id) ? "HARD" : "")}")
                .Prepend("suite\tid\tlocation\toperator\tcovering\tbudgetMs\telapsedMs\tstatus\thardKill"));
            ui.Report($"  timing TSV: {suitesTimingFile}");
        }
        else if (Environment.GetEnvironmentVariable("MUTATE_TIMING") is { Length: > 0 } timingFile)
        {
            var hardIds = sweep.HardKills.Select(h => h.M.Id).ToHashSet();
            File.WriteAllLines(timingFile, ctx.WarmCovered
                .OrderByDescending(m => outcome.Of(m).Millis)
                .Select(
                    m => $"{m.Id}\t{m.Location}\t{m.Operator}\t{ctx.CovMap.GetValueOrDefault(m.Id)?.Length ?? 0}\t{sweep.BudgetOf.GetValueOrDefault(m.Id)}\t{outcome.Of(m).Millis}\t{outcome.StatusOf(m)}\t{(hardIds.Contains(m.Id) ? "HARD" : "")}")
                .Prepend("id\tlocation\toperator\tcovering\tbudgetMs\telapsedMs\tstatus\thardKill"));
            ui.Report($"  timing TSV: {timingFile}");
        }

        Dictionary<int, string[]>? reportedCoverage = null;
        var survivors = outcome.Survivors.ToList();
        if (survivors.Count > 0 && htmlPath is null)
        {
            // No HTML artifact: the per-survivor source-diff dump stays on stdout (CI logs
            // with no artifact store). With HTML on, the summary's report row is the pointer.
            ui.Report($"\n  {survivors.Count} surviving mutants (test gaps):");
            ui.Report(MutantPresenter.RenderReport(survivors, outcome));
        }
        if (outcome.Unverified > 0 && htmlPath is null)
        {
            // Apart from the test gaps above: not one until a fresh process decides it, but named, so a scoped run
            // (--filter/--files) can be pointed at them.
            ui.Report($"\n  {RunOutcome.UnverifiedNote(outcome.Unverified)} (not in the score; a scoped run decides "
                + "them):");
            ui.Report(MutantPresenter.RenderReport(outcome.UnverifiedSurvivors.ToList(), outcome));
        }
        if (outcome.Unconfirmed > 0 && htmlPath is null)
        {
            ui.Report($"\n  {RunOutcome.UnconfirmedNote(outcome.Unconfirmed, outcome.UnconfirmedByUnstable)} (not in the score"
                + (outcome.UnconfirmedByUnstable == outcome.Unconfirmed
                    ? "):"
                    : "; a scoped run with --workers 1 decides them):"));
            ui.Report(MutantPresenter.RenderReport(outcome.UnconfirmedKills.ToList(), outcome));
        }
        if (plan.Json is { } jf)
        {
            WriteArtifact(jf, ReportSchema.BuildReport(
                outcome, plan.Config.Thresholds?.High, plan.ThresholdBreak, reportedCoverage ??= ctx.ReportedCoverage(),
                ctx.Tests, ctx.TargetOf, summary.Diff, breakExcused: summary.BreakExcused, noScore: summary.NoScore));
            ui.Report($"  Stryker JSON: {jf}");
        }
        if (plan.Sarif is { } sf)
        {
            var dir = Directory.GetCurrentDirectory();
            WriteArtifact(sf, SarifReport.Build(outcome, SarifReport.RootOf(dir),
                MutantHandles.For(ctx.KeyCatalog ?? outcome.Catalog, dir, ctx.TargetOf ?? (_ => ctx.TargetFileName)),
                ctx.TargetOf, summary.Diff, ctx.Aborted, summary.NoScore));
            ui.Report($"  SARIF: {sf}");
        }
        if (htmlPath is { } hf)
        {
            // The default path lands inside .mutato/ — created (with its self-hiding
            // .gitignore) only now that a report is actually being written.
            if (plan.Html is null)
            {
                MutatoDir.EnsureCreated(Directory.GetCurrentDirectory());
            }
            // The summary's report row is the on-screen pointer; just write the file.
            WriteArtifact(hf, HtmlReport.Render(outcome, ctx.TargetFileName, plan.Time,
                reportedCoverage ??= ctx.ReportedCoverage(),
                TrustNotesOf(),
                ctx.TargetOf,
                ctx.Tests,
                noScore: summary.NoScore,
                high: plan.Config.Thresholds?.High,
                thresholdBreak: plan.ThresholdBreak,
                diff: summary.Diff,
                breakExcused: summary.BreakExcused));
            RunReporter.Current?.ReportWritten(hf);
        }
        if (ctx.GitHub is { } gh)
        {
            WriteGitHub(ui, gh, outcome, summary, ctx, htmlPath);
        }
        // A detached run also keeps every mutant in a form its queries read: handle, change, verdict, tests.
        if (RunReporter.Current is { } reporter)
        {
            reporter.WriteResults(RunResults.From(outcome, ctx.KeyCatalog ?? outcome.Catalog,
                Directory.GetCurrentDirectory(), reportedCoverage ??= ctx.ReportedCoverage(),
                ctx.Baselines ?? new Dictionary<string, double>(), ctx.Tests ?? ReportTests.None,
                [.. TrustNotesOf().Select(n => n.Text)], ctx.TargetOf, ctx.TargetFileName, sweep.Runs.TimeoutKilled + sweep.Runs.CrashKilled + sweep.Runs.GuardKilled,
                ctx.Aborted, divergent: ctx.Audit?.Divergences.Select(d => d.Mutant.Id).ToList(), noScore: summary.NoScore) with
            {
                Diff = summary.Diff,
            });
        }
        // Every warm run stuck with no test running, so nothing here is a result: 1, as an empty baseline exits.
        return sweep.Runs.SystemicHardKills > 0 && !ctx.Aborted
            ? ExitCodes.NoResult
            : ExitCode(outcome, ctx.Aborted, plan.ThresholdBreak, onDiff: summary.Diff is not null);

        IReadOnlyList<TrustNote> TrustNotesOf() => TrustNotes.For(ctx.Audit, trustScan, ctx.Recovery,
            ctx.Sweep.Runs.Recycles.Plus(ctx.AuditRecycles), ctx.Binds, ctx.Reuse, outcome.FirstTouchLeftWarm, ctx.Linked,
            // Contained only when one suite failed its second pass, as the summary row says.
            leakSpreads: failing.Count > 1, systemicHardKills: sweep.Runs.SystemicHardKills, alone: sweep.Alone,
            unansweredRechecks: ctx.UnansweredRechecks, unstable: sweep.Unstable,
            changedSnapshots: sweep.ChangedSnapshots?.Count ?? 0);
    }

    /// <summary>The exit code for a run that reached the report. An abort wins over the gate:
    /// a partial score says nothing about whether the full run would have cleared it. <paramref name="onDiff"/>: a
    /// <c>--since</c> run, which the gate excuses one mutant.</summary>
    public static int ExitCode(RunOutcome outcome, bool aborted, int? thresholdBreak, bool onDiff = false) =>
        aborted ? ExitCodes.Aborted
            : ExitCodes.IsBelowBreak(outcome.Killed, outcome.Survived, outcome.NoCoverage, thresholdBreak,
                outcome.LeftOut, onDiff) ? ExitCodes.BelowBreak
                : ExitCodes.Completed;

    /// <summary>The survivors as annotations on their lines, when the workflow asks for them; the HTML report as an artifact of the workflow run, when
    /// the workflow lets the step upload one; the reports on the pull request's Artifacts tab, when the job is on one
    /// and has the token to publish; and the run's section of the job summary, linking the report.</summary>
    private static void WriteGitHub(RunUi ui, GitHubActionsRun gh, RunOutcome outcome, RunSummary summary,
        ReportContext ctx, string? htmlPath)
    {
        if (gh.Annotates)
        {
            foreach (var command in SurvivorAnnotations.Commands(outcome, gh))
            {
                ui.WorkflowCommand(command);
            }
        }

        string? uploadedUrl = null;
        if (htmlPath is not null && gh.CanUpload)
        {
            var uploaded = ArtifactUpload.Upload(htmlPath, gh.RuntimeToken!, gh.ResultsUrl!, ctx.Plan.Time);
            if (uploaded.ArtifactId is { } id)
            {
                uploadedUrl = gh.ArtifactUrl(id);
                ui.Report($"  artifact  : {uploadedUrl ?? $"the HTML report, artifact {id}"}");
            }
            else
            {
                ui.Report($"  note      : the HTML report wasn't uploaded as an artifact: {uploaded.Failure}");
            }
        }

        var pullRequestUrl = gh.PublishesToPullRequest
            ? PublishToPullRequest(ui, gh, outcome, summary, ctx, htmlPath, uploadedUrl)
            : null;

        if (!gh.WritesSummary)
        {
            return;
        }

        var file = gh.StepSummary!;
        var room = StepSummary.RoomIn(file);
        var tip = gh.CouldPublishToPullRequest ? SummaryTip.PullRequest : SummaryTip.None;
        // The run's own copy opens for anyone who can read the repository; the pull request's, only for those who have
        // turned its preview on, so it leads only when it is the one there is.
        var reportUrl = uploadedUrl ?? pullRequestUrl;
        AppendSection(file, StepSummary.Render(outcome, summary, ctx.TargetFileName, ctx.TargetOf, gh, reportUrl, tip,
            room, pullRequestUrl: uploadedUrl is null ? null : pullRequestUrl), ui.Report);
    }

    /// <summary>The job summary's section for a <c>--since</c> run that ended before the baseline with nothing to
    /// mutate: without one, the job's page can't tell it from a run that never happened.</summary>
    /// <param name="disabled">The mutants of the diff a disable comment took out, which the section lists.</param>
    public static void WriteGitHubNothingToMutate(GitHubActionsRun? gh, DiffScope diff, string target, string why,
        IReadOnlyList<Mutant> disabled, Action<string> report)
    {
        if (gh is not { WritesSummary: true, StepSummary: { } file })
        {
            return;
        }

        AppendSection(file, StepSummary.NothingToMutate(diff, target, why, disabled, gh, StepSummary.RoomIn(file)),
            report);
    }

    private static void AppendSection(string file, string? section, Action<string> report)
    {
        if (section is null)
        {
            report("  note      : no room left in the GitHub job summary (1 MiB a step) for the run's section");
            return;
        }

        try
        {
            File.AppendAllText(file, section);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            report($"  note      : couldn't write the GitHub job summary: {e.Message}");
        }
    }

    /// <summary>The HTML report and the summary, as Markdown that links it, on the pull request's Artifacts tab. The
    /// Markdown is the job summary's section, which reviewers read on the tab and agents read through the API.</summary>
    /// <param name="uploadedUrl">The report uploaded as an artifact of the run, for the summary to link when the
    /// report itself couldn't be published to the pull request.</param>
    /// <returns>The HTML report's page on the pull request, or null when it wasn't published.</returns>
    private static string? PublishToPullRequest(RunUi ui, GitHubActionsRun gh, RunOutcome outcome, RunSummary summary,
        ReportContext ctx, string? htmlPath, string? uploadedUrl)
    {
        string? reportUrl = null;
        if (htmlPath is not null)
        {
            var html = PullRequestArtifact.Publish(gh, PullRequestArtifact.Name(
                ctx.TargetFileNames ?? [ctx.TargetFileName],
                "report"),
                PullRequestArtifact.Html, () => File.OpenText(htmlPath), ctx.Plan.Time);
            if (html.Url is null)
            {
                ui.Report($"  note      : the HTML report wasn't published to the pull request: {html.Failure}");
                if (html.Refused)
                {
                    return null;
                }
            }
            else
            {
                ui.Report($"  pr report : {html.Url}");
                reportUrl = html.Url;
            }
        }

        var footer = gh.RunUrl is { } run ? $"<sub>From workflow run [{gh.RunId}]({run}).</sub>" : null;
        if (StepSummary.Render(outcome, summary, ctx.TargetFileName, ctx.TargetOf, gh, reportUrl ?? uploadedUrl,
                SummaryTip.None, StepSummary.MaxBytes, footer) is not { } markdown)
        {
            return reportUrl;
        }

        var md = PullRequestArtifact.Publish(gh, PullRequestArtifact.Name(
            ctx.TargetFileNames ?? [ctx.TargetFileName],
            "summary"),
            PullRequestArtifact.Markdown, () => new StringReader(markdown), ctx.Plan.Time);
        ui.Report(md.Url is { } url
            ? $"  pr summary: {url}"
            : $"  note      : the summary wasn't published to the pull request: {md.Failure}");
        return reportUrl;
    }

    internal static void WriteArtifact(string path, string content)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, content);
    }

    internal static string OffFlowNote(int mutants, WarmRunStats runs)
    {
        var note = $"  note      : {mutants} mutant(s) hit where their test's async flow doesn't reach "
            + "(a pool thread under ExecutionContext.SuppressFlow, a timer, a finalizer) were run warm on the test the "
            + "host was running then, with no cold run.";
        return runs.OffFlowRechecks == 0 ? note
            : $"{note} {runs.OffFlowRechecks} kill(s) by a test that reached the mutant only that way, or that named no "
                + $"test, were read again in a fresh worker: {runs.OffFlowSameKiller} killed again by the same test, "
                + $"{runs.OffFlowOtherKiller} by another, {runs.OffFlowNoKiller} timed out or named no test, "
                + $"{runs.OffFlowPassed} passed.";
    }
}

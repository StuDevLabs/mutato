using Mutato.Cli.Build;
using Mutato.Cli.Coverage;
using Mutato.Cli.History;
using Mutato.Cli.Sweep;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>One labelled number or name in a <see cref="TrustNote"/>.</summary>
internal readonly record struct TrustFact(string Label, string Value);

/// <summary>One finding for the report's banner: what happened, the numbers behind it, what it means for the
/// verdicts, and what to do about it, if anything. A <paramref name="Caution"/> says some verdict on the page may be
/// wrong; any other note says how the run went, with the verdicts standing. Text in backticks is a command.</summary>
internal sealed record TrustNote(string Title, string Effect, bool Caution = false)
{
    public IReadOnlyList<TrustFact> Facts
    {
        get; init;
    } = [];

    public string? Fix
    {
        get; init;
    }

    /// <summary>The note as one paragraph, for readers that take plain text.</summary>
    public string Text => $"{Title}. "
        + string.Concat(Facts.Select(f => $"{f.Label}: {f.Value}. "))
        + Effect
        + (Fix is null ? "" : $" {Fix}");

    public override string ToString() => Text;
}

/// <summary>Everything a run learned about whether its own verdicts can be believed, for the HTML report's banner.
/// Empty when there is nothing to say — the banner then never renders, so a clean run looks clean.</summary>
internal static class TrustNotes
{
    public static List<TrustNote> For(IsolationAudit? audit, FirstTouchScan firstTouch,
        InstrumentationRecovery? recovery = null, WarmRecycles recycles = default,
        BindRecurrence binds = default, ReuseSummary? reuse = null, IReadOnlySet<int>? leftWarm = null,
        string? linked = null, bool leakSpreads = false, int systemicHardKills = 0, AloneRescoreTally alone = default,
        IReadOnlyList<string>? unansweredRechecks = null, UnstableTally? unstable = null, int changedSnapshots = 0)
    {
        // The mutants the reports mark: the scan's left-warm set, less any a cold run went on to decide.
        var marked = (leftWarm ?? firstTouch.LeftWarm).Count;
        var notes = new List<TrustNote>();
        // First, because it voids every warm verdict on the page.
        if (systemicHardKills > 0)
        {
            notes.Add(new("No score: every test run got stuck in the suite's set-up or teardown",
                "Runs stuck outside any test, not on a mutant, so their kills mean nothing.",
                Caution: true)
            {
                Facts = [new("Runs stuck", $"{systemicHardKills:N0}")],
                Fix = "`dotnet test` on the suite shows whether its fixtures (or a container they start) work.",
            });
        }
        if (changedSnapshots > 0)
        {
            notes.Add(new($"{Count(changedSnapshots, "approved snapshot")} changed while the run was on",
                "Unless you edited them, a mutant's output was accepted as approved, and survivors their tests cover "
                + "may be false.", Caution: true)
            {
                Fix = "Restore them from version control before you commit.",
            });
        }
        if (unstable is { Kills: > 0 } shaky)
        {
            notes.Add(new(shaky.Lead,
                "They can fail whatever the mutant does, as a test that calls a live service can, so the mutants they "
                + "killed that way were decided again.", Caution: true)
            {
                Facts =
                [
                    new("Tests", shaky.Named(5)),
                    new("Mutants decided again", $"{shaky.Kills:N0}: {shaky.Outcome}"),
                ],
                Fix = shaky.Exclude is { } exclude ? $"`{exclude}` leaves them out." : null,
            });
        }
        if (alone.Held > 0)
        {
            notes.Add(Alone(alone));
        }
        // The verdicts on those files are right about the target, and may be wrong about what the tests check.
        // LinkedSources has the sentence; the console prints the same one.
        if (linked is not null)
        {
            notes.Add(new("Tests run their own copy of some target code", linked, Caution: true));
        }

        // Not suspect, but not observed in this run either, and a reader should know which verdicts those are.
        if (reuse is { } ru && ru.Total + ru.Narrowed > 0)
        {
            notes.Add(new($"{Count(ru.Total + ru.Narrowed, "verdict")} reused from earlier runs, in whole or in part",
                "A survivor's own code is unchanged and so is every test it wasn't run against; a hang's code and tests are "
                + "all unchanged. A change elsewhere in the code, or to a file a test reads, would not be noticed. Every "
                + "other kill was run again.")
            {
                Facts =
                [
                    new("Not run", $"{ru.Survivors:N0} survived, {ru.Hangs:N0} hung"),
                    new("Only new or changed tests run", $"{ru.Narrowed:N0} survived"),
                    new("Spot-checked", ru.Rechecked == 0
                        ? ru.Undecided == 0
                            ? "none run again this time"
                            : $"{ru.Undecided:N0} run again: no verdict to compare"
                        : $"{ru.Rechecked:N0} run again: "
                        + (ru.Disagreed == 0 ? "all agreed" : $"{ru.Disagreed:N0} disagreed (no longer reused)")
                        + (ru.Undecided == 0 ? "" : $"; {ru.Undecided:N0} more had no verdict to compare")),
                ],
                Fix = "Run without `--reuse` to score them all afresh.",
            });
        }
        // Not a verdict problem but a denominator one: the percentage is about the part of the target that
        // survived instrumentation.
        if (recovery is { } r && r.Kept < r.Collected)
        {
            var reverted = r.Files.Where(f => f.Revert is not null).OrderByDescending(f => f.Lost).ToList();
            List<TrustFact> facts = [new("Score covers", $"{100.0 * r.Kept / r.Collected:F1}% of possible mutants")];
            if (reverted.Count > 0)
            {
                facts.Add(new("Files dropped whole", string.Join(", ",
                        reverted.Take(5).Select(f => $"{Path.GetFileName(f.File)} ({f.Lost:N0})"))
                    + (reverted.Count > 5 ? $", and {reverted.Count - 5} more" : "")));
            }
            notes.Add(new($"{r.Lost:N0} of {r.Collected:N0} possible mutants dropped",
                "They were dropped to keep the code compiling, so the score is about the rest.")
            { Facts = facts });
        }

        if (unansweredRechecks is { Count: > 0 } suites)
        {
            notes.Add(new("Second unmutated pass did not complete",
                "The first-touch scan could not run. A mutant in code that runs only once per process may appear "
                + "as a false survivor with no \"first touch\" mark.", Caution: true)
            {
                Facts = [new(suites.Count == 1 ? "Suite" : "Suites", string.Join(", ", suites))],
            });
        }

        // Like a reused verdict, an answer this run didn't observe.
        if (firstTouch.Remembered is { } remembered)
        {
            notes.Add(new("Second unmutated pass skipped",
                $"This exact build of the tests passed it every time, so that answer was reused. It runs again within "
                + $"{RecheckMemory.RunEvery} runs.")
            {
                Facts = [new("Clean in", $"the last {remembered.CleanStreak} passes")],
                Fix = "`--recheck` runs it now.",
            });
        }

        if (firstTouch.Ran && !firstTouch.Unsupported && !firstTouch.Idempotent && !leakSpreads
            && firstTouch.Leak is { } leak)
        {
            notes.Add(new("Some tests leave state behind",
                "These tests fail when the suite runs twice with no mutation, so the mutants they cover may get a "
                + "different verdict on another run. No other test failed.", Caution: true)
            {
                Facts =
                [
                    new("Tests", leak.Named()),
                    new("Mutants at risk", $"{leak.Mutants:N0} of {leak.Covered:N0} covered"),
                ],
                Fix = $"`--exclude-test-class {leak.Exclude}` leaves them out.",
            });
        }
        else if (firstTouch.Ran && !firstTouch.Unsupported && !firstTouch.Idempotent)
        {
            notes.Add(new("The tests leave state behind",
                "They fail when run a second time in the same process, even with no mutation. Any verdict here may "
                + "change on another run.", Caution: true));
        }

        if (marked > 0)
        {
            notes.Add(new($"{Count(marked, "first-touch mutant")} not run in a fresh process",
                "They only run the first time their code is touched, so their verdicts depend on what ran before them. "
                + "Each is marked \"first touch\", and those that survived are left out of the score.", Caution: true)
            {
                Facts = [new("Why", "a fresh process for each would have run past the time budget")],
                Fix = "Scope the run (`--filter` or `--files`) to decide them in a fresh process.",
            });
        }

        // A run that completed did so inside a budget that never moved, so it stands. The note says the run met
        // the conditions that inflate scores, and the engine restarted the workers rather than absorb it.
        if (recycles.Drift > 0)
        {
            notes.Add(new($"{Count(recycles.Drift, "test worker")} restarted for slowing down",
                "Time limits were never loosened, so the verdicts stand.")
            {
                Facts = [new("Why", "their test runs kept getting slower")],
            });
        }

        if (recycles.Burst > 0)
        {
            notes.Add(new($"{Count(recycles.Burst, "test worker")} restarted after repeated timeouts",
                "That points at the worker, not the mutants; each carried on in a fresh process.")
            {
                Facts = [new("Why", $"{DriftDetector.BurstK} timeouts in a row, on different mutants")],
            });
        }

        // Requeue-once is unconditional on a timeout, so this stands alone: a run can requeue without ever
        // recycling. The verdicts are the honest ones, but a timeout that only showed up under load says something
        // about the machine the score was measured on.
        if (recycles.Requeued > 0)
        {
            notes.Add(new($"{Count(recycles.Requeued, "timeout")} run once more",
                "A busy machine can look like a hang, so each got a second run later, with the same time limit."));
        }

        // The field half of the CI bind guard. The band this exists for is the quiet one: a worker can pile up ten
        // thousand failed binds while the drift watch never fires, so the note says whether anything was restarted
        // in the same run. `recycles` has to be the RUN's, every sweep included: the bind tally is pool-wide.
        if (binds.Workers > 0)
        {
            var recycled = recycles.Drift + recycles.Burst;
            notes.Add(new($"{Count(binds.Workers, "test worker")} kept failing to load an assembly",
                "Usually a version mismatch; it makes test runs slower and slower. "
                + (recycled > 0
                    ? "Workers were restarted in this run."
                    : "No worker slowed down enough to be restarted, so the verdicts are not affected."))
            {
                Facts =
                [
                    new("Assembly", binds.WorstName ?? "unknown"),
                    new("Failed loads", $"at least {binds.WorstCount:N0} in one worker"),
                    new("Workers restarted", recycled > 0 ? $"{recycled}" : "none"),
                ],
            });
        }

        if (audit is { Clean: false } a)
        {
            notes.Add(new($"{a.Divergences.Count} of {a.Sampled} mutants changed verdict in the isolation audit",
                "Run again in a different order, they got a different verdict. Treat those verdicts as unknown.",
                Caution: true)
            {
                Facts = [
                    new("Usual causes", "state left over from another mutant, concurrent code, random test inputs")
                ],
            });
        }

        return notes;
    }

    /// <summary>The kills a timeout or forced stop decided, held and read again alone: how they ended, what the
    /// re-runs found, and how many were left unconfirmed.</summary>
    internal static TrustNote Alone(AloneRescoreTally t)
    {
        var hard = t.Held - t.TimedOut;
        var stops = string.Join(", ", new[]
        {
            hard > 0 ? Count(hard, "forced stop") : null,
            t.TimedOut > 0 ? Count(t.TimedOut, "timeout") : null,
        }.OfType<string>());
        var when = t.NoTest == t.Held ? "before any of their tests started"
            : t.NoTest > 0 ? $"{t.NoTest} before any of their tests started, the rest while other mutants ran"
                : "while other mutants ran";
        List<TrustFact> facts = [new("Stopped by", $"{stops}, {when}")];
        if (t.Spun > 0)
        {
            facts.Add(new("Beside a CPU-busy mutant", $"{t.Spun}"));
        }
        if (t.Read > 0)
        {
            var killed = t.TestKilled + t.HungAgain + t.Crashed + t.UnderRan;
            facts.Add(new("Re-run alone", $"{t.Read}: {t.Survived} survived, {killed} killed again"
                + (t.Unscored > 0 ? $", {t.Unscored} no verdict (none of their tests ran)" : "")));
        }
        if (t.Unconfirmed > 0)
        {
            facts.Add(new("Not confirmed",
                $"{t.Unconfirmed}: the re-runs stopped after {AloneRescore.StreakToStop} in a row were killed again"));
        }
        if (t.NotRead > 0)
        {
            facts.Add(new("Not re-run", $"{t.NotRead}, the run stopped or no worker started for them: no verdict"));
        }
        var title = t.Read == t.Held ? $"{Count(t.Held, "kill")} checked again on their own"
            : $"{Count(t.Held, "kill")} held, {t.Read:N0} checked again on their own";
        return new(title,
            "A busy machine can stop or time out a test run too, so such kills are run again with nothing else running."
            + (t.Unconfirmed > 0
                ? " A few of the ones not run again may be survivors, so they are out of the score unless another suite killed them."
                : ""))
        {
            Facts = facts,
        };
    }

    private static string Count(int n, string one) => $"{n:N0} {one}{(n == 1 ? "" : "s")}";
}

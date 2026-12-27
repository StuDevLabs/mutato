using Mutato.Cli.Model;

namespace Mutato.Cli.Verdicts;

/// <summary>
/// The one-line <c>statusReason</c> the report carries per mutant: which path decided the
/// verdict, and on what evidence — the first failing test's message for a kill, the budget for a
/// timeout. Provenance only; nothing here feeds the score. A disputed kill is then often diagnosed at
/// first look ("every one of these failed with the same resource error, in tests unrelated to the mutated line").
/// </summary>
internal static class VerdictReason
{
    /// <summary>The path of a mutant decided on the tests left once an unstable one was taken out.</summary>
    public const string WithoutUnstableTest =
        "fresh worker, re-decided without a test that also fails with no mutant active";

    /// <summary>The path of a mutant that survived once the unstable test that had killed it ran again.</summary>
    public const string UnstableTestPassed =
        "fresh worker, re-decided after the test that killed it also failed with no mutant active";

    /// <summary>A completed warm run's reason. Under-runs and hard kills are worded at their own
    /// record sites — neither has a <see cref="RunResult"/> that tells the story. A cancelled run
    /// names both budgets that can cancel it, because RES does not say which one did: the run's
    /// total, or one covering test's own overstay budget (the per-test watchdog). A survivor that left out
    /// <paramref name="leftOut"/> covering tests says so.</summary>
    public static string Warm(string path, RunResult r, int budgetMs, int leftOut = 0) =>
        r.Cancelled ? $"{path}: cooperative timeout — cancelled at a budget (its {budgetMs} ms run budget, or a covering test's own)"
            : r.Failed > 0 ? $"{path}: {r.Detail
            ?? (r.KilledBy is { } uid ? $"{uid} failed without a message"
                : "the framework reported a failing test, but no result reached mutato")}"
                : (r.Skipped > 0 ? $"{path}: no covering test failed — {r.Passed} passed, {r.Skipped} skipped"
                    : $"{path}: all {r.Passed} {(leftOut > 0 ? "new or changed " : "")}covering test(s) passed")
                + (leftOut > 0 ? $"; it survived the other {leftOut} in an earlier run" : "");

    /// <summary>Why a mutant was scored by a cold one-shot rather than a warm lane — in the order the
    /// orchestrator routes them, so a <c>.cctor</c> that also ran outside a test reads as a
    /// <c>.cctor</c>. <paramref name="underTypeInit"/>: a warm-first mutant the coverage pass saw run under a type
    /// initializer, which went on to the cold run once its own tests passed.</summary>
    public static string ColdRoute(bool isCctor, bool isStaticInit, bool outsideTestContext, bool isLazyInit = false,
        bool freshInDoubt = false, bool underTypeInit = false) =>
        "cold one-shot (" + (freshInDoubt ? "a fresh worker's reading left it in doubt"
            : isCctor ? "static constructor"
                : isStaticInit ? "static-initialization helper"
                    : isLazyInit ? "lazy static initialization"
                        : outsideTestContext ? "covered outside any test context"
                            : underTypeInit ? "survived its tests, but ran under a type initializer"
                                : "first-touch only") + ")";
}

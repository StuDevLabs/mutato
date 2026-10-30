namespace Mutato.Cli;

/// <summary>
/// The one-line <c>statusReason</c> the report carries per mutant (#467): which path decided the
/// verdict, and on what evidence — the first failing test's message for a kill, the budget for a
/// timeout. Provenance only; nothing here feeds the score. Exists because a disputed kill used to
/// take scoped re-runs to diagnose, when "every one of these failed with the same resource error,
/// in tests unrelated to the mutated line" would have been the whole diagnosis at first look.
/// </summary>
internal static class VerdictReason
{
    /// <summary>A completed warm run's reason. Under-runs and hard kills are worded at their own
    /// record sites — neither has a <see cref="RunResult"/> that tells the story.</summary>
    public static string Warm(string path, RunResult r, int budgetMs) =>
        r.Cancelled ? $"{path}: cooperative timeout — exceeded its {budgetMs} ms budget"
            : r.Failed > 0 ? $"{path}: {r.Detail
            ?? (r.KilledBy is { } uid ? $"{uid} failed without a message"
                : "the framework reported a failing test, but no result reached mutato")}"
                : $"{path}: all {r.Passed} covering test(s) passed";

    /// <summary>Why a mutant was scored by a cold one-shot rather than a warm lane — in the order the
    /// orchestrator routes them, so a <c>.cctor</c> that also ran outside a test reads as a
    /// <c>.cctor</c>.</summary>
    public static string ColdRoute(bool isCctor, bool isStaticInit, bool outsideTestContext) =>
        "cold one-shot (" + (isCctor ? "static constructor"
            : isStaticInit ? "static-initialization helper"
                : outsideTestContext ? "covered outside any test context"
                    : "first-touch only") + ")";
}

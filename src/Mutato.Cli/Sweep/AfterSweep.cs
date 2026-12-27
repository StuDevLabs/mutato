using Mutato.Cli.Model;

namespace Mutato.Cli.Sweep;

/// <summary>Runs each mutant's whole suite in a process of its own, up to <paramref name="slots"/> at once, into the
/// run's ledger.</summary>
/// <param name="route">Why each mutant runs cold, for its verdict's reason.</param>
internal delegate Task<ColdPhaseOutcome> ColdRuns(IReadOnlyList<Mutant> mutants, int slots, Func<Mutant, string> route);

/// <summary>What the passes after the sweep need to know of it (<see cref="Rechecks.AfterSweepAsync"/>): every lane and
/// every cold run is done.</summary>
internal sealed record AfterSweep
{
    /// <summary>The mutants the sweep read in its lanes.</summary>
    public required IReadOnlyList<Mutant> Warm
    {
        get; init;
    }

    /// <summary>The mutants routed to a cold run from the start.</summary>
    public required IReadOnlyList<Mutant> Cold
    {
        get; init;
    }

    public required SweepPriors Priors
    {
        get; init;
    }

    public required ColdPhaseOutcome ColdOutcome
    {
        get; init;
    }

    public required ColdBudget ColdBudget
    {
        get; init;
    }

    public required ColdRuns RunCold
    {
        get; init;
    }

    public required int Lanes
    {
        get; init;
    }

    /// <summary>How many cold runs the sweep allowed at once.</summary>
    public required int ColdSlots
    {
        get; init;
    }

    /// <summary>How many workers of their own memory allows at once, now that no lane runs.</summary>
    public required int FreshSlots
    {
        get; init;
    }

    /// <summary>Why a mutant runs cold, in the words of its verdict's reason.</summary>
    public required Func<Mutant, string> Route
    {
        get; init;
    }

    public required SweepEta Eta
    {
        get; init;
    }

    /// <summary>How long the run has taken so far, which bounds a pass that could cost as much again.</summary>
    public required Func<TimeSpan> RunSoFar
    {
        get; init;
    }

    /// <summary>The second unmutated pass's results file, whose failures say which tests are unstable; null without
    /// one.</summary>
    public string? SecondPassFile
    {
        get; init;
    }

    /// <summary>Whether every snapshot the suite checked was compared in memory, so no collision on a file can have
    /// passed a test. Asked once the passes before the snapshots' are done.</summary>
    public Func<bool> SnapshotsComparedInMemory
    {
        get; init;
    } = () => false;

    /// <summary>What a pass may take before it stops: as long as the rest of the run, and a minute at least.</summary>
    public TimeSpan PassLimit() => TimeSpan.FromSeconds(Math.Max(60, RunSoFar().TotalSeconds));
}

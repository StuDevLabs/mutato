namespace Mutato.Cli.Sweep;

/// <summary>The tests one run asks a worker for, in order, and the limits the run gets for them
/// (<see cref="SweepBudget.For"/>).</summary>
/// <param name="Tests">Each test, with what it may take itself.</param>
/// <param name="TimeoutMs">What the whole run may take.</param>
/// <param name="InactivityMs">How long it may go without a test completing.</param>
/// <param name="EnvelopeCeiling">What the loop guard lets a loop count to; 0 leaves the guard off.</param>
internal sealed record BudgetedTests(
    IReadOnlyList<(string Uid, int BudgetMs)> Tests, int TimeoutMs, int InactivityMs, int EnvelopeCeiling)
{
    public int Count => Tests.Count;

    public IReadOnlyList<string> Uids => [.. Tests.Select(t => t.Uid)];

    /// <summary>The same run with <paramref name="uid"/> first; unchanged when it isn't one of them.</summary>
    public BudgetedTests StartingWith(string uid)
    {
        var at = Tests.TakeWhile(t => t.Uid != uid).Count();
        return at == 0 || at == Tests.Count
            ? this
            : this with { Tests = [Tests[at], .. Tests.Take(at), .. Tests.Skip(at + 1)] };
    }

    /// <summary><paramref name="uid"/> alone, within this run's limits: its own, or the whole run's when it isn't one
    /// of them.</summary>
    public BudgetedTests Only(string uid) => this with
    {
        Tests = [Tests.Where(t => t.Uid == uid).DefaultIfEmpty((uid, TimeoutMs)).First()]
    };
}

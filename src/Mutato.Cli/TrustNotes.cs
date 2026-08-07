namespace Mutato.Cli;

/// <summary>Everything a run learned about whether its own verdicts can be believed (#170),
/// as plain sentences for the HTML report's trust banner. Empty when nothing is suspect — the
/// banner then never renders, so a clean run looks clean.</summary>
internal static class TrustNotes
{
    public static List<string> For(IsolationAudit? audit, FirstTouchScan firstTouch)
    {
        var notes = new List<string>();
        if (firstTouch.Ran && !firstTouch.Unsupported && !firstTouch.Idempotent)
        {
            notes.Add("The test suite is not idempotent in-process: running it a second time unmutated "
                + "produces failures, so state accumulates between runs. Every warm lane drifts on its own, "
                + "mutants or not, and no verdict in this report is reproducible.");
        }

        if (firstTouch.Rerouted < firstTouch.Found)
        {
            notes.Add($"{firstTouch.Found - firstTouch.Rerouted} mutant(s) that only execute on first touch "
                + "were left in warm lanes (rerouting them all exceeded the wall budget). Their verdicts depend "
                + "on what else ran in the same worker first.");
        }

        if (audit is { Clean: false } a)
        {
            notes.Add($"The isolation audit re-decided {a.Sampled} mutants in a second pass and "
                + $"{a.Divergences.Count} changed verdict on execution order alone. Causes seen in the wild: state "
                + "that outlives one mutant, genuinely concurrent code, or a randomized test input. Treat those "
                + "verdicts as unknown.");
        }

        return notes;
    }
}

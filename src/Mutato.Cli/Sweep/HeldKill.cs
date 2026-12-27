using System.Collections.Concurrent;
using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Sweep;

/// <summary>A timeout kill the scoring sweep held back as no verdict: the mutant, its envelope ceiling,
/// whether no test of its own had started, how many times its tests' own time the limit that ended it allowed (0 when
/// unknown), the kill it would have scored, unconfirmed if the re-score stops before it, whether that was a
/// hard kill (<paramref name="Hard"/>) or a timeout the worker answered (cooperative, or a deadline guard's),
/// whether another lane's worker spun the CPU while it ran (<paramref name="Spun"/>, <see cref="SpinWatch"/>), and
/// the test that overstayed or hit the deadline (<paramref name="TriggerTest"/>), if named, so the alone
/// re-score runs it first, and the tests the run was asked for (<paramref name="Tests"/>), which the re-score runs again:
/// a first-touch read's are its file's, and the test that killed the mutant may not cover it.</summary>
internal sealed record HeldKill(Mutant M, int Envelope, bool NoTest, int Margin, Verdict Killed, bool Hard,
    IReadOnlyList<string> Tests, bool Spun = false, string? TriggerTest = null);

/// <summary>What running failed tests alone showed, by mutant id. A mutant in neither set had every
/// test pass.</summary>
internal sealed class AloneResults
{
    public readonly ConcurrentDictionary<int, byte> Failed = new();
    public readonly ConcurrentDictionary<int, byte> NoAnswer = new();
    /// <summary>The test that failed for each of <see cref="Failed"/>, and what it said.</summary>
    public readonly ConcurrentDictionary<int, (string Uid, string? Detail)> Killers = new();
}

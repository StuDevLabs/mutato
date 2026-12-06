namespace Mutato.Cli;

/// <summary>
/// Which mutato builds decide a mutant alike (#668): the engine every reuse gate in the run history compares
/// (<see cref="RunHistory.CanReuse"/>, the first-touch marks, the remembered recheck), in place of the build version.
/// The build version carries the commit, so keying on it threw every verdict away on each new build, even one that only
/// touched a report. A change to the mutants themselves needs no epoch: their operator, span and replacement are in
/// <see cref="MutantKeys"/>, so a changed mutant is a new one. One exception: the key's ordinal counts identical
/// mutants in a member, so a change that stops offering one of two twins renumbers the other (#697), and needs a bump.
/// <para>
/// The rule: bump <see cref="Value"/> when a change can alter the verdict of a mutant whose key it leaves alone, as
/// #655's stack guard did (5 NCalc verdicts) and #662's end to false kills did. The guard test
/// (<c>tests/Cli.Tests/VerdictEpochGuardTests.cs</c>, which lists what it covers) hashes the source that decides a
/// verdict, without comments or layout, and fails when it no longer matches <see cref="SourcePin"/>. Its message
/// prints the new hash: paste it into <see cref="SourcePin"/>, and bump <see cref="Value"/> in the same edit if the
/// change can move a verdict. A bump costs every user one run with no reuse; a missed one keeps verdicts the new build
/// would not reach.
/// </para>
/// </summary>
internal static class VerdictEpoch
{
    public const int Value = 22;

    /// <summary>The guarded source's hash when <see cref="Value"/> was last weighed against it.</summary>
    public const string SourcePin = "c34816b2c1edf0da";

    /// <summary>What the history stores as <see cref="HistorySource.Engine"/> and every gate compares.</summary>
    public static string Engine => $"epoch-{Value}";
}

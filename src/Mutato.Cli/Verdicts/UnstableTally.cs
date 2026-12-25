namespace Mutato.Cli.Verdicts;

/// <summary>The kills that said what a test also said when it failed with no mutant active (<see
/// cref="Sweep.UnmutatedRuns"/>), and what became of them.</summary>
/// <param name="Tests">The tests that had made them, by name.</param>
/// <param name="Classes">Their classes, as <c>--exclude-test-class</c> takes them.</param>
/// <param name="Kills">The mutants they had killed.</param>
/// <param name="KilledByOthers">Killed by another test as well.</param>
/// <param name="Survived">Killed by nothing else, and those tests passed with the mutant when they ran again.</param>
/// <param name="Unconfirmed">Killed by nothing else, and those tests failed again, with and without the mutant.</param>
internal sealed record UnstableTally(IReadOnlyList<string> Tests, IReadOnlyList<string> Classes, int Kills,
    int KilledByOthers, int Survived, int Unconfirmed)
{
    public static readonly UnstableTally None = new([], [], 0, 0, 0, 0);

    /// <summary>Killed by nothing else, but those tests failed only with the mutant each time: the kill stands.
    /// </summary>
    public int Kept => Kills - KilledByOthers - Survived - Unconfirmed;

    public string Lead => $"{Tests.Count:N0} test{(Tests.Count == 1 ? "" : "s")} can fail with no mutant active";

    public string Outcome => string.Join(", ", new[]
    {
        KilledByOthers > 0 ? $"{KilledByOthers:N0} killed by another test too" : null,
        Kept > 0 ? $"{Kept:N0} confirmed" : null,
        Survived > 0 ? $"{Survived:N0} survived" : null,
        Unconfirmed > 0 ? $"{Unconfirmed:N0} left unconfirmed" : null,
    }.OfType<string>());

    public string Named(int most) => string.Join(", ", Tests.Take(most))
        + (Tests.Count > most ? $", and {Tests.Count - most:N0} more" : "");

    /// <summary>The flag that leaves their classes out, or null when no class is known.</summary>
    public string? Exclude => Classes.Count == 0 ? null : $"--exclude-test-class {string.Join(',', Classes)}";

    public UnstableTally Plus(UnstableTally o) => new([.. Tests, .. o.Tests], [.. Classes.Union(o.Classes)],
        Kills + o.Kills, KilledByOthers + o.KilledByOthers, Survived + o.Survived, Unconfirmed + o.Unconfirmed);
}

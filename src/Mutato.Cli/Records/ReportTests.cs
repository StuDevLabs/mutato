namespace Mutato.Cli.Records;

/// <summary>A test as the reports name it: <see cref="Id"/> is the id <c>killedBy</c> and <c>coveredBy</c> use,
/// <see cref="Name"/> what to call it to a person.</summary>
internal sealed record ReportTest(string Id, string Name);

/// <summary>
/// The tests a run's reports can name, by the file the Stryker schema files them under (<c>testFiles</c>): one per
/// suite, keyed by its name, since a host says which class a test is in but not which source file. Each test is named
/// once here, and the mutants refer to it by id, so a name costs its bytes once and not once per mutant it covers.
/// </summary>
internal sealed class ReportTests
{
    private readonly Dictionary<string, (string File, string Name)> byId = new(StringComparer.Ordinal);

    public ReportTests(IReadOnlyDictionary<string, IReadOnlyList<ReportTest>> files)
    {
        Files = files;
        foreach (var (file, tests) in files)
        {
            foreach (var t in tests)
            {
                byId.TryAdd(t.Id, (file, t.Name));
            }
        }
    }

    /// <summary>Each suite's tests, under the suite's name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ReportTest>> Files
    {
        get;
    }

    public static ReportTests None
    {
        get;
    } = new(new Dictionary<string, IReadOnlyList<ReportTest>>());

    /// <summary>What to call the test with this id to a person: its name, led by its suite where the run has several,
    /// as its id is. An id no suite named reads as <see cref="WithoutIndexSegments"/> of itself.</summary>
    public string NameOf(string id) => byId.TryGetValue(id, out var t)
        ? Files.Count > 1 ? $"{t.File}: {t.Name}" : t.Name
        : WithoutIndexSegments(id);

    /// <summary>The suite a test is in, when the run has several (<see cref="NameOf"/> leads with it); null with one,
    /// or for an id no suite named.</summary>
    public string? SuiteOf(string id) => Files.Count > 1 && byId.TryGetValue(id, out var t) ? t.File : null;

    /// <summary>A test id as a person reads it, for a host that names its tests by their id alone: without the empty
    /// and digit-only segments TUnit ids carry (<c>Ns.Class.1.1.Method.1.1.0</c> reads <c>Ns.Class.Method</c>). Display
    /// only: the id itself stays the key the history and the reports' links use.</summary>
    public static string WithoutIndexSegments(string id) =>
        string.Join(".", id.Replace('\u001f', '.').Split('.').Where(seg => seg.Length > 0 && !seg.All(char.IsDigit)));
}

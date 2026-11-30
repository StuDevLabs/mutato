using System.Reflection;
using System.Text.RegularExpressions;
using Mutato;

namespace Cli.Tests;

/// <summary>
/// The <c>MUTATO_*</c> registry (#733): every variable <c>src/</c> reads or sets is declared once in
/// <see cref="EnvKnobs"/> with what it is for, and the temporary ones carry a date to be decided by.
/// </summary>
public class EnvKnobsTests
{
    /// <summary>The injected runtimes compile into the code under test, so they can't reference the registry and keep
    /// their own literals: each is named here.</summary>
    private static readonly (string File, string Name)[] SelfContained =
    [
        ("src/Mutato.Runtime/MutantContext.cs", "MUTATO_ID_BASES"),
        ("src/Mutato.FscWrapper/InjectedMutantContext.fs", "MUTATO_ID_BASES"),
        // Until #741 merges: fsc-mutato can't reference src/Shared yet, so these come off with it.
        .. FscWrapper("Program.fs", "MUTATO_CATALOG", "MUTATO_DATA_DETAIL", "MUTATO_DOTNET_HOST", "MUTATO_FILES",
            "MUTATO_FILTER", "MUTATO_FSHARP_TYPES", "MUTATO_GATED", "MUTATO_IGNORE_METHODS", "MUTATO_INCLUDE_GENERATED",
            "MUTATO_LOG", "MUTATO_NO_BACKSTOP", "MUTATO_NUMERIC", "MUTATO_ONLY", "MUTATO_ONLY_TF", "MUTATO_REAL_FSC",
            "MUTATO_SINCE_FILES", "MUTATO_TARGETS", "MUTATO_TRACE_BUILD_DIR"),
        .. FscWrapper("RewriteCore.fs", "MUTATO_FSHARP_CHECK_BOUND_MS", "MUTATO_FSHARP_MUTATE_GENERATED",
            "MUTATO_FSHARP_NARROW_BOUND_MS", "MUTATO_FSHARP_NO_BISECT", "MUTATO_FSHARP_NO_FRONTRUN",
            "MUTATO_FSHARP_NO_NARROW", "MUTATO_FSHARP_PROBE_BOUND_MS"),
    ];

    private static IEnumerable<(string File, string Name)> FscWrapper(string file, params string[] names) =>
        names.Select(n => ($"src/Mutato.FscWrapper/{file}", n));

    private const string Registry = "src/Shared/EnvKnobs.cs";

    private static readonly Regex Literal = new("\"(MUTATO_[A-Z0-9_]*)");

    private static readonly (string Field, Knob Knob)[] Knobs = typeof(EnvKnobs)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(Knob))
        .Select(f => (f.Name, (Knob)f.GetValue(null)!))
        .ToArray();

    private static IEnumerable<string> SourceFiles(string dir) =>
        Directory.EnumerateFiles(Path.Combine(VerdictSource.RepoRoot, dir), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".fs", StringComparison.Ordinal))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"));

    /// <summary>Whole names only: <c>MUTATO_COLD_PROBE_PAYOFF</c> is not a mention of <c>MUTATO_COLD_PROBE</c>.</summary>
    private static bool Mentions(string text, string name) => Regex.IsMatch(text, $@"\b{Regex.Escape(name)}\b");

    private static string Relative(string path) =>
        Path.GetRelativePath(VerdictSource.RepoRoot, path).Replace(Path.DirectorySeparatorChar, '/');

    [Test]
    public async Task Every_MUTATO_literal_in_src_is_in_the_registry()
    {
        var registered = Knobs.Select(k => k.Knob.Name).ToHashSet();
        var unregistered = new List<string>();
        var selfContainedSeen = new HashSet<(string, string)>();
        foreach (var path in SourceFiles("src"))
        {
            var file = Relative(path);
            if (file == Registry)
            {
                continue;
            }

            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match m in Literal.Matches(lines[i]))
                {
                    var name = m.Groups[1].Value;
                    if (SelfContained.Contains((file, name)) && registered.Contains(name))
                    {
                        selfContainedSeen.Add((file, name));
                        continue;
                    }

                    unregistered.Add($"{file}:{i + 1}: {name}");
                }
            }
        }

        await Assert.That(unregistered).IsEmpty()
            .Because("every MUTATO_* variable is declared once in src/Shared/EnvKnobs.cs and read through it");
        await Assert.That(SelfContained.Where(s => !selfContainedSeen.Contains(s)).Select(s => $"{s.File}: {s.Name}"))
            .IsEmpty().Because("an allow-listed literal that is gone, or isn't registered, comes off the list");
    }

    [Test]
    public async Task Names_are_unique()
    {
        var repeated = Knobs.GroupBy(k => k.Knob.Name).Where(g => g.Count() > 1).Select(g => g.Key);
        await Assert.That(repeated).IsEmpty();
    }

    [Test]
    public async Task Kill_switches_and_diagnostics_have_a_decide_by_date_not_yet_passed()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var wrong = Knobs
            .Where(k => k.Knob.Kind is KnobKind.KillSwitch or KnobKind.Diagnostic
                ? k.Knob.DecideBy is not { } by || by < today
                : k.Knob.DecideBy is not null)
            .Select(
                k => $"{k.Knob.Name} ({k.Knob.Kind}, decide by {k.Knob.DecideBy?.ToString("yyyy-MM-dd") ?? "none"})");
        await Assert.That(wrong).IsEmpty()
            .Because(
                "by its date, a kill switch or diagnostic becomes a documented user option or is deleted; other kinds have none");
    }

    [Test]
    public async Task Every_user_option_is_in_the_web_docs()
    {
        var docs = string.Join('\n', Directory
            .EnumerateFiles(
                Path.Combine(VerdictSource.RepoRoot, "web/src/content/docs"),
                "*.*",
                SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        var undocumented = Knobs
            .Where(k => k.Knob.Kind == KnobKind.UserOption && !Mentions(docs, k.Knob.Name))
            .Select(k => k.Knob.Name);
        await Assert.That(undocumented).IsEmpty();
    }

    [Test]
    public async Task Every_test_seam_is_set_by_a_test()
    {
        // Not this file: its allow-list names variables without setting them.
        var tests = string.Join('\n', SourceFiles("tests")
            .Where(f => Relative(f) != "tests/Cli.Tests/EnvKnobsTests.cs")
            .Select(File.ReadAllText));
        var unused = Knobs
            .Where(k => k.Knob.Kind == KnobKind.TestSeam
                && !tests.Contains($"\"{k.Knob.Name}\"", StringComparison.Ordinal)
                && !Mentions(tests, $"EnvKnobs.{k.Field}"))
            .Select(k => k.Knob.Name);
        await Assert.That(unused).IsEmpty().Because("a test seam no test sets is dead code");
    }
}

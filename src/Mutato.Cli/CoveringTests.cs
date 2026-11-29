namespace Mutato.Cli;

/// <summary>A mutant's covering tests in one suite and class, each by its short name (#685).</summary>
internal sealed record TestGroup
{
    /// <summary>The suite, in a run with several; null with one.</summary>
    public string? Suite
    {
        get; init;
    }
    /// <summary>The class, fully qualified; null for a test whose class can't be told, which keeps its whole name.
    /// </summary>
    public string? Class
    {
        get; init;
    }
    public required IReadOnlyList<GroupedTest> Tests
    {
        get; init;
    }
}

/// <summary>A survivor's covering tests in one suite and class, by short name alone: the compact
/// <see cref="TestGroup"/>, for a list of many mutants.</summary>
internal sealed record TestNameGroup
{
    public string? Suite
    {
        get; init;
    }
    public string? Class
    {
        get; init;
    }
    public required IReadOnlyList<string> Tests
    {
        get; init;
    }
}

/// <summary>One covering test under its <see cref="TestGroup"/>: the name without its suite and class.</summary>
internal sealed record GroupedTest
{
    public required string Name
    {
        get; init;
    }
    /// <summary>Its unmutated duration; null when the host didn't time it.</summary>
    public double? BaselineMs
    {
        get; init;
    }
}

/// <summary>
/// Covering-test lists, grouped (#685). Each test was named <c>&lt;suite&gt;: &lt;fully qualified name&gt;</c>, so one
/// survivor of a Humanizer run was about 2 KB, mostly one namespace over and over: context an agent pays for and a
/// person reads past. Grouped by suite and class, each test is its short name, and the class is said once.
/// </summary>
internal static class CoveringTests
{
    /// <summary>The tests in groups, each group where its first test is and its tests in their order.</summary>
    public static IReadOnlyList<TestGroup> Group(IEnumerable<ResultTest> tests) => tests
        .Select(Legacy)
        .Select(t => (Suite: t.Suite, Class: ClassOf(t), Test: t))
        .GroupBy(t => (t.Suite, t.Class))
        .Select(g => new TestGroup
        {
            Suite = g.Key.Suite,
            Class = g.Key.Class,
            Tests =
            [
                .. g.Select(t => new GroupedTest
                {
                    Name = ShortName(t.Test, t.Class),
                    BaselineMs = t.Test.BaselineMs,
                }),
            ],
        })
        .ToList();

    /// <summary>The tests in groups by short name alone (<see cref="TestNameGroup"/>).</summary>
    public static IReadOnlyList<TestNameGroup> Names(IEnumerable<ResultTest> tests) =>
    [
        .. Group(tests).Select(g => new TestNameGroup
        {
            Suite = g.Suite,
            Class = g.Class,
            Tests = [.. g.Tests.Select(t => t.Name)],
        }),
    ];

    /// <summary>The group's heading: "Suite: Ns.Class", or what of it is known.</summary>
    public static string Heading(TestGroup g) =>
        (g.Suite, g.Class) switch
        {
            ({ } s, { } k) => $"{s}: {k}",
            ({ } s, null) => s,
            (null, { } k) => k,
            _ => "",
        };

    /// <summary>The class's name without its namespace.</summary>
    public static string Bare(string cls)
    {
        var dot = cls.LastIndexOf('.');
        return dot < 0 ? cls : cls[(dot + 1)..];
    }

    /// <summary>Each group's class as a one-line listing names it: bare, unless another group of the same suite has
    /// the same bare name (<c>North.PriceTests</c> and <c>South.PriceTests</c>), which keeps both qualified.</summary>
    public static IReadOnlyList<string?> Labels(IReadOnlyList<TestNameGroup> groups) =>
    [
        .. groups.Select(g => g.Class is not { } c ? null
            : groups.Any(o => o.Class is { } oc && oc != c && o.Suite == g.Suite && Bare(oc) == Bare(c)) ? c
                : Bare(c)),
    ];

    // A results file written before tests carried their suite names one as "<suite>: <name>" in a run with several:
    // read the suite back off it, so two suites' same-named classes stay apart. The suite is a project name, so a
    // prefix with a space, a quote or a parenthesis in it is part of a test's own name instead.
    private static ResultTest Legacy(ResultTest t)
    {
        if (t.Suite is not null || t.Class is not null || t.Name.IndexOf(
                ": ",
                StringComparison.Ordinal) is not (> 0 and var i)
            || t.Name.AsSpan(0, i).IndexOfAny(" \"'(") >= 0)
        {
            return t;
        }

        return t with { Suite = t.Name[..i], Class = TestSelection.ClassOfQualifiedName(t.Name[(i + 2)..]) };
    }

    // The class a results file named, or, in one written before it did, read off the name.
    private static string? ClassOf(ResultTest t) =>
        t.Class ?? (t.Suite is null ? TestSelection.ClassOfQualifiedName(t.Name) : null);

    private static string ShortName(ResultTest t, string? cls)
    {
        var name = t.Suite is { } s && t.Name.StartsWith(s + ": ", StringComparison.Ordinal)
            ? t.Name[(s.Length + 2)..]
            : t.Name;
        return cls is not null && name.StartsWith(cls + ".", StringComparison.Ordinal) && name.Length > cls.Length + 1
            ? name[(cls.Length + 1)..]
            : name;
    }
}

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Mutato.Cli;

/// <summary>
/// Which test classes a run uses: <c>--test-class</c> patterns a class must match one of (none: every
/// class), and <c>--exclude-test-class</c> patterns it must match none of. Mutato decides membership itself, from
/// each host's own discovery, rather than translating the patterns into each runner's filter language: the hosts
/// spell filters differently and match them differently (TUnit's tree filter matches a bare class name, xUnit's a
/// full one, with wildcards only at the ends), and a test the coverage pass ran but a cold run didn't, or the
/// reverse, decides verdicts it shouldn't. Where a runner has to be told on its own command line (a bare cold
/// <c>dotnet exec</c>), it is handed the exact class names this selection resolved to, never the patterns.
/// <para>
/// A pattern is a class name with <c>*</c> for any run of characters. It matches a class's full name
/// (<c>MyLib.Tests.ParserTests</c>), and a pattern with no dot also matches its bare name
/// (<c>ParserTests</c>, <c>*EndToEnd*</c>). A nested class is <c>Outer+Inner</c> or <c>Outer.Inner</c>. Ordinal,
/// case-sensitive, as type names are.
/// </para>
/// <para>
/// <c>--exclude-test</c> and <c>--exclude-test-category</c> leave single tests out of the classes that are left. A test
/// is named by its class and method (<see cref="LeavesOut"/>), all its rows together, since some runners' own filters
/// know nothing smaller. A category is what the framework itself says it is (inherited, custom and assembly-wide
/// attributes included), so a host reports it and mutato never reads one off an attribute.
/// </para>
/// </summary>
internal sealed class TestSelection
{
    private TestSelection(IReadOnlyList<string> include, IReadOnlyList<string> exclude,
        IReadOnlyList<string> excludeTests, IReadOnlyList<TestCategory> excludeCategories)
    {
        Include = include;
        Exclude = exclude;
        ExcludeTests = excludeTests;
        ExcludeCategories = excludeCategories;
    }

    public IReadOnlyList<string> Include
    {
        get;
    }

    public IReadOnlyList<string> Exclude
    {
        get;
    }

    /// <summary>The <c>--exclude-test</c> patterns.</summary>
    public IReadOnlyList<string> ExcludeTests
    {
        get;
    }

    /// <summary>The <c>--exclude-test-category</c> values.</summary>
    public IReadOnlyList<TestCategory> ExcludeCategories
    {
        get;
    }

    /// <summary>Whether it selects by class at all: without a class pattern every class is in it.</summary>
    public bool ByClass => Include.Count > 0 || Exclude.Count > 0;

    /// <summary>The selection these flag or config values spell, each a comma-separated list; null when they
    /// select every test.</summary>
    public static TestSelection? From(IEnumerable<string?>? include, IEnumerable<string?>? exclude,
        IEnumerable<string?>? excludeTests = null, IEnumerable<string?>? excludeCategories = null)
    {
        var inc = Split(include);
        var exc = Split(exclude);
        var tests = Split(excludeTests);
        var categories = Split(excludeCategories).Select(TestCategory.Parse).Distinct().ToList();
        return inc.Count == 0 && exc.Count == 0 && tests.Count == 0 && categories.Count == 0
            ? null
            : new TestSelection(inc, exc, tests, categories);
    }

    public static TestSelection? From(string? include, string? exclude, string? excludeTests = null,
        string? excludeCategories = null) => From([include], [exclude], [excludeTests], [excludeCategories]);

    /// <summary>The patterns in comma-separated values, trimmed, empties and repeats dropped. A comma inside brackets,
    /// or inside a quoted value within them, belongs to the name it is in, not between two patterns: the constructor
    /// data a host prints after a class (<c>SlowTests(SharedFixture, OtherFixture)</c>, <c>Rows("a,b")</c>) and the
    /// type arguments of a generic one (<c>Fixture&lt;Int32, String&gt;</c>).</summary>
    public static IReadOnlyList<string> Split(IEnumerable<string?>? values) =>
        [
            .. (values ?? []).SelectMany(v => SplitOne(v ?? "")).Select(p => p.Trim()).Where(p => p.Length > 0)
                .Distinct(StringComparer.Ordinal)
        ];

    private static IEnumerable<string> SplitOne(string value)
    {
        var start = 0;
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (quote is not null)
            {
                if (c == '\\')
                {
                    i++; // an escaped character, a quote among them
                }
                else if (c == quote)
                {
                    quote = null;
                }
            }
            else if (depth > 0 && c is '"' or '\'')
            {
                quote = c;
            }
            else if (c is '(' or '<' or '[')
            {
                depth++;
            }
            else if (c is ')' or '>' or ']')
            {
                depth = Math.Max(depth - 1, 0);
            }
            else if (c == ',' && depth == 0)
            {
                yield return value[start..i];
                start = i + 1;
            }
        }

        yield return value[start..];
    }

    /// <summary>Whether a test of this class is in the selection. A test whose class its host can't name is in it
    /// only when nothing is included by name, since no pattern can be said to match it.</summary>
    public bool Matches(string? className)
    {
        if (className is null)
        {
            return Include.Count == 0;
        }

        var full = Normalize(className);
        var dot = full.LastIndexOf('.');
        var bare = dot < 0 ? full : full[(dot + 1)..];
        return (Include.Count == 0 || Include.Any(p => PatternMatches(p, full, bare)))
            && !Exclude.Any(p => PatternMatches(p, full, bare));
    }

    /// <summary>Whether a test is in the selection: its class is, no <c>--exclude-test</c> pattern names it, and it is
    /// in no excluded category.</summary>
    /// <param name="traits">What the framework says the test is marked with, a category under the name
    /// <c>Category</c>.</param>
    public bool Matches(string? className, string? method, IEnumerable<KeyValuePair<string, string>> traits) =>
        Matches(className)
        && !LeavesOut(className, method)
        && (ExcludeCategories.Count == 0 || !traits.Any(t => ExcludeCategories.Any(c => c.Is(t.Key, t.Value))));

    /// <summary>Whether an <c>--exclude-test</c> pattern names this test method: by its full name
    /// (<c>MyLib.Tests.ParserTests.Reads_a_date</c>), its bare class and its name (<c>ParserTests.Reads_a_date</c>), or,
    /// for a pattern with no dot, its name alone. The pattern is taken as written: an F# test's name can hold any
    /// character a class pattern gives a meaning to.</summary>
    public bool LeavesOut(string? className, string? method)
    {
        if (method is null || ExcludeTests.Count == 0)
        {
            return false;
        }

        return ExcludeTests.Any(p => NamesTest(p, className, method));
    }

    private static bool NamesTest(string pattern, string? className, string method)
    {
        if (!pattern.Contains('.') && Glob(pattern, method))
        {
            return true;
        }

        if (className is null)
        {
            return false;
        }

        var full = Normalize(className);
        return Glob(pattern, $"{full}.{method}")
            || Glob(pattern, $"{className}.{method}")
            || Glob(pattern, $"{full[(full.LastIndexOf('.') + 1)..]}.{method}");
    }

    private static bool PatternMatches(string pattern, string full, string bare)
    {
        var p = Normalize(pattern);
        return Glob(p, full) || (!p.Contains('.') && Glob(p, bare));
    }

    /// <summary>A class name as patterns see it: nesting spelled with dots, and a generic class by its declared name,
    /// without the arity metadata gives it (<c>Fixture`1</c>) or the type arguments a host may print
    /// (<c>Fixture&lt;Int32&gt;</c>, <c>Fixture`1[[System.Int32, …]]</c>). Nor the constructor data a host may print
    /// after a class's name (TUnit's <c>SlowTests(SharedFixture)</c>): a pattern spelled with it names the class too.
    /// A type's own name never holds a parenthesis.</summary>
    internal static string Normalize(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        var depth = 0;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is '<' or '[')
            {
                depth++;
            }
            else if (c is '>' or ']')
            {
                depth = Math.Max(depth - 1, 0);
            }
            else if (depth == 0 && c == '(')
            {
                break;
            }
            else if (depth == 0 && c == '`')
            {
                while (i + 1 < name.Length && char.IsAsciiDigit(name[i + 1]))
                {
                    i++;
                }
            }
            else if (depth == 0)
            {
                sb.Append(c == '+' ? '.' : c);
            }
        }
        return sb.ToString();
    }

    /// <summary><c>*</c> matches any run of characters, including none; everything else matches itself.</summary>
    internal static bool Glob(string pattern, string text)
    {
        // The classic two-pointer wildcard match: on a mismatch, back up to just after the last star and let it
        // swallow one more character.
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (p < pattern.Length && pattern[p] == text[t])
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>Each pattern that matches none of <paramref name="classes"/>, as the flag that spells it
    /// (<c>--exclude-test-class X</c>): includes first, then excludes, each in the order given.</summary>
    public IReadOnlyList<string> Unmatched(IEnumerable<string> classes)
    {
        var names = classes.Select(Normalize).Select(full =>
        {
            var dot = full.LastIndexOf('.');
            return (Full: full, Bare: dot < 0 ? full : full[(dot + 1)..]);
        }).ToList();

        bool None(string p) => !names.Any(n => PatternMatches(p, n.Full, n.Bare));

        return
        [
            .. Include.Where(None).Select(p => $"--test-class {p}"),
            .. Exclude.Where(None).Select(p => $"--exclude-test-class {p}"),
        ];
    }

    /// <summary>Each <c>--exclude-test</c> pattern that names none of <paramref name="tests"/>.</summary>
    public IReadOnlyList<string> UnmatchedTests(IReadOnlyCollection<TestMethod> tests) =>
        [.. ExcludeTests.Where(p => !tests.Any(t => NamesTest(p, t.Class, t.Method)))];

    /// <summary>The selection as the flags that spell it, for messages.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Include.Count > 0)
        {
            parts.Add($"--test-class {string.Join(',', Include)}");
        }
        if (Exclude.Count > 0)
        {
            parts.Add($"--exclude-test-class {string.Join(',', Exclude)}");
        }
        if (ExcludeTests.Count > 0)
        {
            parts.Add($"--exclude-test {string.Join(',', ExcludeTests)}");
        }
        if (ExcludeCategories.Count > 0)
        {
            parts.Add($"--exclude-test-category {string.Join(',', ExcludeCategories)}");
        }
        return string.Join(' ', parts);
    }

    /// <summary>The selection as the run history keys it: the same patterns in any order or spelling (repeated flags,
    /// one comma list) are the same selection.</summary>
    public string Key() =>
        $"{string.Join(',', Include.Order(StringComparer.Ordinal))}!{string.Join(',', Exclude.Order(StringComparer.Ordinal))}"
        + (ExcludeTests.Count == 0 ? "" : $"!tests={string.Join(',', ExcludeTests.Order(StringComparer.Ordinal))}")
        + (ExcludeCategories.Count == 0
            ? ""
            : $"!categories={string.Join(',', ExcludeCategories.Select(c => c.ToString().ToLowerInvariant()).Order(StringComparer.Ordinal))}");

    /// <summary>The worker's own command-line spelling of this selection.</summary>
    public IEnumerable<string> WorkerArgs()
    {
        if (Include.Count > 0)
        {
            yield return "--test-class";
            yield return string.Join(',', Include);
        }
        if (Exclude.Count > 0)
        {
            yield return "--exclude-test-class";
            yield return string.Join(',', Exclude);
        }
        if (ExcludeTests.Count > 0)
        {
            yield return "--exclude-test";
            yield return string.Join(',', ExcludeTests);
        }
        if (ExcludeCategories.Count > 0)
        {
            yield return "--exclude-test-category";
            yield return string.Join(',', ExcludeCategories);
        }
    }

    /// <summary>The class a VSTest test case belongs to, from its fully qualified name
    /// (<c>Ns.Class.Method</c>, NUnit's <c>Ns.Fixture(1).Method(2)</c>): everything before the last dot, once the
    /// parenthesised arguments are gone, and the quoted strings in them, whose parentheses aren't the name's. Null for
    /// a name with no dot. Only for an adapter that doesn't say the class itself (the <c>ManagedType</c> property):
    /// a custom test name with a dot in it reads as part of the class.</summary>
    public static string? ClassOfQualifiedName(string fullyQualifiedName)
    {
        var s = WithoutArguments(fullyQualifiedName);
        var dot = s.LastIndexOf('.');
        return dot <= 0 ? null : s[..dot];
    }

    /// <summary>The method half of <see cref="ClassOfQualifiedName"/>, under the same limits: what follows the last
    /// dot, or the whole of a name with none.</summary>
    public static string MethodOfQualifiedName(string fullyQualifiedName)
    {
        var s = WithoutArguments(fullyQualifiedName);
        return s[(s.LastIndexOf('.') + 1)..];
    }

    private static string WithoutArguments(string fullyQualifiedName)
    {
        var bare = new System.Text.StringBuilder(fullyQualifiedName.Length);
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < fullyQualifiedName.Length; i++)
        {
            var c = fullyQualifiedName[i];
            if (quote is not null)
            {
                if (c == '\\')
                {
                    i++; // an escaped character, a quote among them
                }
                else if (c == quote)
                {
                    quote = null;
                }
            }
            else if (depth > 0 && c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
            }
            else if (depth == 0)
            {
                bare.Append(c);
            }
        }

        return bare.ToString();
    }

    /// <summary>xUnit's native console arguments (<c>-class</c>, <c>-class-</c>) that run exactly this selection,
    /// resolved over <paramref name="classes"/> (<see cref="CandidateClasses"/>). Exact names only: xUnit's own
    /// wildcards work at the ends of a name and nowhere else. -class is an OR and -class- an AND, so either list
    /// alone runs exactly the selection; the shorter keeps the command line short. -class- arrived in xUnit v3 2.0,
    /// so an older suite always gets the include list.</summary>
    public string[] XunitClassArgs(IReadOnlyList<string> classes, Version? xunitCore)
    {
        if (!ByClass)
        {
            return [];
        }

        var selected = classes.Where(c => Matches(c)).ToList();
        if (selected.Count == 0)
        {
            return ["-class", NoClass];
        }

        var excluded = classes.Where(c => !Matches(c)).ToList();
        return excluded.Count < selected.Count && xunitCore?.Major >= 2
            ? [.. excluded.SelectMany(c => new[] { "-class-", c })]
            : [.. selected.SelectMany(c => new[] { "-class", c })];
    }

    /// <summary>xUnit's MTP options (<c>--filter-class</c>, <c>--filter-not-class</c>, each taking several names) that
    /// run exactly this selection, resolved over <paramref name="classes"/>: the same exact-name lists as
    /// <see cref="XunitClassArgs"/>, in the adapter's spelling.</summary>
    public string[] XunitMtpClassArgs(IReadOnlyList<string> classes)
    {
        if (!ByClass)
        {
            return [];
        }

        var selected = classes.Where(c => Matches(c)).ToList();
        if (selected.Count == 0)
        {
            return ["--filter-class", NoClass];
        }

        var excluded = classes.Where(c => !Matches(c)).ToList();
        return excluded.Count == 0 ? []
            : excluded.Count < selected.Count ? ["--filter-not-class", .. excluded]
                : ["--filter-class", .. selected];
    }

    /// <summary>The methods of the selected classes that <c>--exclude-test</c> names, as a runner spells them
    /// (<c>Ns.Outer+Inner.Method</c>). Those of a class the selection leaves out need no naming.</summary>
    private List<string> LeftOutMethods(TestCandidates tests) => ExcludeTests.Count == 0
        ? []
        : [
            .. tests
                .Methods
                .Where(t => Matches(t.Class) && LeavesOut(t.Class, t.Method))
                .Select(t => $"{t.Class}.{t.Method}")
        ];

    /// <summary>xUnit's native console arguments for the whole selection: <see cref="XunitClassArgs"/>, less the
    /// methods and traits it leaves out. xUnit ANDs its exclusions with everything else it is given. The <c>-method-</c>
    /// spelling arrived with <c>-class-</c>, in xUnit v3 2.0.</summary>
    public string[] XunitArgs(TestCandidates tests, Version? xunitCore)
    {
        var (method, trait) = xunitCore?.Major >= 2 ? ("-method-", "-trait-") : ("-nomethod", "-notrait");
        return
        [
            .. XunitClassArgs(tests.Classes, xunitCore),
            .. LeftOutMethods(tests).SelectMany(m => new[] { method, m }),
            .. ExcludeCategories.SelectMany(c => new[] { trait, c.Pair }),
        ];
    }

    /// <summary>xUnit's MTP options for the whole selection, as <see cref="XunitArgs"/>.</summary>
    public string[] XunitMtpArgs(TestCandidates tests)
    {
        var methods = LeftOutMethods(tests);
        return
        [
            .. XunitMtpClassArgs(tests.Classes),
            .. methods.Count == 0 ? (string[])[] : ["--filter-not-method", .. methods],
            .. ExcludeCategories.Count == 0
                ? (string[])[]
                : ["--filter-not-trait", .. ExcludeCategories.Select(c => c.Pair)],
        ];
    }

    /// <summary>MSTest's filter expression for the whole selection; null when it needs none.</summary>
    public string? MSTestFilter(TestCandidates tests)
    {
        List<string> parts =
        [
            .. LeftOutMethods(tests).Select(m => $"FullyQualifiedName!={EscapeFilter(m)}"),
            .. ExcludeCategories.Select(c =>
                $"{(c.IsPlain ? "TestCategory" : EscapeFilter(c.Name))}!={EscapeFilter(c.Value)}"),
        ];
        if (MSTestClassFilter(tests.Classes) is { } classes)
        {
            parts.Insert(0, parts.Count == 0 ? classes : $"({classes})");
        }

        return parts.Count == 0 ? null : string.Join('&', parts);
    }

    // The characters a VSTest filter expression reads as operators.
    private static string EscapeFilter(string value) => Escape(value, @"\()&|=!~");

    private static string Escape(string value, string special) =>
        string.Concat(value.Select(c => special.Contains(c) ? $"\\{c}" : c.ToString()));

    public string? MSTestClassFilter(IReadOnlyList<string> classes)
    {
        if (!ByClass)
        {
            return null;
        }

        var selected = classes.Where(Matches).ToArray();
        return selected.Length == 0 ? $"ClassName={NoClass}"
            : selected.Length == classes.Count ? null
                : string.Join('|', selected.Select(c => "ClassName=" + c));
    }

    /// <summary>A class name no test class has, for a filter that must run nothing.</summary>
    private const string NoClass = "MutatoNoTestClassMatchesTheSelection";

    /// <summary>
    /// TUnit's tree filter (<c>/assembly/namespace/class/method</c>) for the selected classes. A segment takes
    /// alternatives (<c>(A)|(B)</c>) and negations (<c>(*)&amp;(!A)</c>) but a whole path doesn't, so the class segment
    /// either lists the selected class names or leaves out the others by name, whichever is shorter: a filter that
    /// lists thousands of classes is too long for one command-line argument. The namespace segment is a wildcard — or
    /// the selected namespaces, when a class outside the selection shares a name with one in it, which no negation of
    /// that name can leave out alone. If even that can't separate them, the run is refused: running the unselected
    /// class too would let it decide verdicts.
    /// <para>
    /// TUnit names a nested class's segment by its whole nesting, <c>Outer+Inner</c>, from 1.13.11 on, before any
    /// release that takes a segment's alternatives (1.46): the bare <c>Inner</c> matches no test there.
    /// </para>
    /// </summary>
    public string TUnitTreeFilter(IReadOnlyList<string> classes)
    {
        if (!ByClass)
        {
            return "/*/*/*/*";
        }

        var selected = classes.Where(c => Matches(c)).ToList();
        if (selected.Count == 0)
        {
            return $"/*/*/{NoClass}/*";
        }

        static (string Ns, string Name) Parts(string c)
        {
            // TUnit's namespace segment is the outermost type's namespace; its class segment the nesting below it.
            var nesting = c.Split('+');
            var dot = nesting[0].LastIndexOf('.');
            var ns = dot < 0 ? "" : nesting[0][..dot];
            nesting[0] = nesting[0][(dot + 1)..];
            // A generic class by its declared name: TUnit's class segment has no arity.
            return (ns, string.Join('+', nesting.Select(Normalize)));
        }

        var picked = selected.Select(Parts).ToList();
        var names = picked.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var unselected = classes.Where(c => !Matches(c)).Select(Parts).Where(u => names.Contains(u.Name)).ToList();

        static string Alternatives(IEnumerable<string> xs) =>
            string.Join('|',
                xs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(x => $"({EscapeTree(x)})"));

        if (unselected.Count == 0)
        {
            var left = classes.Where(c => !Matches(c)).Select(c => Parts(c).Name).ToList();
            if (left.Count == 0)
            {
                return "/*/*/*/*";
            }

            var listed = $"/*/*/{Alternatives(names)}/*";
            var negated =
                $"/*/*/(*)&{string.Join('&', left.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(x => $"(!{EscapeTree(x)})"))}/*";
            // Shorter on the command line, which holds bytes.
            return System.Text.Encoding.UTF8.GetByteCount(negated) < System.Text.Encoding.UTF8.GetByteCount(listed)
                ? negated
                : listed;
        }

        var namespaces = picked.Select(p => p.Ns).ToHashSet(StringComparer.Ordinal);
        if (unselected.Any(u => namespaces.Contains(u.Ns)) || namespaces.Contains(""))
        {
            var clash = unselected.First(u => namespaces.Contains(u.Ns) || namespaces.Contains(""));
            throw new InvalidOperationException(
                $"{Describe()} can't be passed to TUnit's tree filter for the cold runs: it selects a class named {clash.Name}, "
                + $"and leaves out another of that name{(clash.Ns.Length > 0 ? $" in {clash.Ns}" : "")} that the filter can't tell apart from it. "
                + "Select or exclude both, or rename one");
        }

        return $"/*/{Alternatives(namespaces)}/{Alternatives(names)}/*";
    }

    /// <summary>TUnit's tree filter for the whole selection: <see cref="TUnitTreeFilter(IReadOnlyList{string})"/> with
    /// the method segment narrowed (<c>(*[Category!=Slow])&amp;(!Reads_a_date)</c>). The filter names a method without
    /// its class, so leaving out a method whose name a kept test shares is refused, as a class of a shared name is.
    /// </summary>
    public string TUnitTreeFilter(TestCandidates tests)
    {
        var path = TUnitTreeFilter(tests.Classes);
        if (ExcludeTests.Count == 0 && ExcludeCategories.Count == 0)
        {
            return path;
        }

        var kept = tests.Methods.Where(t => ExcludeTests.Count > 0 && Matches(t.Class)).ToLookup(
            t => LeavesOut(t.Class, t.Method));
        var names = kept[true].Select(t => t.Method).Distinct(StringComparer.Ordinal).ToList();
        if (kept[false].FirstOrDefault(t => names.Contains(t.Method)) is { } clash)
        {
            throw new InvalidOperationException(
                $"{Describe()} can't be passed to TUnit's tree filter for the cold runs: it leaves out a test named {clash.Method}, "
                + $"and keeps another of that name in {clash.Class} that the filter can't tell apart from it. "
                + "Leave out both (--exclude-test " + clash.Method + "), leave out its class, or rename one");
        }

        var properties = ExcludeCategories.Select(c => $"{EscapeTree(c.Name)}!={EscapeTree(c.Value)}").ToList();
        var any = properties.Count switch
        {
            0 => "*",
            1 => $"*[{properties[0]}]",
            _ => $"*[{string.Join('&', properties.Select(p => $"({p})"))}]",
        };
        // A property expression applies to one operand, so it sits on the wildcard and the names are taken from that.
        var method = names.Count == 0 ? any
            : string.Join('&', names.Select(n => $"(!{EscapeTree(n)})").Prepend($"({any})"));
        return path[..^1] + method;
    }

    // The characters the tree filter reads as its own.
    private static string EscapeTree(string value) => Escape(value, @"\/()[]&|=!*");

    /// <summary>
    /// Every type in the test assembly that could hold tests, as a runner names it (<c>Ns.Outer+Inner</c>), read
    /// from metadata so nothing is loaded: the universe a cold exec's class list is resolved over. Compiler-generated
    /// types, interfaces and abstract classes are left out; a static class stays, since a framework may run static
    /// test methods.
    /// </summary>
    public static IReadOnlyList<string> CandidateClasses(string testDll)
    {
        using var stream = File.OpenRead(testDll);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var names = new List<string>();
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            var attrs = type.Attributes;
            var isStatic = (attrs & TypeAttributes.Abstract) != 0 && (attrs & TypeAttributes.Sealed) != 0;
            if ((attrs & TypeAttributes.Interface) != 0 || ((attrs & TypeAttributes.Abstract) != 0 && !isStatic))
            {
                continue;
            }

            if (FullName(md, type) is { } name)
            {
                names.Add(name);
            }
        }

        return names;
    }

    internal static string? FullName(MetadataReader md, TypeDefinition type)
    {
        var name = md.GetString(type.Name);
        if (name.Contains('<'))
        {
            return null; // <Module>, <>c, <PrivateImplementationDetails>, and the types nested in them
        }

        var declaring = type.GetDeclaringType();
        if (!declaring.IsNil)
        {
            return FullName(md, md.GetTypeDefinition(declaring)) is { } outer ? $"{outer}+{name}" : null;
        }

        var ns = md.GetString(type.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }
}

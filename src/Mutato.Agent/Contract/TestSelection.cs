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
/// </summary>
internal sealed class TestSelection
{
    private TestSelection(IReadOnlyList<string> include, IReadOnlyList<string> exclude)
    {
        Include = include;
        Exclude = exclude;
    }

    public IReadOnlyList<string> Include
    {
        get;
    }

    public IReadOnlyList<string> Exclude
    {
        get;
    }

    /// <summary>The selection these flag or config values spell, each a comma-separated list; null when they
    /// select every test.</summary>
    public static TestSelection? From(IEnumerable<string?>? include, IEnumerable<string?>? exclude)
    {
        var inc = Split(include);
        var exc = Split(exclude);
        return inc.Count == 0 && exc.Count == 0 ? null : new TestSelection(inc, exc);
    }

    public static TestSelection? From(string? include, string? exclude) => From([include], [exclude]);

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
        return string.Join(' ', parts);
    }

    /// <summary>The selection as the run history keys it: the same patterns in any order or spelling (repeated flags,
    /// one comma list) are the same selection.</summary>
    public string Key() =>
        $"{string.Join(',', Include.Order(StringComparer.Ordinal))}!{string.Join(',', Exclude.Order(StringComparer.Ordinal))}";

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
    }

    /// <summary>The class a VSTest test case belongs to, from its fully qualified name
    /// (<c>Ns.Class.Method</c>, NUnit's <c>Ns.Fixture(1).Method(2)</c>): everything before the last dot, once the
    /// parenthesised arguments are gone, and the quoted strings in them, whose parentheses aren't the name's. Null for
    /// a name with no dot. Only for an adapter that doesn't say the class itself (the <c>ManagedType</c> property):
    /// a custom test name with a dot in it reads as part of the class.</summary>
    public static string? ClassOfQualifiedName(string fullyQualifiedName)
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

        var s = bare.ToString();
        var dot = s.LastIndexOf('.');
        return dot <= 0 ? null : s[..dot];
    }

    /// <summary>xUnit's native console arguments (<c>-class</c>, <c>-class-</c>) that run exactly this selection,
    /// resolved over <paramref name="classes"/> (<see cref="CandidateClasses"/>). Exact names only: xUnit's own
    /// wildcards work at the ends of a name and nowhere else. -class is an OR and -class- an AND, so either list
    /// alone runs exactly the selection; the shorter keeps the command line short. -class- arrived in xUnit v3 2.0,
    /// so an older suite always gets the include list.</summary>
    public string[] XunitClassArgs(IReadOnlyList<string> classes, Version? xunitCore)
    {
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

    public string? MSTestClassFilter(IReadOnlyList<string> classes)
    {
        var selected = classes.Where(Matches).ToArray();
        return selected.Length == 0 ? $"ClassName={NoClass}"
            : selected.Length == classes.Count ? null
                : string.Join('|', selected.Select(c => "ClassName=" + c));
    }

    /// <summary>A class name no test class has, for a filter that must run nothing.</summary>
    private const string NoClass = "MutatoNoTestClassMatchesTheSelection";

    /// <summary>
    /// TUnit's tree filter (<c>/assembly/namespace/class/method</c>) for the selected classes. A segment takes
    /// alternatives (<c>(A)|(B)</c>) but a whole path doesn't, so the class segment lists class names and the
    /// namespace segment is a wildcard — or the selected namespaces, when a class outside the selection shares a
    /// name with one in it. If even that can't separate them, the run is refused: running the unselected
    /// class too would let it decide verdicts.
    /// <para>
    /// TUnit names a nested class's segment by its whole nesting, <c>Outer+Inner</c>, from 1.13.11 on, before any
    /// release that takes a segment's alternatives (1.46): the bare <c>Inner</c> matches no test there.
    /// </para>
    /// </summary>
    public string TUnitTreeFilter(IReadOnlyList<string> classes)
    {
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
            string.Join('|', xs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(x => $"({x})"));

        if (unselected.Count == 0)
        {
            return $"/*/*/{Alternatives(names)}/*";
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

    private static string? FullName(MetadataReader md, TypeDefinition type)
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

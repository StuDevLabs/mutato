using System.Globalization;
using Mutato.Cli.History;
using Mutato.Cli.Model;
using Mutato.Cli.Records;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Coverage;

/// <summary>The coverage pass's file artifacts, parsed. <see cref="Map"/>: mutant id →
/// covering test uids. <see cref="CaseMs"/> (sidecar .time): per-case baseline durations
/// (ms) for the adaptive timeout. <see cref="CaseEnvelope"/> (sidecar .budget): per-test
/// max magnitude reported through the cooperative budget guard — only present when the
/// tests route through an adapter (e.g. the auto-wrapped GuardedTimeProvider); turned
/// into a per-mutant ceiling so a mutant that inflates an operation is killed at the
/// report site (no hang, no respawn) instead of at the outer timeout.</summary>
internal sealed record CoverageData(
    Dictionary<int, string[]> Map,
    Dictionary<string, double> CaseMs,
    Dictionary<string, double> CaseEnvelope)
{
    /// <summary>No test, and no code run outside any test ("*"), reached a mutant: every row is empty, or there is
    /// none. Behind a green baseline that is an adapter running the tests out of process, or tests that never call
    /// into the target; either way nothing the run could score was seen to run.</summary>
    public bool ReachedNothing => Map.Values.All(uids => uids.Length == 0);

    /// <summary>Mutants with a hit that ran off its test's async flow, attributed to the test the host
    /// was running at the time (<see cref="MutantContext.RunningTest"/>), each with the tests that reached it only
    /// that way: none when each of them reached it on its own flow too. Those tests are in <see cref="Map"/>; the
    /// markers themselves aren't.</summary>
    public Dictionary<int, string[]> OffFlow
    {
        get; init;
    } = new();

    /// <summary><see cref="OffFlow"/> for <paramref name="mutants"/> alone.</summary>
    public IReadOnlyDictionary<int, string[]> OffFlowOf(IEnumerable<Mutant> mutants) =>
        mutants.ToDictionary(m => m.Id, m => OffFlow[m.Id]);

    /// <summary>Mutants the coverage pass saw run under a type initializer, beside whichever test triggered it
    /// (<see cref="MutantContext.TypeInit"/>). What that code built there is cached for the process, so tests that only
    /// read it cover the mutant without the pass crediting them. The marker itself isn't in <see cref="Map"/>.</summary>
    public HashSet<int> TypeInit
    {
        get; init;
    } = new();

    /// <summary>Test uid → display name, from the <c>.names</c> sidecar. Empty when the host named nothing.
    /// </summary>
    public TestNames Names
    {
        get; init;
    } = new(new Dictionary<string, string>());

    /// <summary>Test uid -> its class, from the <c>.classes</c> sidecar: only the cases whose host said.
    /// </summary>
    public IReadOnlyDictionary<string, string> Classes
    {
        get; init;
    } = new Dictionary<string, string>();

    /// <summary>The class and assembly set-up the coverage pass timed inside the tests that carried it, from the
    /// <c>.setup</c> sidecar.</summary>
    public SetUpAllowance SetUp
    {
        get; init;
    } = SetUpAllowance.None;

    /// <summary>The tests that ran in the coverage pass but never passed, from the <c>.skip</c> sidecar: they
    /// skip themselves at run time, so a mutant run can't count them as passed either.</summary>
    public IReadOnlySet<string> Skipped
    {
        get; init;
    } = new HashSet<string>();

    /// <summary>A test's name in the reports: its host's display name, led by its class where the host named a
    /// class the name leaves out (NUnit's and TUnit's display name is the bare method); for a test its host named by
    /// its uid alone, or not at all, the uid as <see cref="ReportTests.WithoutIndexSegments"/> reads it. Display only:
    /// the history and the reports' ids keep the uid.</summary>
    public string ReportNameOf(string uid)
    {
        var name = Names.NameOf(uid);
        if (name == uid)
        {
            return ReportTests.WithoutIndexSegments(uid);
        }

        return Classes.GetValueOrDefault(uid) is { Length: > 0 } cls
            && !name.StartsWith(cls + ".", StringComparison.Ordinal)
            ? $"{cls}.{name}"
            : name;
    }

    /// <summary>Every test this suite's reports can name: each the coverage pass ran or saw cover a mutant, and each in
    /// <paramref name="killers"/> (the tests its verdicts name), as <see cref="ReportNameOf"/> names it. With
    /// <paramref name="suite"/>, each id is led by it, as a run with several suites ids its tests
    /// (<see cref="SuiteVerdicts.Named"/>).</summary>
    public List<ReportTest> TestsForReport(IEnumerable<string> killers, string? suite = null) => Names.Uids
        .Concat(CaseMs.Keys)
        .Concat(Map.Values.SelectMany(u => u))
        .Concat(killers)
        .Where(u => u != CoverageMap.Sentinel)
        .Distinct(StringComparer.Ordinal)
        .Select(u => new ReportTest(suite is null ? u : SuiteVerdicts.Named(suite, u), ReportNameOf(u)))
        .OrderBy(t => t.Name, StringComparer.Ordinal)
        .ThenBy(t => t.Id, StringComparer.Ordinal)
        .ToList();
}

/// <summary>Parsing and partitioning of the coverage pass's artifacts — the tab-separated
/// coverage file plus its .time/.budget sidecars, and the covered/uncovered split the warm
/// sweep schedules from.</summary>
internal static class CoverageMap
{
    /// <summary>The process sentinel in a mutant's coverage row: it ran where no test was attributable
    /// (fixture construction, host startup, a thread the test context doesn't reach). Not a test uid.</summary>
    public const string Sentinel = "*";

    public static CoverageData Load(string covFile)
    {
        var map = new Dictionary<int, string[]>();
        var offFlow = new Dictionary<int, string[]>();
        var typeInit = new HashSet<int>();
        foreach (var l in File.ReadLines(covFile))
        {
            var sp = l.Split('\t');
            var id = int.Parse(sp[0]);
            var uids = sp.Skip(1).Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
            if (uids.Remove(MutantContext.TypeInit))
            {
                typeInit.Add(id);
            }
            if (uids.Remove(MutantContext.OffFlow))
            {
                // The mark counts only beside its test, so a uid that starts like one stays a uid.
                var only = uids.Where(u => uids.Contains(MutantContext.OffFlowOnly(u))).ToArray();
                uids.ExceptWith(only.Select(MutantContext.OffFlowOnly));
                offFlow[id] = only;
            }
            map[id] = [.. uids];
        }
        var caseMs = new Dictionary<string, double>();
        if (File.Exists(covFile + ".time"))
        {
            foreach (var l in File.ReadLines(covFile + ".time"))
            {
                var sp = l.Split('\t');
                if (sp.Length == 2 && double.TryParse(
                        sp[1],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var ms))
                {
                    caseMs[sp[0]] = ms;
                }
            }
        }
        var caseEnvelope = new Dictionary<string, double>();
        if (File.Exists(covFile + ".budget"))
        {
            foreach (var l in File.ReadLines(covFile + ".budget"))
            {
                var sp = l.Split('\t');
                if (sp.Length == 2 && double.TryParse(
                        sp[1],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var v))
                {
                    caseEnvelope[sp[0]] = v;
                }
            }
        }
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (File.Exists(covFile + ".names"))
        {
            foreach (var l in File.ReadLines(covFile + ".names"))
            {
                var tab = l.IndexOf('\t');
                if (tab > 0)
                {
                    names[l[..tab]] = TestNames.Unescape(l[(tab + 1)..]);
                }
            }
        }
        // Best-effort: the classes only shape a hint, which falls back to reading a qualified name.
        var classes = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(covFile + ".classes"))
            {
                foreach (var l in File.ReadLines(covFile + ".classes"))
                {
                    var tab = l.IndexOf('\t');
                    if (tab > 0 && tab < l.Length - 1)
                    {
                        classes[l[..tab]] = l[(tab + 1)..];
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            classes.Clear();
        }
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(covFile + ".skip"))
        {
            skipped.UnionWith(File.ReadLines(covFile + ".skip").Where(l => l.Length > 0));
        }

        return new CoverageData(map, caseMs, caseEnvelope)
        {
            OffFlow = offFlow,
            TypeInit = typeInit,
            SetUp = SetUpAllowance.Read(covFile + ".setup"),
            Names = new TestNames(names),
            Classes = classes,
            Skipped = skipped,
        };
    }

    /// <summary>Which warm mutants owe a cold run and which only a fresh-worker reread. Any "*" in a row
    /// makes it warm-first: something ran with no test running, and only a cold run replays that.
    /// Off-flow means hit off its test's async flow while a test was running, and never with none: the
    /// test is named, so a warm run replays it all. A mutant hit both ways is warm-first, never off-flow.
    /// <para>A mutant hit under a type initializer (<see cref="CoverageData.TypeInit"/>) is warm-first too: what
    /// that code built is cached for the process, and every test that only reads it covers the mutant uncredited, so
    /// only a cold full-suite run replays them all. One in <paramref name="firstTouch"/> is left to the
    /// first-touch scan, which decides code that runs only once per process.</para></summary>
    public static (List<Mutant> WarmFirst, List<Mutant> OffFlow) RouteByAttribution(
        IEnumerable<Mutant> warm,
        CoverageData coverage,
        IReadOnlySet<int>? firstTouch = null)
    {
        var warmFirst = new List<Mutant>();
        var offFlow = new List<Mutant>();
        foreach (var m in warm)
        {
            if (coverage.Map.TryGetValue(m.Id, out var u) && u.Contains(Sentinel))
            {
                warmFirst.Add(m);
            }
            else if (coverage.TypeInit.Contains(m.Id) && firstTouch?.Contains(m.Id) != true)
            {
                warmFirst.Add(m);
            }
            else if (coverage.OffFlow.ContainsKey(m.Id))
            {
                offFlow.Add(m);
            }
        }
        return (warmFirst, offFlow);
    }

    /// <summary>Split the warm set by coverage: covered mutants are returned for the sweep;
    /// uncovered ones are scored NoCoverage right here (no test executes them — nothing to
    /// run).</summary>
    public static List<Mutant> MarkCoverage(List<Mutant> warm, Dictionary<int, string[]> covMap, VerdictLedger ledger)
    {
        var covered = new List<Mutant>();
        foreach (var m in warm)
        {
            if (covMap.TryGetValue(m.Id, out var u) && u.Length > 0)
            {
                covered.Add(m);
            }
            else
            {
                ledger.Record(m.Id, MutantStatus.NoCoverage);
            }
        }
        return covered;
    }
}

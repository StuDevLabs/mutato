using System.Globalization;

namespace Mutato.Cli;

/// <summary>
/// The set-up a framework runs inside a test, as the coverage pass measured it (the <c>.setup</c> sidecar): MSTest and
/// TUnit run class and assembly set-up inside the first test that needs it, after reporting that test started, so a
/// warm run's carrier spends the set-up on its own clock. Each scope's allowance is the longest its carriers took in
/// the coverage pass, their own code included. A class scope belongs to the tests of the class; the assembly scope,
/// <see cref="Assembly"/>, to every test. A run's budgets grow by the set-up its tests may carry, so a slow fixture
/// doesn't read as a test overstaying its budget.
/// </summary>
internal sealed class SetUpAllowance
{
    /// <summary>The assembly scope: set-up the run's first test carries, whichever it is.</summary>
    public const string Assembly = "*";

    private const string ScopeLine = "S", MemberLine = "T";

    private readonly Dictionary<string, double> scopeMs;
    private readonly Dictionary<string, string> scopeOf;

    public SetUpAllowance(Dictionary<string, double> scopeMs, Dictionary<string, string> scopeOf)
    {
        this.scopeMs = scopeMs;
        this.scopeOf = scopeOf;
    }

    public static SetUpAllowance None
    {
        get;
    } = new(new Dictionary<string, double>(), new Dictionary<string, string>());

    /// <summary>The set-up <paramref name="uid"/> may carry when it runs first: its class's, and the assembly's.
    /// </summary>
    public double TestMs(string uid) =>
        (scopeOf.TryGetValue(uid, out var scope) ? scopeMs.GetValueOrDefault(scope) : 0)
        + scopeMs.GetValueOrDefault(Assembly);

    /// <summary>The set-up a run of <paramref name="tests"/> may spend: each of their classes' once, and the
    /// assembly's.</summary>
    public double RunMs(IReadOnlyList<string> tests)
    {
        if (tests.Count == 0 || scopeMs.Count == 0)
        {
            return 0;
        }

        var scopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uid in tests)
        {
            if (scopeOf.TryGetValue(uid, out var scope))
            {
                scopes.Add(scope);
            }
        }

        return scopes.Sum(scopeMs.GetValueOrDefault) + scopeMs.GetValueOrDefault(Assembly);
    }

    /// <summary>The sidecar's lines: a scope's allowance, then each test of a class scope.</summary>
    public static IEnumerable<string> Lines(IEnumerable<(string Scope, double Ms, IEnumerable<string> Tests)> scopes)
    {
        foreach (var (scope, ms, tests) in scopes)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{ScopeLine}\t{scope}\t{ms:F1}");
            foreach (var uid in tests)
            {
                yield return $"{MemberLine}\t{uid}\t{scope}";
            }
        }
    }

    /// <summary>The sidecar read back; <see cref="None"/> when there is none or it can't be read.</summary>
    public static SetUpAllowance Read(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return None;
            }

            var scopeMs = new Dictionary<string, double>(StringComparer.Ordinal);
            var scopeOf = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Split('\t');
                if (parts.Length != 3)
                {
                    continue;
                }

                if (parts[0] == ScopeLine
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
                {
                    scopeMs[parts[1]] = ms;
                }
                else if (parts[0] == MemberLine)
                {
                    scopeOf[parts[1]] = parts[2];
                }
            }

            return new SetUpAllowance(scopeMs, scopeOf);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return None;
        }
    }
}

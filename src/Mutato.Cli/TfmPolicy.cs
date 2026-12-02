using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mutato.Cli;

// The target-framework negotiation policy: pure decisions over a TFM list. BuildTooling's
// DetectTfms supplies the array (an MSBuild property read); everything here decides over it
// without touching MSBuild or a process, so every rule is pinnable by a table-driven test.
internal static class TfmPolicy
{
    static void Say(string s) => Console.WriteLine(s);

    // Parse a ".NETCoreApp" TFM (netN.M, or netcoreappN.M before .NET 5) into (major, minor); null
    // for netstandard/net4x/etc., which can't host the in-process warm worker. netcoreapp3.1 is
    // (3, 1), so it orders below net5.0 and is loadable on any newer host (#681).
    static (int, int)? Ver(string tfm)
    {
        var m = Regex.Match(tfm, @"^net(?:coreapp)?(\d+)\.(\d+)$", RegexOptions.IgnoreCase);
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    // A .NET Framework TFM (net20 … net481): a dotless netNN[N]. The warm host can't load one, and a
    // test project's nearest-TFM reference to a target never picks one when anything else is listed.
    static bool IsFramework(string tfm) => Regex.IsMatch(tfm, @"^net\d{2,3}$", RegexOptions.IgnoreCase);

    // Parse netstandardN.M into (major, minor); null for anything else.
    static (int, int)? StandardVer(string tfm)
    {
        var m = Regex.Match(tfm, @"^netstandard(\d+)\.(\d+)$", RegexOptions.IgnoreCase);
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    // A .NET Standard 1.x TFM: it has no AppDomain, which the runtime mutato compiles into the target
    // (__MutantContext.g.cs) keeps its shared state in, so the target can't be instrumented for it (#767).
    static bool IsStandard1(string tfm) => StandardVer(tfm) is (1, _);

    // The first TFM that isn't .NET Framework, passing over a .NET Standard 1.x one while another is
    // listed; the fallback when no .NET (Core) TFM decides.
    static string? FirstNonFramework(IEnumerable<string> tfms) =>
        tfms.FirstOrDefault(t => !IsFramework(t) && !IsStandard1(t)) ?? tfms.FirstOrDefault(t => !IsFramework(t));

    // The refusal for a target TFM that the injected runtime can't compile for: .NET Standard 1.x lacks
    // AppDomain, so the instrumented build fails with CS0103 and mutato builds the target unmutated, with
    // nothing to score (#767). Checked once the TFM is chosen, which passes over 1.x whenever the target
    // builds for anything the tests could load instead. Null when tf is fine.
    public static string? UnsupportedTarget(string tf, string project) =>
        !IsStandard1(tf)
            ? null
            : $"{project} builds for {tf}, and mutato can't instrument a .NET Standard 1.x target: the mutant runtime "
              + "it compiles into the target needs AppDomain (netstandard2.0 and later). Retarget the project to "
              + "netstandard2.0 for the run.";

    // The newest .NET Standard a .NET (Core) runtime of this version implements.
    static (int, int) MaxStandard((int Major, int Minor) runtime) => runtime.Major switch
    {
        >= 3 => (2, 1),
        2 => (2, 0),
        1 => (1, 6),
        _ => (0, 0),
    };

    // The TFM of tfms that a consumer on runtime references, by NuGet's nearest-TFM rule over
    // full versions: the newest .NET TFM no newer than the runtime (netcoreapp2.2 is not for a
    // 2.1 consumer), else the newest .NET Standard the runtime implements (netstandard2.0 serves
    // netcoreapp2.1 where netcoreapp3.1 can't). Null when it can consume none of them.
    static string? Nearest(IEnumerable<string> tfms, (int, int) runtime) =>
        tfms.Where(t => Ver(t) is { } v && v.CompareTo(runtime) <= 0).OrderBy(Ver).LastOrDefault()
        ?? tfms.Where(t => StandardVer(t) is { } v && v.CompareTo(MaxStandard(runtime)) <= 0)
            .OrderBy(StandardVer)
            .LastOrDefault();

    // The refusal for a test project that targets only .NET Framework: the run would build it, load
    // nothing on the .NET host and report "the suite discovers no tests", which points at the
    // suite's setup rather than at the framework (#681). Null when any TFM is something else.
    public static string? FrameworkOnlyTests(string[] testsTfms, string testsProject, int? hostMajor = null) =>
        testsTfms.Length == 0 || !testsTfms.All(IsFramework)
            ? null
            : $"{testsProject} targets only .NET Framework ({string.Join(";", testsTfms)}): mutato runs the tests "
              + $"in-process on .NET {hostMajor ?? Environment.Version.Major}, which can't load a .NET Framework test "
              + "assembly. Add a .NET TargetFramework (net8.0, say) to the test project to mutation-test it.";

    // Resolve which TFM of the TARGET to actually build/instrument. An explicit --tf (or
    // config tf) commonly names the *test* runtime (e.g. net10.0) — but the library under
    // test frequently maxes out below that (netstandard2.0;net8.0;net9.0 is typical), and
    // ProjectReference nearest-TFM negotiation then compiles it as, say, net9.0. Honour the
    // request only if the target genuinely produces it; otherwise fall back to the nearest
    // compatible target TFM (never a newer major than requested) so the obj path mutato
    // derives — and deletes to force re-instrumentation — matches what MSBuild really builds.
    // Without this, a warm-obj re-run derives a phantom obj/<requested-tf>/ path, can't delete
    // the real assembly, and the target's Csc is skipped as up-to-date -> "no mutant catalog".
    public static string Resolve(string[] targetTfms, string? requested, string? testsDll, string? pinned = null,
        string? testsTf = null, int? hostMajor = null)
    {
        if (requested is null)
        {
            // No explicit --tf: honour the TFM the test's ProjectReference pins on the target
            // (over the library's max) so the obj path mutato derives matches what the test
            // actually consumes — a multi-target lib whose test pins the LOWER TFM otherwise
            // instruments the max, derives a phantom obj/<max>/ path, and the real (pinned) obj
            // assembly stays up-to-date -> the target's Csc is skipped -> "no mutant catalog" (#78).
            if (pinned is not null && targetTfms.Contains(pinned))
            {
                Say($"  honouring the TFM the test pins on the target: {pinned} " +
                    $"(target TFMs: {string.Join(";", targetTfms)})");
                return pinned;
            }
            return Pick(targetTfms, testsDll, testsTf, hostMajor);
        }

        // TFMs are case-insensitive (Stryker configs write "NET10.0"); answer in the target's own
        // spelling, which is the one its obj/bin paths use.
        if (targetTfms.FirstOrDefault(t => t.Equals(requested, StringComparison.OrdinalIgnoreCase)) is { } same)
        {
            return same;
        }

        // Map the requested runtime onto the target TFM a consumer on it references (Nearest: never
        // a newer version than requested); else the newest modern TFM; else the first that isn't
        // .NET Framework (nor .NET Standard 1.x, while another is listed); else the first entry.
        var actual = (Ver(requested) is { } req ? Nearest(targetTfms, req) : null)
                     ?? targetTfms.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault()
                     ?? FirstNonFramework(targetTfms)
                     ?? targetTfms[0];
        Say($"  ! target has no {requested} build; instrumenting its nearest TFM {actual} " +
            $"(target TFMs: {string.Join(";", targetTfms)})");
        return actual;
    }

    // The TFMs Pick passes over because the host runtime cannot load them, named once for every
    // project a run picks for: the tests and the target often multi-target alike, and one line per
    // Pick said the same thing twice (#574, Stateless). A list Pick takes as-is (one TFM) or where
    // nothing is loadable (the cap yields) skips nothing, so says nothing.
    public static string? NewerThanHostNote(int host, params string[][] tfmLists)
    {
        var dropped = tfmLists
            .Where(tfms => tfms.Length > 1 && tfms.Any(t => Ver(t) is { } v && v.Item1 <= host))
            .SelectMany(tfms => tfms.Where(t => Ver(t) is { } v && v.Item1 > host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(Ver)
            .ToList();
        return dropped.Count == 0
            ? null
            : $"  ! skipping TFM(s) newer than the net{host} host runtime: {string.Join(", ", dropped)}";
    }

    // Pick which TFM to build: the one the tests consume — NuGet's nearest-TFM rule for
    // ProjectReference (Nearest) against the tests' runtime — when that runtime is known, else the newest modern (netN.M) entry, else the first that isn't .NET Framework
    // (a netstandard build is what a .NET test project references), else the first. The runtime comes from
    // the built tests' runtimeconfig.json, else from the tests project's own TFM (testsTf):
    // single-pass resolves before anything is built, so on a clean checkout the runtimeconfig
    // does not exist yet. hostMajor is a test seam; real callers leave it null and get the
    // running host's major.
    public static string Pick(string[] tfms, string? testsDll, string? testsTf = null, int? hostMajor = null)
    {
        if (tfms.Length == 1)
        {
            return tfms[0];
        }

        // The warm host loads the test assembly AND the instrumented target IN-PROCESS on
        // THIS runtime (mutato is spawned as `dotnet exec Mutato.Cli.dll --worker`). A runtime
        // cannot load an assembly built for a newer major (net10 can't resolve net11's
        // System.Runtime). So never pick a TFM whose major exceeds the host runtime major —
        // e.g. a net11-preview SDK is installed but the picked TFM must stay <= net10.
        // The caller names what this skips, once for every project it picks for (NewerThanHostNote).
        var host = hostMajor ?? Environment.Version.Major;
        var loadable = tfms.Where(t => Ver(t) is { } v && v.Item1 <= host).ToArray();
        var pool = loadable.Length > 0 ? loadable : tfms;

        // A .NET Standard TFM loads on any host, so it stays a candidate when the cap drops it from the pool.
        if ((RuntimeVersion(testsDll) ?? (testsTf is null ? null : Ver(testsTf))) is { } runtime
            && Nearest(pool.Union(tfms.Where(t => StandardVer(t) is not null)), runtime) is { } match)
        {
            return match;
        }

        return pool.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault()
               ?? FirstNonFramework(pool)
               ?? pool[0];
    }

    // The runtime version (major, minor) a built test assembly targets, read from its runtimeconfig.json
    // (both the "framework" and the "frameworks" array forms); null when unbuilt or unreadable.
    static (int, int)? RuntimeVersion(string? testsDll)
    {
        if (testsDll is null || Path.ChangeExtension(testsDll, ".runtimeconfig.json") is not { } rc || !File.Exists(rc))
        {
            return null;
        }
        try
        {
            var ro = JsonNode.Parse(File.ReadAllText(rc))?["runtimeOptions"];
            var ver = ro?["framework"]?["version"]?.GetValue<string>()
                ?? ro?["frameworks"]?[0]?["version"]?.GetValue<string>();
            var parts = ver?.Split('.') ?? [];
            return parts.Length > 0 && int.TryParse(parts[0], out var major)
                ? (major, parts.Length > 1 && int.TryParse(parts[1], out var minor) ? minor : int.MaxValue)
                : null;
        }
        catch
        {
            return null;
        } // malformed: Pick falls back to newest
    }
}

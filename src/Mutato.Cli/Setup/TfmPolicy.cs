using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mutato.Cli.Infra;
using Mutato.Cli.Presentation;

namespace Mutato.Cli.Setup;

// The target-framework negotiation policy: pure decisions over a TFM list. BuildTooling's
// DetectTfms supplies the array (an MSBuild property read); everything here decides over it
// without touching MSBuild or a process, so every rule is pinnable by a table-driven test.
internal static class TfmPolicy
{
    static void Say(string s) => Out.Say(s);

    // Parse a ".NETCoreApp" TFM (netN.M, or netcoreappN.M before .NET 5) into (major, minor); null
    // for netstandard/net4x/etc., which can't host the in-process warm worker. netcoreapp3.1 is
    // (3, 1), so it orders below net5.0 and is loadable on any newer host.
    static (int, int)? Ver(string tfm)
    {
        var m = Regex.Match(tfm, @"^net(?:coreapp)?(\d+)\.(\d+)$", RegexOptions.IgnoreCase);
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    // A .NET Framework TFM (net20 … net481): a dotless netNN[N]. The warm host can't load one, and a
    // test project's nearest-TFM reference to a target never picks one when anything else is listed.
    static bool IsFramework(string tfm) => Regex.IsMatch(tfm, @"^net\d{2,3}$", RegexOptions.IgnoreCase);

    // A platform TFM's framework, which is what a reference to another project negotiates on: net8.0-windows -> net8.0.
    static string BaseTfm(string tfm) => tfm.Split('-', 2)[0];

    // Parse netstandardN.M into (major, minor); null for anything else.
    static (int, int)? StandardVer(string tfm)
    {
        var m = Regex.Match(tfm, @"^netstandard(\d+)\.(\d+)$", RegexOptions.IgnoreCase);
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
    }

    // A .NET Standard 1.x TFM: it has no AppDomain, which the runtime mutato compiles into the target
    // (__MutantContext.g.cs) keeps its shared state in, so the target can't be instrumented for it.
    static bool IsStandard1(string tfm) => StandardVer(tfm) is (1, _);

    // The first TFM that isn't .NET Framework, passing over a .NET Standard 1.x one while another is
    // listed; the fallback when no .NET (Core) TFM decides.
    static string? FirstNonFramework(IEnumerable<string> tfms) =>
        tfms.FirstOrDefault(t => !IsFramework(t) && !IsStandard1(t)) ?? tfms.FirstOrDefault(t => !IsFramework(t));

    // The refusal for a target TFM that the injected runtime can't compile for: .NET Standard 1.x lacks
    // AppDomain, so the instrumented build fails with CS0103 and mutato builds the target unmutated, with
    // nothing to score. Checked once the TFM is chosen, which passes over 1.x whenever the target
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
    // suite's setup rather than at the framework. Null when any TFM is something else.
    public static string? FrameworkOnlyTests(string[] testsTfms, string testsProject) =>
        testsTfms.Length == 0 || !testsTfms.All(IsFramework)
            ? null
            : $"{testsProject} targets only .NET Framework ({string.Join(";", testsTfms)}): mutato runs the tests "
              + "on .NET, as their own app, and a .NET Framework test assembly isn't one it can start. Add a .NET "
              + "TargetFramework (net8.0, say) to the test project to mutation-test it.";

    /// <summary>The TFM every one of <paramref name="suites"/> lists that a run of several builds each of them for, in
    /// the first one's spelling, or null when they share none: <paramref name="requested"/> (--tf) when they all list
    /// it, else the newest .NET (Core) TFM they share. A run of several suites builds each for it rather than for its
    /// own pick: one suite's pick can be a TFM the others lack, and a target the suites load built for two frameworks
    /// can't be scored as one build.</summary>
    public static string? SharedTestsTf(IReadOnlyList<string[]> suites, string? requested = null) =>
        suites.Count == 0
            ? null
            : requested is not null && Runnable(requested) && suites.All(s => Listed(s, requested) is not null)
                ? Listed(suites[0], requested)
                : suites[0].Where(t => Ver(t) is not null
                        && suites.All(s => s.Contains(t, StringComparer.OrdinalIgnoreCase)))
                    .OrderBy(Ver)
                    .LastOrDefault();

    // A TFM a test project can be run on: mutato starts the tests as their own .NET app, so not a .NET Framework or
    // .NET Standard build, which a test project may list beside a .NET one.
    static bool Runnable(string tfm) => Ver(BaseTfm(tfm)) is not null;

    // tfm as tfms spell it, or null when they don't list it: TFMs are case-insensitive.
    static string? Listed(string[] tfms, string tfm) =>
        tfms.FirstOrDefault(t => t.Equals(tfm, StringComparison.OrdinalIgnoreCase));

    /// <summary>The TFM to build a test project that lists <paramref name="testsTfms"/> for, in its own spelling: the one
    /// the run's suites share (<paramref name="shared"/>, <see cref="SharedTestsTf"/>), else <paramref name="requested"/>
    /// (--tf) when the project lists it and it is a .NET one, else the newest (<see cref="Pick"/>). --tf names the framework of the target
    /// and of the tests alike: the tests' framework decides which build of the target they load. A test project that
    /// doesn't list it, or lists it only as a build mutato can't run (net48 beside net8.0), is still built and run, for
    /// the TFM it would get without --tf; <c>Note</c> then says so, as a
    /// refusal would stop a config's --tf from serving its other test projects, and the target's own --tf fallback
    /// (<see cref="Resolve"/>) goes ahead the same way. Null <c>Note</c> when there is nothing to say: no --tf, the tests
    /// build for it, or they target one TFM only, so no --tf could pick another.</summary>
    public static (string Tf, string? Note) TestsTf(string[] testsTfms, string? requested, string? shared,
        string testsProject)
    {
        if (shared is not null && Listed(testsTfms, shared) is { } common)
        {
            return (common, requested is null || common.Equals(requested, StringComparison.OrdinalIgnoreCase)
                ? null
                : !Runnable(requested)
                    ? CannotRun(testsProject, common, requested)
                    : $"  ! {testsProject} builds for {common}, not {requested}: the run's test projects don't all "
                      + $"target {requested}, and {common} is the newest framework they share");
        }
        var listed = requested is null ? null : Listed(testsTfms, requested);
        if (listed is not null && Runnable(listed))
        {
            return (listed, null);
        }
        var tf = Pick(testsTfms, null);
        return (tf, requested is null || testsTfms.Length < 2
            ? null
            : listed is not null
                ? CannotRun(testsProject, tf, listed)
                : $"  ! {testsProject} doesn't target {requested} ({string.Join(";", testsTfms)}): building it for {tf}");
    }

    static string CannotRun(string testsProject, string tf, string requested) =>
        $"  ! {testsProject} builds for {tf}, not {requested}: mutato runs the tests on .NET, as their own app, and a "
        + $"{requested} build isn't one it can start";

    /// <summary>What a run of several suites discovery found can settle before building any of them: the TFM
    /// they share (<see cref="SharedTestsTf"/>, null when none), and why each suite left out can't run with the rest,
    /// by its index.</summary>
    public sealed record FoundSuites(string? Shared, IReadOnlyDictionary<int, string> Left);

    /// <summary>
    /// The suites at <paramref name="suites"/> as a run of several that discovery found settles them before any build:
    /// one that targets only .NET Framework is left out, as its build would be refused; the rest run on the
    /// TFM they share, or where they share none each on its own newest (<see cref="FoundSuites.Shared"/> is null). One
    /// that would then load a target another suite earlier in the run loads built for another framework (its own
    /// runtime's pick, or a pin) is left out, as the run would refuse the two after building them. <paramref name="tfms"/>: each suite's TFMs, null
    /// where they can't be read, which leaves that suite to its build. <paramref name="references"/>: the targets each
    /// suite references directly, the only ones whose build its own TFM decides; one it reaches through another project
    /// gets that project's pick, which is left to the build. <paramref name="targetTfms"/> reads a target's TFMs (null:
    /// unreadable), and <paramref name="pinned"/> the TFM a suite's reference pins on a target
    /// (<see cref="ProjectDiscovery.PinnedTargetTf"/>). <paramref name="requested"/>: the run's --tf, which each suite
    /// that lists it builds for (<see cref="TestsTf"/>).
    /// </summary>
    public static FoundSuites SettleFound(IReadOnlyList<string> suites, IReadOnlyList<string[]?> tfms,
        IReadOnlyList<IReadOnlyList<string>> references, Func<string, string[]?> targetTfms,
        Func<string, string, string?> pinned, string? requested = null)
    {
        var left = new SortedDictionary<int, string>();
        var known = new List<int>();
        for (var k = 0; k < suites.Count; k++)
        {
            if (tfms[k] is { Length: > 0 } own)
            {
                if (own.All(IsFramework))
                {
                    left[k] = $"it targets only .NET Framework ({string.Join(";", own)})";
                }
                else
                {
                    known.Add(k);
                }
            }
        }
        // Each suite runs on the TFM they all share, else on --tf where it lists it, else on its own newest, and loads
        // each target it references as a consumer on that runtime does, unless its reference pins one: two pins, or a
        // pin and a runtime, can disagree.
        var shared = SharedTestsTf([.. known.Select(k => tfms[k]!)], requested);
        var loads = new Dictionary<(int, string), string?>();

        string? Load(int k, string target)
        {
            if (!loads.TryGetValue((k, target), out var tf))
            {
                // A pin counts only where the target lists it, as Resolve takes it: one that names a property
                // (under a Condition) can't be read without MSBuild.
                tf = targetTfms(target) is { Length: > 0 } built
                    ? pinned(suites[k], target) is { } pin && built.FirstOrDefault(
                        t => t.Equals(pin, StringComparison.OrdinalIgnoreCase)) is { } listed
                        ? listed
                        : Pick(built, null, TestsTf(tfms[k]!, requested, shared, suites[k]).Tf)
                    : null;
                loads[(k, target)] = tf;
            }
            return tf;
        }

        var kept = new List<int>();
        foreach (var k in known)
        {
            var clash = kept.SelectMany(j => references[k].Where(t => references[j].Contains(t, PathCanon.Comparer))
                    .Select(t => (J: j, Target: t, Mine: Load(k, t), Theirs: Load(j, t))))
                .FirstOrDefault(c => c.Mine is not null && c.Theirs is not null
                    && !c.Mine.Equals(c.Theirs, StringComparison.OrdinalIgnoreCase));
            if (clash.Target is null)
            {
                kept.Add(k);
                continue;
            }
            left[k] = $"it would load {Path.GetFileNameWithoutExtension(clash.Target)} built for {clash.Mine}, and "
                + $"{Path.GetFileName(suites[clash.J])} loads it built for {clash.Theirs}: a run scores one build of "
                + "each target";
        }
        // On the TFMs the loads were checked for: where all of them share none, a TFM only the kept suites share would
        // move their unpinned loads and not their pinned ones.
        return new FoundSuites(shared, left);
    }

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
        string? testsTf = null, bool quiet = false)
    {
        if (requested is null)
        {
            // No explicit --tf: honour the TFM the test's ProjectReference pins on the target
            // (over the library's max) so the obj path mutato derives matches what the test
            // actually consumes — a multi-target lib whose test pins the LOWER TFM otherwise
            // instruments the max, derives a phantom obj/<max>/ path, and the real (pinned) obj
            // assembly stays up-to-date -> the target's Csc is skipped -> "no mutant catalog".
            if (pinned is not null && targetTfms.Contains(pinned))
            {
                if (!quiet)
                {
                    Say($"  honouring the TFM the test pins on the target: {pinned} " +
                        $"(target TFMs: {string.Join(";", targetTfms)})");
                }
                return pinned;
            }
            return Pick(targetTfms, testsDll, testsTf);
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
        if (!quiet)
        {
            Say($"  ! target has no {requested} build; instrumenting its nearest TFM {actual} " +
                $"(target TFMs: {string.Join(";", targetTfms)})");
        }
        return actual;
    }

    // Pick which TFM to build: the one the tests consume — NuGet's nearest-TFM rule for
    // ProjectReference (Nearest) against the tests' runtime — when that runtime is known, else the newest modern (netN.M) entry, else the first that isn't .NET Framework
    // (a netstandard build is what a .NET test project references), else the first. The runtime comes from
    // the built tests' runtimeconfig.json, else from the tests project's own TFM (testsTf):
    // single-pass resolves before anything is built, so on a clean checkout the runtimeconfig
    // does not exist yet. No TFM is passed over for being newer than mutato's own runtime: the tests run in their
    // own app on their own runtime, so a net10 mutato measures net11 tests on net11.
    public static string Pick(string[] tfms, string? testsDll, string? testsTf = null)
    {
        if (tfms.Length == 1)
        {
            return tfms[0];
        }

        if ((RuntimeVersion(testsDll) ?? (testsTf is null ? null : Ver(BaseTfm(testsTf)))) is { } runtime
            && Nearest(tfms, runtime) is { } match)
        {
            return match;
        }

        return tfms.Where(t => Ver(t) is not null).OrderBy(Ver).LastOrDefault()
               ?? FirstNonFramework(tfms)
               ?? tfms[0];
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

using System.Reflection;

namespace Mutato.Cli;

/// <summary>
/// In-process fixes for test libraries whose per-process bookkeeping assumes one process runs the
/// suite exactly once. A warm lane breaks that assumption by design — it reruns covering tests for
/// mutant after mutant — so such a library fails the SECOND run of a test whatever the mutant did,
/// and every later mutant in the lane is falsely Killed.
///
/// <para><b>Verify</b> registers each snapshot's file prefix in a process-wide set and throws "The
/// prefix has already been used" when a prefix comes round again — which is every rerun. Verify's
/// own, public, documented switch for that check is
/// <c>VerifierSettings.DisableRequireUniquePrefix()</c> (Verify 19+); it must be called before the
/// first verification, which is why this hooks the assembly load rather than running at READY: the
/// library is usually loaded lazily, when the first test that calls it is JIT-compiled. Relaxing it
/// costs the suite nothing it relies on here — the check exists to catch two tests sharing one
/// snapshot file, which the suite's own runs still catch.</para>
///
/// <para>Only public API is touched, by name. If a Verify lacks it (11–18 have the check but no
/// switch) or a future one renames it, the quirk reports <see cref="Outcome.Unsupported"/> and changes
/// nothing; the orchestrator then runs the in-process idempotence check, so the run still says
/// whether its warm verdicts can be trusted rather than scoring the fallout silently.</para>
/// </summary>
internal static class SuiteQuirks
{
    // Ordered by severity: a library loaded into two contexts reports its worst outcome.
    internal enum Outcome
    {
        Applied,
        Unsupported,
        Failed
    }

    internal const string VerifyUniquePrefix = "verify-unique-prefix";

    /// <summary>Verify 33.9+'s modes for external runners, which every suite process starts with (TestHostEnv).</summary>
    internal const string VerifyAssertOnlyVariable = "Verify_AssertOnly";
    internal const string VerifyFailFastVariable = "Verify_FailFast";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, QuirkNotice> results = new();

    /// <summary>What happened, one entry per quirk that found its library — empty for a suite that
    /// uses none of them. Reported at the end of the coverage pass, by which point the whole suite
    /// has run and anything it loads has loaded.</summary>
    internal static IReadOnlyCollection<QuirkNotice> Results => results.Values.ToList();

    /// <summary>Off under the escape hatch, the A/B switch the regression fixture uses to prove the quirks are
    /// what make it pass. It turns off Verify's assert-only and fail-fast modes as well (TestHostEnv).</summary>
    public static bool Enabled => EnvKnobs.NoQuirks.Value != "1";

    public static void Install()
    {
        if (!Enabled)
        {
            return;
        }

        // AssemblyLoad is raised for loads into EVERY AssemblyLoadContext, so one handler covers the
        // isolated MTP host's private ALC as well as the default context the other hosts use.
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) => OnLoad(e.LoadedAssembly);
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            OnLoad(loaded);
        }
    }

    private static void Record(QuirkNotice notice) =>
        results.AddOrUpdate(notice.Quirk, notice, (_, prior) => notice.Outcome >= prior.Outcome ? notice : prior);

    /// <summary>Whether this Verify runs read-only and fails fast: it has the modes (33.9+), and this process was
    /// started with them on (TestHostEnv). The run says so beside the version, so a user on an older Verify can tell
    /// what upgrading would change.</summary>
    private static string AssertOnlyNote(Assembly verify) =>
        verify.GetType("VerifyTests.VerifierSettings", throwOnError: false)?.GetMethod(
            "AssertOnly",
            BindingFlags.Public | BindingFlags.Static,
            Type.EmptyTypes) is not null
        && Environment.GetEnvironmentVariable(VerifyAssertOnlyVariable) == "true"
            ? " (assert-only, fail-fast)"
            : "";

    private static void OnLoad(Assembly assembly)
    {
        if (assembly.IsDynamic || assembly.GetName().Name != "Verify")
        {
            return;
        }

        // Verify leaves AssemblyVersion at 1.0.0.0; the package version is the informational one.
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = $"Verify {informational?.Split('+')[0] ?? assembly.GetName().Version?.ToString(3) ?? "?"}";
        try
        {
            var disable = assembly.GetType("VerifyTests.VerifierSettings", throwOnError: false)?.GetMethod(
                "DisableRequireUniquePrefix",
                BindingFlags.Public | BindingFlags.Static,
                Type.EmptyTypes);
            if (disable is null)
            {
                Record(new QuirkNotice(VerifyUniquePrefix, Outcome.Unsupported,
                    $"{version} has no public VerifierSettings.DisableRequireUniquePrefix()"));
                return;
            }

            disable.Invoke(null, null);
            Record(new QuirkNotice(VerifyUniquePrefix, Outcome.Applied, version + AssertOnlyNote(assembly)));
        }
        catch (Exception ex)
        {
            // Typically "must be called prior to any Verify has run": something verified before the
            // load hook could act. Report it; never take the worker down over a quirk.
            var inner = ex is TargetInvocationException { InnerException: { } ie } ? ie : ex;
            Record(new QuirkNotice(VerifyUniquePrefix, Outcome.Failed,
                $"{version}: {inner.GetType().Name}: {inner.Message.Split('\n')[0].Trim()}"));
        }
    }
}

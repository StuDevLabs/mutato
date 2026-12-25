using System.Diagnostics;
using Mutato.Cli.Infra;

namespace Mutato.Cli.Sweep;

/// <summary>
/// Environment hygiene for the processes that RUN THE SUITE — warm workers and cold
/// one-shots. Mutation testing fails tests by design, so anything a framework does "on
/// failure" fires on nearly every run of a healthy suite. Left alone, those side effects
/// range from annoying (a diff tool popping per mutant) to actively misleading (a green
/// CI job whose summary is full of red). Scrub the triggers at spawn.
/// </summary>
internal static class TestHostEnv
{
    public const string TieredPgoVariable = "DOTNET_TieredPGO";

    public static readonly string[] AdaptiveParallelismVariables =
    [
        "TUNIT_ADAPTIVE_PARALLELISM",
        "TUNIT_ADAPTIVE_MIN_PARALLEL_TESTS",
        "TUNIT_ADAPTIVE_MAX_PARALLEL_TESTS",
        "TUNIT_SHARED_PARALLEL_BUDGET",
    ];

    /// <summary>Where a GitHub Actions step writes its job summary, and what it needs to upload an artifact: mutato's
    /// own, which a test framework would otherwise write to once per mutant.</summary>
    public static readonly string[] JobOutputVariables = [
        "GITHUB_STEP_SUMMARY",
        "ACTIONS_RUNTIME_TOKEN",
        "ACTIONS_RESULTS_URL"
    ];

    /// <summary>The names CI systems give the credentials they issue a job (some always, some once the workflow or
    /// project enables them): each can act as the repository or its pipeline (GitHub's OIDC token can sign in to a cloud
    /// the repository trusts). A test has no use for them, and the code it runs here is mutated. They are removed
    /// whoever set them.</summary>
    public static readonly string[] CiCredentialVariables =
    [
        "GITHUB_TOKEN",
        "GH_TOKEN",
        "ACTIONS_ID_TOKEN_REQUEST_TOKEN",
        "ACTIONS_ID_TOKEN_REQUEST_URL",
        "SYSTEM_ACCESSTOKEN",
        "CI_JOB_TOKEN",
        "CI_JOB_JWT",
        "CI_JOB_JWT_V2",
        "CI_REPOSITORY_URL",
        "CI_REGISTRY_PASSWORD",
        "CI_DEPENDENCY_PROXY_PASSWORD",
        "CI_DEPLOY_PASSWORD",
        "CI_BUILD_TOKEN",
        "CI_BUILD_REPO",
        "BITBUCKET_STEP_OAUTH_ACCESS_TOKEN",
        "BITBUCKET_OAUTH_TOKEN",
        "BITBUCKET_STEP_OIDC_TOKEN",
        "BITBUCKET_PACKAGES_TOKEN",
        "CIRCLE_OIDC_TOKEN",
        "CIRCLE_OIDC_TOKEN_V2",
        "CIRCLE_OIDC_TOKEN_V3",
        "BUILDKITE_AGENT_ACCESS_TOKEN",
    ];

    public static void Scrub(ProcessStartInfo psi)
    {
        // Verify-based snapshot tests pop a diff tool and write the clipboard on failure.
        psi.Environment["DiffEngine_Disabled"] = "true";
        psi.Environment["Verify_DisableClipboard"] = "true";

        // Verify 33.9+ has two modes made for runners like this one. Assert-only reads the
        // .verified. files and writes nothing: no .received. files beside the user's sources (which two lanes running
        // one test could otherwise read or delete under each other, SnapshotFiles), no AutoVerify accepting a mutant's
        // output as the new snapshot, and no unique-prefix check to fail a warm rerun. Fail-fast stops at the first
        // mismatch and skips building the diff nobody reads. An older Verify ignores both, and the quirk and the
        // snapshot recheck cover it. Set over any value the user has, as the diff tool is: a run that wrote
        // snapshots would score its own writes.
        if (QuirkSwitches.Enabled)
        {
            psi.Environment[QuirkSwitches.VerifyAssertOnlyVariable] = "true";
            psi.Environment[QuirkSwitches.VerifyFailFastVariable] = "true";
            // An older Verify's AutoVerify(includeBuildServer: false) accepts nothing on a build server. This is the
            // one DiffEngine looks for that a suite is least likely to look for too. SuiteQuirks refuses every
            // AutoVerify in our own workers; a cold run of the bare test app has only this.
            psi.Environment["BuildRunner"] = "MyGet";
            // Snapshooter: prevent auto-creating or accepting new snapshots on mismatch during mutation runs.
            psi.Environment["SNAPSHOOTER_STRICT_MODE"] = "true";
        }

        // The GitHub Actions job summary. Test frameworks that ship a GitHub reporter (TUnit's
        // is on by default) APPEND a results section to $GITHUB_STEP_SUMMARY at end of run, so a
        // mutation run posts one section per mutant — and every KILLED mutant, i.e. the outcome
        // we want, renders as a red "❌ <suite> — 1 failed". The job passes and its summary reads
        // like a failure. Drop the sink: the run's own report is mutato's summary. The token a workflow exports so
        // mutato can upload its report would let a framework upload one per mutant.
        foreach (var name in JobOutputVariables)
        {
            psi.Environment.Remove(name);
        }
        // The token a workflow hands mutato's step to publish to the pull request can write to the repository, and the
        // other credentials a CI system hands a job act as the repository or pipeline too.
        foreach (var name in CiCredentialVariables)
        {
            psi.Environment.Remove(name);
        }

        // The same misread, one layer down. TUnit writes a JSON sidecar next to its HTML report
        // and — when pointed at a directory shared by sibling test processes — merges every
        // sidecar found there into one report. Our own CI exports that directory job-wide, so an
        // inherited TUNIT_AGGREGATE_DIR lands a sidecar per spawned fixture host in the engine
        // suite's aggregate, and the merged report reads as a dozen failing suites. Disabling the
        // reporter outright stops the sidecar at the source (aggregation rides its data pipeline)
        // and spares every mutant run the cost of writing a report nobody reads.
        psi.Environment["TUNIT_DISABLE_HTML_REPORTER"] = "true";
        psi.Environment.Remove("TUNIT_AGGREGATE_DIR");
        psi.Environment.Remove("TUNIT_AGGREGATE_REPORTS");

        // TUnit's adaptive parallelism and shared budget (1.88+). Mutato decides how much runs at once on the
        // machine. Adaptive mode would raise the in-process host past its one test at a time, and in a cold run
        // it only adds overhead: our other lanes keep the CPUs busy, so it never finds the headroom to raise.
        // A shared budget would add every worker to the user's own test processes' budget.
        foreach (var name in AdaptiveParallelismVariables)
        {
            psi.Environment.Remove(name);
        }

        // Tiered PGO puts an instrumented tier between tier 0 and tier 1 and JITs every hot method a
        // second time to collect a profile, an investment a long-running service repays and a test
        // host does not: a cold one-shot lives for one suite, a warm worker for a few hundred
        // filtered reruns. A user who set it either way keeps their setting.
        if (!psi.Environment.ContainsKey(TieredPgoVariable) && !psi.Environment.ContainsKey("COMPlus_TieredPGO"))
        {
            psi.Environment[TieredPgoVariable] = "0";
        }

        // Where a test host puts what it makes per test run (MSTest's deployment directories): the run's own
        // directory, which the run deletes when it ends, not the shared temp dir.
        psi.Environment[EnvKnobs.RunTemp.Name] = RunTemp.Current.Dir;

        // The run trace belongs to the orchestrator, and a suite has no business seeing where it goes.
        psi.Environment.Remove(EnvKnobs.Trace.Name);
        psi.Environment.Remove(EnvKnobs.VerdictLog.Name);
        psi.Environment.Remove(EnvKnobs.TraceBuildDir.Name);
    }
}

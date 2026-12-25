using System.Diagnostics;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>The runtime settings a test host is started with.</summary>
public class TestHostEnvTests
{
    [Test]
    public async Task A_test_host_starts_with_tiered_PGO_off()
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment.Remove(TestHostEnv.TieredPgoVariable);
        psi.Environment.Remove("COMPlus_TieredPGO");
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment[TestHostEnv.TieredPgoVariable]).IsEqualTo("0");
    }

    [Test]
    [Arguments("TUNIT_ADAPTIVE_PARALLELISM")]
    [Arguments("TUNIT_ADAPTIVE_MIN_PARALLEL_TESTS")]
    [Arguments("TUNIT_ADAPTIVE_MAX_PARALLEL_TESTS")]
    [Arguments("TUNIT_SHARED_PARALLEL_BUDGET")]
    public async Task A_test_host_does_not_inherit_TUnits_parallelism_controls(string name)
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment[name] = "1";
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment.ContainsKey(name)).IsFalse();
    }

    [Test]
    [Arguments("GITHUB_STEP_SUMMARY")]
    [Arguments("ACTIONS_RUNTIME_TOKEN")]
    [Arguments("ACTIONS_RESULTS_URL")]
    public async Task A_test_host_cannot_write_the_job_summary_or_upload_artifacts(string name)
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment[name] = "x";
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment.ContainsKey(name)).IsFalse();
    }

    [Test]
    [Arguments("GITHUB_TOKEN")]
    [Arguments("GH_TOKEN")]
    [Arguments("ACTIONS_ID_TOKEN_REQUEST_TOKEN")]
    [Arguments("ACTIONS_ID_TOKEN_REQUEST_URL")]
    [Arguments("SYSTEM_ACCESSTOKEN")]
    [Arguments("CI_JOB_TOKEN")]
    [Arguments("CI_JOB_JWT")]
    [Arguments("CI_JOB_JWT_V2")]
    [Arguments("CI_REPOSITORY_URL")]
    [Arguments("CI_REGISTRY_PASSWORD")]
    [Arguments("CI_DEPENDENCY_PROXY_PASSWORD")]
    [Arguments("CI_DEPLOY_PASSWORD")]
    [Arguments("CI_BUILD_TOKEN")]
    [Arguments("CI_BUILD_REPO")]
    [Arguments("BITBUCKET_STEP_OAUTH_ACCESS_TOKEN")]
    [Arguments("BITBUCKET_OAUTH_TOKEN")]
    [Arguments("BITBUCKET_STEP_OIDC_TOKEN")]
    [Arguments("BITBUCKET_PACKAGES_TOKEN")]
    [Arguments("CIRCLE_OIDC_TOKEN")]
    [Arguments("CIRCLE_OIDC_TOKEN_V2")]
    [Arguments("CIRCLE_OIDC_TOKEN_V3")]
    [Arguments("BUILDKITE_AGENT_ACCESS_TOKEN")]
    public async Task A_test_host_does_not_inherit_a_credential_CI_hands_the_job(string name)
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment[name] = "secret";
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment.ContainsKey(name)).IsFalse();
    }

    [Test]
    public async Task The_server_mode_probe_launches_the_test_app_without_CI_credentials()
    {
        var env = ServerModeProbe.Options(TimeSpan.FromSeconds(5)).EnvironmentVariables;
        foreach (var name in new[]
        {
            "GITHUB_TOKEN",
            "ACTIONS_ID_TOKEN_REQUEST_TOKEN",
            "ACTIONS_RUNTIME_TOKEN",
            "ACTIONS_RESULTS_URL",
            "GITHUB_STEP_SUMMARY"
        })
        {
            await Assert.That(env.TryGetValue(name, out var value) && value is null).IsTrue().Because(name);
        }
    }

    [Test]
    public async Task A_secret_the_workflow_sets_itself_reaches_the_test_host()
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment["MY_APP_SECRET"] = "kept";
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment["MY_APP_SECRET"]).IsEqualTo("kept");
    }

    [Test]
    [Arguments("DOTNET_TieredPGO")]
    [Arguments("COMPlus_TieredPGO")]
    public async Task A_tiered_PGO_setting_the_user_made_is_kept(string name)
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment.Remove(TestHostEnv.TieredPgoVariable);
        psi.Environment.Remove("COMPlus_TieredPGO");
        psi.Environment[name] = "1";
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment[name]).IsEqualTo("1");
        if (name != TestHostEnv.TieredPgoVariable)
        {
            await Assert.That(psi.Environment.ContainsKey(TestHostEnv.TieredPgoVariable)).IsFalse();
        }
    }

    [Test]
    public async Task A_test_host_runs_Verify_assert_only_and_fail_fast_over_the_users_setting()
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.Environment["Verify_AssertOnly"] = "false";
        psi.Environment.Remove("Verify_FailFast");
        TestHostEnv.Scrub(psi);
        await Assert.That(psi.Environment["Verify_AssertOnly"]).IsEqualTo("true");
        await Assert.That(psi.Environment["Verify_FailFast"]).IsEqualTo("true");
        await Assert.That(psi.Environment["SNAPSHOOTER_STRICT_MODE"]).IsEqualTo("true");
        // A build server to DiffEngine, so an older Verify's AutoVerify(includeBuildServer: false) accepts nothing.
        await Assert.That(psi.Environment["BuildRunner"]).IsEqualTo("MyGet");
    }
}

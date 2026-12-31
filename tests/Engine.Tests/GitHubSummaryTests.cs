using System.Text.RegularExpressions;

namespace Engine.Tests;

/// <summary>
/// A run in GitHub Actions appends its section to the job summary without being asked: the score, the survivors
/// linked to their lines, and, with no runtime token to upload the report, the tip that says how. It annotates the survivors' lines only when asked to.
/// </summary>
[NotInParallel("fixture-copy:GitHubSummary")]
public class GitHubSummaryTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_run_in_GitHub_Actions_appends_its_section_to_the_job_summary(bool annotations)
    {
        var fx = Harness.CopyFixture("KnownVerdicts", "github-summary-fixture");
        var summary = Path.Combine(Harness.ScratchDir("github-summary"), "summary.md");
        File.WriteAllText(summary, "An earlier step's section.\n\n");
        // A self-hosted runner's work folder can be a symlink, where the run's own paths are resolved ones.
        var workspace = Path.Combine(Path.GetDirectoryName(summary)!, "workspace");
        try
        {
            Directory.CreateSymbolicLink(workspace, fx);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            workspace = fx; // Windows without the right to create links
        }

        var r = Harness.MutateIn(fx, new Dictionary<string, string>
        {
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_STEP_SUMMARY"] = summary,
            ["GITHUB_SERVER_URL"] = "https://github.com",
            ["GITHUB_REPOSITORY"] = "acme/fixture",
            ["GITHUB_SHA"] = "abc123",
            ["GITHUB_WORKSPACE"] = workspace,
            ["MUTATO_GITHUB_ANNOTATIONS"] = annotations ? "1" : "",
        },
            "--project", Path.Combine(fx, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--test-project", Path.Combine(fx, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj"),
            "--workers", "2");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(0).Because(r.Merged);
        await Assert.That(r.StdOut.Contains("::warning file=KnownVerdicts/Verdicts.cs,")).IsEqualTo(annotations)
            .Because(r.Merged);
        var md = File.ReadAllText(summary);
        await Assert.That(md).StartsWith("An earlier step's section.");
        await Assert.That(
                Regex.IsMatch(md, @"^### \S+ Mutato: \d+\.\d% — KnownVerdicts\.dll\r?$", RegexOptions.Multiline))
            .IsTrue().Because(md);
        await Assert.That(md).Contains("https://github.com/acme/fixture/blob/abc123/KnownVerdicts/Verdicts.cs#L");
        await Assert.That(md).Contains("| KnownVerdicts/Verdicts.cs | ");
        await Assert.That(md).DoesNotContain("https://mutato.dev/docs/")
            .Because("off a pull request and with no report uploaded, the summary has no tip");
    }
}

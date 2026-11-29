using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Build isolation passes CustomBeforeMicrosoftCommonProps and CustomBeforeDirectoryBuildProps as global properties
/// (#680). A repo's own value from the environment is chained by the generated props, but one from a
/// Directory.Build.rsp is a global property too, ours replaces it, and the repo's file is silently not imported.
/// BuildTooling.DisplacedHookNotice says so before the build.
/// </summary>
public class DisplacedHookNoticeTests
{
    [Test]
    [Arguments("-p:CustomBeforeDirectoryBuildProps=/r/hook.props", "CustomBeforeDirectoryBuildProps")]
    [Arguments("/p:custombeforemicrosoftcommonprops=hook.props", "CustomBeforeMicrosoftCommonProps")]
    public async Task An_rsp_above_the_project_that_sets_a_hook_is_named(string line, string hook)
    {
        var root = Directory.CreateTempSubdirectory("mutato-hook-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "src", "Lib")).FullName;
            File.WriteAllText(Path.Combine(root, "Directory.Build.rsp"), "-m:4\n" + line + "\n");

            var notice = BuildTooling.DisplacedHookNotice(project);

            await Assert.That(notice).IsNotNull();
            await Assert.That(notice!).Contains(Path.Combine(root, "Directory.Build.rsp"));
            await Assert.That(notice).Contains(hook);
            await Assert.That(notice).Contains("--shared-output");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task No_rsp_or_one_without_a_hook_says_nothing()
    {
        var root = Directory.CreateTempSubdirectory("mutato-hook-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "src", "Lib")).FullName;
            await Assert.That(BuildTooling.DisplacedHookNotice(project)).IsNull();

            File.WriteAllText(Path.Combine(root, "Directory.Build.rsp"), "-m:4\n-p:TreatWarningsAsErrors=true\n");
            await Assert.That(BuildTooling.DisplacedHookNotice(project)).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Only_the_nearest_rsp_counts()
    {
        // MSBuild reads the first Directory.Build.rsp it finds walking up, and no other.
        var root = Directory.CreateTempSubdirectory("mutato-hook-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "src", "Lib")).FullName;
            File.WriteAllText(
                Path.Combine(root, "Directory.Build.rsp"),
                "-p:CustomBeforeDirectoryBuildProps=x.props\n");
            File.WriteAllText(Path.Combine(root, "src", "Directory.Build.rsp"), "-m:4\n");

            await Assert.That(BuildTooling.DisplacedHookNotice(project)).IsNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

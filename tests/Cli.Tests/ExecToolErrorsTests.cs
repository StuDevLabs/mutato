using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #857: a build that fails on an MSBuild <c>Exec</c> (MSB3073) shows only "The command … exited with code 1"; the
/// tool's own reason is in the full output. iesi.collections uses GitVersion.MsBuild, which on a shallow clone (as CI
/// clones often are) fails with "Please ensure that the repository is an unshallow clone".
/// </summary>
public class ExecToolErrorsTests
{
    const string Msb3073 =
        "/home/u/.nuget/packages/gitversion.msbuild/5.12.0/tools/GitVersion.MsBuild.targets(9,9): error MSB3073: The "
        + "command \"dotnet --roll-forward Major \"/home/u/.nuget/packages/gitversion.msbuild/5.12.0/tools/netcoreapp3.1/"
        + "gitversion.dll\" \"/src/iesi.collections/src/Iesi.Collections\"  -output file -outputfile "
        + "obj/mutato/gitversion.json\" exited with code 1. "
        + "[/src/iesi.collections/src/Iesi.Collections/Iesi.Collections.csproj::TargetFramework=net8.0]";

    // iesi.collections 617df39's build output, trimmed: the restore, GitVersion's log, its stack trace.
    const string IesiOutput = $"""
          Determining projects to restore...
          Restored /src/iesi.collections/src/Iesi.Collections/Iesi.Collections.csproj (in 2.11 sec).
          INFO [12/06/26 20:00:30:35] Applicable build agent found: 'LocalBuild'.
            INFO [12/06/26 20:00:30:48] End: Calculating base versions (Took: 19.35ms)
            ERROR [12/06/26 20:00:30:50] An unexpected error occurred:
          GitVersion.GitVersionException: Cannot find commit 617df39 chore(deps): update dependency nunitlite to 4.4.0 (#55). Please ensure that the repository is an unshallow clone with `git fetch --unshallow`.
           ---> LibGit2Sharp.NotFoundException: object not found - no match for id (bdb2eab48dd52a47207e59a13c85498735184d83)
             at LibGit2Sharp.Core.Ensure.HandleError(Int32 result) in /_/LibGit2Sharp/Core/Ensure.cs:line 154
             --- End of inner exception stack trace ---
             at GitVersion.RepositoryStore.GetBaseVersionSource(ICommit currentBranchTip) in D:\a\GitVersion\GitVersion\src\GitVersion.Core\Core\RepositoryStore.cs:line 68
            INFO [12/06/26 20:00:30:50] Attempting to show the current git graph (please include in issue):
            INFO [12/06/26 20:00:30:51] * 617df39 1 year, 4 months ago  (grafted, HEAD -> main, origin/main, origin/HEAD)

        {Msb3073}

        Build FAILED.

        {Msb3073}
            0 Warning(s)
            1 Error(s)

        Time Elapsed 00:00:01.00
        """;

    [Test]
    public async Task A_failed_exec_shows_the_tools_own_error_lines()
    {
        var shown = BuildTooling.ExecToolErrors(Msb3073, IesiOutput);

        await Assert.That(shown).IsNotNull();
        var lines = shown!.Split(Environment.NewLine);
        await Assert.That(lines[0]).IsEqualTo("  the command's own errors, from the full build log:");
        await Assert.That(lines.Skip(1).Select(l => l.Trim())).IsEquivalentTo(new[]
        {
            "ERROR [12/06/26 20:00:30:50] An unexpected error occurred:",
            "GitVersion.GitVersionException: Cannot find commit 617df39 chore(deps): update dependency nunitlite to "
            + "4.4.0 (#55). Please ensure that the repository is an unshallow clone with `git fetch --unshallow`.",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_repeated_heading_keeps_each_reason_after_it()
    {
        // The second "error:" is shown once, but what follows it is a reason of its own (CodeRabbit, #857).
        var shown = BuildTooling.ExecToolErrors(Msb3073,
            $"error:\nCannot find config.json\nerror:\nCannot open version.json\n{Msb3073}");

        await Assert.That(shown).IsNotNull();
        await Assert.That(shown!.Split(Environment.NewLine).Skip(1).Select(l => l.Trim())).IsEquivalentTo(
            new[] { "error:", "Cannot find config.json", "Cannot open version.json" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Nothing_extra_for_a_failure_that_is_no_exec()
    {
        // A compile error already says why; the output's "error" lines are MSBuild's own.
        var compile = "/src/Foo/Foo.cs(3,1): error CS1002: ; expected [/src/Foo/Foo.csproj]";
        await Assert.That(BuildTooling.ExecToolErrors(compile, IesiOutput)).IsNull();
    }

    [Test]
    public async Task Nothing_extra_when_the_tool_printed_no_error_line()
    {
        await Assert.That(BuildTooling.ExecToolErrors(Msb3073, $"  some tool chatter\n{Msb3073}\n    1 Error(s)"))
            .IsNull();
    }

    [Test]
    public async Task A_tool_that_errors_at_length_is_cut_to_a_few_lines()
    {
        var noisy = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"error: thing {i} went wrong"));
        var shown = BuildTooling.ExecToolErrors(Msb3073, noisy + "\n" + Msb3073);

        await Assert.That(shown).IsNotNull();
        await Assert.That(shown!).Contains("error: thing 1 went wrong");
        await Assert.That(shown).DoesNotContain("error: thing 40 went wrong");
        await Assert.That(shown).Contains("more in the full build log");
    }
}

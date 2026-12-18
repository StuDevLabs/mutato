namespace Engine.Tests;

/// <summary>System.CommandLine reads the tool name from the entry assembly, so help has to run
/// in the CLI's own process.</summary>
public class HelpTests
{
    [Test]
    [Arguments(null)]
    [Arguments("run")]
    [Arguments("status")]
    [Arguments("cancel")]
    [Arguments("survivors")]
    [Arguments("setup")]
    [Arguments("mutant")]
    [Arguments("recheck")]
    [Arguments("mcp")]
    [Arguments("doctor")]
    [Arguments("init")]
    [Arguments("probe")]
    [Arguments("completions")]
    [Arguments("completions script")]
    public async Task The_usage_line_starts_with_mutato_followed_by_any_subcommands(string? command)
    {
        var args = command?.Split(' ') ?? [];
        var expected = command is null ? "mutato" : $"mutato {command}";

        // System.CommandLine localises the usage heading and reads SHELL for the default in completions help.
        var env = new Dictionary<string, string>
        {
            ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1",
            ["SHELL"] = "/bin/bash",
        };
        var help = Harness.Run("dotnet", ["exec", Harness.MutateDll, .. args, "--help"], Harness.RepoRoot,
            timeoutSec: 30, env: env);

        await Assert.That(help.ExitCode).IsEqualTo(0).Because(help.Merged);
        var usage = help.StdOut.Split('\n', StringSplitOptions.TrimEntries)
            .SkipWhile(line => line != "Usage:").Skip(1).FirstOrDefault();
        await Assert.That(usage).StartsWith(expected + " ");
    }
}

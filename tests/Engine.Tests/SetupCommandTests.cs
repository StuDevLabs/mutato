using System.Text.Json.Nodes;

namespace Engine.Tests;

public class SetupCommandTests
{
    // MutateIn adds --plain and --no-history, so it can't give us setup's default output.
    private static ProcResult Setup(string dir, params string[] args) =>
        Harness.Run("dotnet", ["exec", Harness.MutateDll, "setup", .. args], dir, timeoutSec: 30);

    [Test]
    public async Task Setup_prints_the_same_text_with_and_without_plain()
    {
        var dir = Harness.ScratchDir("setup-text");

        var setup = Setup(dir);
        var plain = Setup(dir, "--plain");

        await Assert.That(setup.ExitCode).IsEqualTo(0).Because(setup.Merged);
        await Assert.That(setup.StdOut).StartsWith("setup in ");
        await Assert.That(plain.ExitCode).IsEqualTo(0).Because(plain.Merged);
        await Assert.That(plain.StdOut).IsEqualTo(setup.StdOut);
    }

    [Test]
    [Arguments("--json", "--plain")]
    [Arguments("--plain", "--json")]
    public async Task Setup_preserves_json_output_with_plain_in_either_order(string first, string second)
    {
        var dir = Harness.ScratchDir($"setup{first}-first");

        var json = Setup(dir, "--json");
        var both = Setup(dir, first, second);

        await Assert.That(json.ExitCode).IsEqualTo(0).Because(json.Merged);
        await Assert.That(JsonNode.Parse(json.StdOut)!["directory"]).IsNotNull();
        await Assert.That(both.ExitCode).IsEqualTo(0).Because(both.Merged);
        await Assert.That(both.StdOut).IsEqualTo(json.StdOut);
    }

    [Test]
    public async Task Setup_help_lists_plain_as_an_option()
    {
        var help = Setup(Harness.RepoRoot, "--help");

        await Assert.That(help.ExitCode).IsEqualTo(0).Because(help.Merged);
        var lines = help.StdOut.Split('\n', StringSplitOptions.TrimEntries);
        await Assert.That(lines.Select(line => line.Split(' ', 2)[0])).Contains("--plain").Because(help.StdOut);
    }
}

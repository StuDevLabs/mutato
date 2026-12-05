using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato completions script &lt;shell&gt;`. The library names a script's command after the root
/// command, which is the assembly's name (Mutato.Cli) even from the installed tool, and its templates
/// mix CRLF into LF output; CliApp works around both, and these pin that the scripts complete
/// `mutato` and source cleanly in bash.
/// </summary>
public class CompletionsTests
{
    [Test]
    [Arguments("bash")]
    [Arguments("zsh")]
    [Arguments("pwsh")]
    [Arguments("fish")]
    [Arguments("nushell")]
    public async Task Script_completes_the_mutato_command_with_LF_line_endings(string shell)
    {
        var script = await Script(shell);

        await Assert.That(script).Contains("mutato");
        await Assert.That(script).DoesNotContain("Mutato.Cli");
        await Assert.That(script).DoesNotContain("\r");
        await Assert.That(script).EndsWith("\n");
    }

    [Test]
    public async Task Bash_script_registers_for_mutato() =>
        await Assert.That(await Script("bash")).Contains("complete -F _mutato mutato\n");

    [Test]
    public async Task Unknown_shell_fails() =>
        await Assert.That(await CliApp.RunAsync(["completions", "script", "tcsh"])).IsEqualTo(1);

    // TUnit's per-test capture of Console.Out only sees a partial line once the writer is flushed.
    static async Task<string> Script(string shell)
    {
        await Assert.That(await CliApp.RunAsync(["completions", "script", shell])).IsEqualTo(0);
        Console.Out.Flush();
        return TestContext.Current!.GetStandardOutput();
    }
}

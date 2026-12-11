using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// <c>--files</c> and <c>--exclude-files</c> take repeats as well as commas, as <c>--test-class</c> does.
/// </summary>
public class FilesOptionTests
{
    [Test]
    [Arguments("run")]
    [Arguments(null)]
    public async Task Files_is_repeatable_and_comma_separated(string? verb)
    {
        string[] args = ["--files", "Window*.cs", "--files", "**/Retry/*.cs,Lexer.cs"];
        var pr = CliApp.BuildRoot().Parse(verb is null ? args : [verb, .. args]);

        await Assert.That(pr.Errors).IsEmpty();
        await Assert.That(CliApp.Joined(pr.GetValue<string[]>("--files")))
            .IsEqualTo("Window*.cs,**/Retry/*.cs,Lexer.cs");
    }

    [Test]
    [Arguments("run")]
    [Arguments(null)]
    public async Task Exclude_files_is_repeatable_and_comma_separated(string? verb)
    {
        string[] args = ["--exclude-files", "**/*DbGen.fs", "--exclude-files", "Migrations/*.cs,*.gen.cs"];
        var pr = CliApp.BuildRoot().Parse(verb is null ? args : [verb, .. args]);

        await Assert.That(pr.Errors).IsEmpty();
        await Assert.That(CliApp.Joined(pr.GetValue<string[]>("--exclude-files")))
            .IsEqualTo("**/*DbGen.fs,Migrations/*.cs,*.gen.cs");
    }

    [Test]
    public async Task Survivors_files_is_repeatable_too()
    {
        var pr = RunCommands.BuildSurvivorsCommand(TimeProvider.System).Parse(["--files", "A.cs", "--files", "B.cs"]);

        await Assert.That(pr.Errors).IsEmpty();
        await Assert.That(CliApp.Joined(pr.GetValue<string[]>("--files"))).IsEqualTo("A.cs,B.cs");
    }
}

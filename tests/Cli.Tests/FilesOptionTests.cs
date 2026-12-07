using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #857: <c>--files</c> takes repeats as well as commas, as <c>--test-class</c> does. Before, a second
/// <c>--files</c> stopped the parse ("Option '--files' expects a single argument but 2 were provided").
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
    public async Task Survivors_files_is_repeatable_too()
    {
        var pr = RunCommands.BuildSurvivorsCommand().Parse(["--files", "A.cs", "--files", "B.cs"]);

        await Assert.That(pr.Errors).IsEmpty();
        await Assert.That(CliApp.Joined(pr.GetValue<string[]>("--files"))).IsEqualTo("A.cs,B.cs");
    }
}

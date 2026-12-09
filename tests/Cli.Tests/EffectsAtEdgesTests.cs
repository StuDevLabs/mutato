using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cli.Tests;

/// <summary>
/// The CLI's effects stay at its edges (ARCHITECTURE.md): only <c>Commands</c> ends the process, and only
/// <c>Presentation</c> and <c>Commands</c> write to the terminal. Everything else throws an <c>ExitException</c> to stop
/// the run, and says what it has to say through <c>SetupLog</c>, <c>Out</c> or the run's UI.
/// </summary>
public class EffectsAtEdgesTests
{
    private const string Cli = "src/Mutato.Cli";

    private static readonly string[] Edges = [$"{Cli}/Commands/", $"{Cli}/Presentation/"];

    /// <summary>A second Ctrl-C (or the window's second abort) ends the process from the signal's own thread, where
    /// nothing could catch an exception.</summary>
    private static readonly (string File, string Effect)[] Allowed = [
        ($"{Cli}/Infra/AbortSignal.cs", "Environment.Exit")
    ];

    /// <summary>A write to the console, a hand on one of its writers, or a process exit. Reading the console (its width,
    /// whether input is redirected, Ctrl-C) is not an effect.</summary>
    private static readonly HashSet<string> Effects =
    [
        "Console.Write", "Console.WriteLine", "Console.Error", "Console.Out", "Console.SetOut", "Console.SetError",
        "Environment.Exit", "Environment.FailFast",
    ];

    [Test]
    public async Task Only_Commands_and_Presentation_write_to_the_terminal_or_end_the_process()
    {
        var found = new List<string>();
        var allowedSeen = new HashSet<(string, string)>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(VerdictSource.RepoRoot, Cli), "*.cs",
                     SearchOption.AllDirectories))
        {
            var file = Path.GetRelativePath(VerdictSource.RepoRoot, path).Replace(Path.DirectorySeparatorChar, '/');
            if (file.Split('/').Any(part => part is "bin" or "obj") || Edges.Any(
                    e => file.StartsWith(e, StringComparison.Ordinal)))
            {
                continue;
            }

            // The syntax tree, not the text: a comment or a string that mentions an effect is not one.
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
            foreach (var node in root.DescendantNodes())
            {
                var effect = node switch
                {
                    MemberAccessExpressionSyntax access => $"{LastName(access.Expression)}.{access.Name.Identifier.Text}",
                    // With the type imported, the effect is a bare call: the import is what gives it away.
                    UsingDirectiveSyntax { StaticKeyword.RawKind: not 0, Name: { } name } when LastName(
                        name) is "Console" or "Environment" => $"using static {name}",
                    _ => null,
                };
                if (effect is null || (!Effects.Contains(effect) && !effect.StartsWith(
                        "using static",
                        StringComparison.Ordinal)))
                {
                    continue;
                }

                if (Allowed.Contains((file, effect)))
                {
                    allowedSeen.Add((file, effect));
                    continue;
                }

                found.Add($"{file}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {effect}");
            }
        }

        await Assert.That(found).IsEmpty()
            .Because("stop a run with ExitException, and print through SetupLog, Out or the run's UI");
        await Assert.That(Allowed.Where(a => !allowedSeen.Contains(a)).Select(a => $"{a.File}: {a.Effect}")).IsEmpty()
            .Because("an allowed effect that is gone comes off the list");
    }

    /// <summary>The last identifier of a (possibly qualified) name: <c>Console</c> for <c>global::System.Console</c>.</summary>
    private static string LastName(SyntaxNode name) => name switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        SimpleNameSyntax n => n.Identifier.Text,
        _ => "",
    };
}

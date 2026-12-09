using System.Text.RegularExpressions;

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
    private static readonly Regex Effect =
        new(@"\b(Console\.(?:Write|WriteLine|Error|Out|SetOut|SetError)|Environment\.Exit|Environment\.FailFast)\b");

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

            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                var code = CodeOf(lines[i]);
                foreach (Match m in Effect.Matches(code))
                {
                    var effect = m.Groups[1].Value;
                    if (Allowed.Contains((file, effect)))
                    {
                        allowedSeen.Add((file, effect));
                        continue;
                    }

                    found.Add($"{file}:{i + 1}: {effect}");
                }
            }
        }

        await Assert.That(found).IsEmpty()
            .Because("stop a run with ExitException, and print through SetupLog, Out or the run's UI");
        await Assert.That(Allowed.Where(a => !allowedSeen.Contains(a)).Select(a => $"{a.File}: {a.Effect}")).IsEmpty()
            .Because("an allowed effect that is gone comes off the list");
    }

    /// <summary>The line without a trailing <c>//</c> comment, or empty for a doc or line comment.</summary>
    private static string CodeOf(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
        {
            return "";
        }

        var comment = line.IndexOf("//", StringComparison.Ordinal);
        return comment < 0 ? line : line[..comment];
    }
}

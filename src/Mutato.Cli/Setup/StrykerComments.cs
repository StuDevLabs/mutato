using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Mutato.Cli.Setup;

// `mutato init`'s count of Stryker.NET's `// Stryker disable` comments. The C# wrapper reads them as Stryker.NET does
// (ADR 0004), so a repo that moves over keeps them: init only says so, and points at mutato's own spelling for new ones.
// Pure: InitCommand prints.
internal static partial class StrykerComments
{
    /// <summary>The C# sources init scans: under <paramref name="projectDir"/>, outside bin/,
    /// obj/ and dot-folders.</summary>
    public static IEnumerable<string> Sources(string projectDir) =>
        Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(projectDir, f)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .SkipLast(1)
                .Any(d => d is "bin" or "obj" || d.StartsWith('.')))
            .Order(StringComparer.Ordinal);

    /// <summary>How many `// Stryker disable` and `/* Stryker disable */` comments <paramref name="source"/>
    /// holds: comments only, not the same text in a string.</summary>
    public static int Count(string source) =>
        source.Contains("Stryker", StringComparison.OrdinalIgnoreCase)
            ? CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTrivia(descendIntoTrivia: false)
                .Count(t => (t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(
                    SyntaxKind.MultiLineCommentTrivia))
                    && Disable().IsMatch(t.ToString()))
            : 0;

    [GeneratedRegex(@"^(?://|/\*)[ \t]*Stryker[ \t]+disable\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Disable();
}

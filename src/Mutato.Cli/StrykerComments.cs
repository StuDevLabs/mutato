using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Mutato.Cli;

// `mutato init`'s scan for Stryker.NET's `// Stryker disable` comments (#466). mutato doesn't
// read them, and won't grow a comment of its own: a region that covers whole declarations
// maps to [ExcludeFromCodeCoverage], which mutato, Stryker.NET and coverage tools all honour.
// init reports each region with that suggestion, or says why there is none (part of a method,
// specific mutators only, a field). It never edits the source. Pure: InitCommand prints.
//
// Stryker's comment shape, from its CommentParser:
//   // Stryker disable [once] all|Mutator[,Mutator…] [: reason]
//   // Stryker restore all|Mutator[,Mutator…]
// `once` applies to the next syntax node; otherwise the region runs to the next restore, or
// to the end of the file.
internal static class StrykerComments
{
    static readonly Regex Comment = new(
        @"^//\s*Stryker\s+(?<verb>disable|restore)\s*(?<once>once\b)?\s*(?<what>[^:]*?)\s*(?::\s*(?<why>.*?))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>One `// Stryker disable` and what mutato's user can do about it.
    /// <see cref="Declarations"/> is non-empty only when the region is exactly those whole
    /// declarations and each can take the attribute; <see cref="Why"/> otherwise says why not.</summary>
    public sealed record Region(
        int Line,
        bool Once,
        string Mutators,
        string? Reason,
        IReadOnlyList<string> Declarations,
        string? Why)
    {
        /// <summary>The attribute to suggest, with the Stryker reason as its Justification.</summary>
        public string Attribute => Reason is { Length: > 0 } r
            ? $"[ExcludeFromCodeCoverage(Justification = \"{r.Replace("\\", "\\\\").Replace("\"", "\\\"")}\")]"
            : "[ExcludeFromCodeCoverage]";
    }

    /// <summary>The C# sources init scans: under <paramref name="projectDir"/>, outside bin/,
    /// obj/ and dot-folders.</summary>
    public static IEnumerable<string> Sources(string projectDir) =>
        Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(projectDir, f)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .SkipLast(1)
                .Any(d => d is "bin" or "obj" || d.StartsWith('.')))
            .Order(StringComparer.Ordinal);

    /// <summary>Every `// Stryker disable` in <paramref name="source"/>.</summary>
    public static IReadOnlyList<Region> Scan(string source)
    {
        // Cheap reject first: almost no file mentions Stryker.
        if (!source.Contains("Stryker", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        var comments = root.DescendantTrivia()
            .Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia))
            .Select(t => (Trivia: t, Match: Comment.Match(t.ToString())))
            .Where(c => c.Match.Success)
            .ToList();

        var regions = new List<Region>();
        for (var i = 0; i < comments.Count; i++)
        {
            var (trivia, m) = comments[i];
            if (!m.Groups["verb"].Value.Equals("disable", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var once = m.Groups["once"].Success;
            var what = m.Groups["what"].Value.Trim();
            var reason = m.Groups["why"].Success ? m.Groups["why"].Value.Trim() : null;
            var line = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

            List<MemberDeclarationSyntax> members;
            string? why;
            if (once)
            {
                // The node the comment leads: a declaration only if the comment sits right
                // above it, in its leading trivia.
                var next = trivia.Token;
                var decl = next.Parent?.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault(
                    d => d is not BaseNamespaceDeclarationSyntax && d.GetFirstToken() == next);
                members = decl is null ? [] : [decl];
                why = decl is null
                    ? $"applies to one statement in {Enclosing(root, trivia.Span.End)}{ExtractHint}"
                    : null;
            }
            else
            {
                var restore = comments.Skip(i + 1).FirstOrDefault(
                    c => c.Match.Groups["verb"].Value.Equals("restore", StringComparison.OrdinalIgnoreCase));
                var end = restore.Match is null ? root.FullSpan.End : restore.Trivia.SpanStart;
                (members, why) = Covered(root, TextSpan.FromBounds(trivia.Span.End, end));

                // `disable all` … `restore Boolean` leaves the other mutators off past the
                // restore, so the region doesn't end there and no attribute matches it.
                if (restore.Match is { } r && Mutators(r.Groups["what"].Value) is var restored
                    && !restored.Contains("all") && !restored.SetEquals(Mutators(what)))
                {
                    members = [];
                    why = $"is only partly restored (`{r.Value.Trim()}` at line {restore.Trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1}), "
                        + "so some mutators stay disabled past it";
                }
            }

            why ??= members.Select(Unattributable).FirstOrDefault(w => w is not null);
            if (why is null && !what.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                why = $"disables only {what}; [ExcludeFromCodeCoverage] would drop every mutant there";
            }

            regions.Add(new Region(line, once, what, reason, why is null ? [.. members.Select(Describe)] : [], why));
        }

        return regions;
    }

    static HashSet<string> Mutators(string what) => new(
        what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        StringComparer.OrdinalIgnoreCase);

    const string ExtractHint = "; extract that code into a method to mark it";

    // The declarations a region is made of: the outermost members whose whole span lies inside
    // it. Any other code in the region (a statement, part of a member) means it is not.
    static (List<MemberDeclarationSyntax>, string?) Covered(SyntaxNode root, TextSpan region)
    {
        var members = root.DescendantNodes(region)
            .OfType<MemberDeclarationSyntax>()
            .Where(d => d is not BaseNamespaceDeclarationSyntax && region.Contains(d.Span))
            .Where(d => !d.Ancestors().OfType<MemberDeclarationSyntax>().Any(
                a => a is not BaseNamespaceDeclarationSyntax && region.Contains(a.Span)))
            .ToList();

        var stray = root.DescendantTokens(region)
            .Where(t => region.Contains(t.Span) && !members.Any(d => d.Span.Contains(t.Span)))
            // a declaration's closing braces may sit inside a region it doesn't belong to
            // (and an enum member's separating comma belongs to no member at all)
            .FirstOrDefault(t => !t.IsKind(SyntaxKind.CloseBraceToken) && !t.IsKind(SyntaxKind.EndOfFileToken)
                && !(t.IsKind(SyntaxKind.CommaToken) && t.Parent is EnumDeclarationSyntax));

        if (stray != default)
        {
            return ([], $"covers part of {Enclosing(root, stray.SpanStart)}{ExtractHint}");
        }

        return members.Count == 0 ? ([], "covers no code") : (members, null);
    }

    // [ExcludeFromCodeCoverage]'s targets: class, struct, constructor, method, property, event.
    static string? Unattributable(MemberDeclarationSyntax d) => d switch
    {
        BaseFieldDeclarationSyntax and not EventFieldDeclarationSyntax =>
            $"covers a field ({Describe(d)}), which can't take [ExcludeFromCodeCoverage]",
        InterfaceDeclarationSyntax or EnumDeclarationSyntax or DelegateDeclarationSyntax =>
            $"covers {Describe(d)}, which can't take [ExcludeFromCodeCoverage]",
        // a top-level local function takes the attribute; any other top-level statement doesn't
        GlobalStatementSyntax { Statement: LocalFunctionStatementSyntax } => null,
        GlobalStatementSyntax => "covers top-level statements, which can't take [ExcludeFromCodeCoverage]",
        EnumMemberDeclarationSyntax => $"covers an enum member ({Describe(d)}), which can't take [ExcludeFromCodeCoverage]",
        // mutato reads the attribute off the type's symbol, which every part shares
        TypeDeclarationSyntax t when t.Modifiers.Any(SyntaxKind.PartialKeyword) =>
            $"covers one part of partial {Describe(d)}; [ExcludeFromCodeCoverage] there would exclude every part",
        _ => null,
    };

    static string Enclosing(SyntaxNode root, int position) =>
        root.FindToken(position).Parent?.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault(
            d => d is not BaseNamespaceDeclarationSyntax) is { } d
            ? Describe(d)
            : "the file";

    /// <summary>A declaration as a reader would name it: <c>Pool.Rent</c>,
    /// <c>JobPool's static constructor</c>, <c>class Pool</c>.</summary>
    static string Describe(MemberDeclarationSyntax d)
    {
        var owner = d.Parent is BaseTypeDeclarationSyntax t ? t.Identifier.ValueText : null;

        string Qualify(string name) => owner is null ? name : $"{owner}.{name}";

        return d switch
        {
            ConstructorDeclarationSyntax c => c.Modifiers.Any(SyntaxKind.StaticKeyword)
                ? $"{c.Identifier.ValueText}'s static constructor"
                : $"{c.Identifier.ValueText}'s constructor",
            TypeDeclarationSyntax b => $"{b.Keyword.ValueText} {b.Identifier.ValueText}",
            EnumDeclarationSyntax en => $"enum {en.Identifier.ValueText}",
            DelegateDeclarationSyntax dd => $"delegate {dd.Identifier.ValueText}",
            MethodDeclarationSyntax md => Qualify(md.Identifier.ValueText),
            PropertyDeclarationSyntax p => Qualify(p.Identifier.ValueText),
            EventDeclarationSyntax e => Qualify(e.Identifier.ValueText),
            BaseFieldDeclarationSyntax f => Qualify(
                string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.ValueText))),
            IndexerDeclarationSyntax => Qualify("this[]"),
            GlobalStatementSyntax { Statement: LocalFunctionStatementSyntax lf } => lf.Identifier.ValueText,
            EnumMemberDeclarationSyntax em => Qualify(em.Identifier.ValueText),
            OperatorDeclarationSyntax o => Qualify($"operator {o.OperatorToken.ValueText}"),
            _ => Qualify(d.Kind().ToString()),
        };
    }
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cli.Tests;

/// <summary>
/// The source that can change a mutant's verdict once its key is fixed, and its hash, which
/// <see cref="Mutato.Cli.History.VerdictEpoch.SourcePin"/> pins. Changes to the mutants themselves (operators, spans,
/// replacements) need no place here: they re-key the mutant through <c>MutantKeys</c>. Nor does what a gate already
/// keys on (the host, the setup's target framework, configuration and selection), or what only moves speed or what is
/// shown. Where a file was in doubt it is in: a false alarm costs one edit.
/// </summary>
internal static partial class VerdictSource
{
    /// <summary>Repo-relative folders (every .cs, .fs and project file under them) and files.</summary>
    public static readonly string[] Scope =
    [
        // The runtime the mutated code calls and its guards, and the hooks package's build files.
        "src/Mutato.Runtime/",
        "src/Mutato.Testing/",
        // The rewriters: the code they emit around each mutant, the request that steers them, and the catalog that
        // routes each mutant.
        "src/Mutato.CscWrapper/",
        "src/Mutato.FscWrapper/",
        "src/Shared/InstrumentationRequest.cs",
        "src/Shared/MutantCatalog.cs",
        "src/Shared/TargetCompiles.cs",
        // The xUnit runner settings both xUnit drivers load (xunit.runner.json and testconfig.json).
        "src/Shared/XunitTestConfig.cs",
        // The worker: the agent, its hosts and drivers and their protocol: VSTest, xUnit v3 (both majors), MTP, TUnit,
        // NUnit.
        "src/Mutato.Agent/",
        "src/Mutato.HostContract/",
        "src/Mutato.XunitDriver/",
        "src/Mutato.Xunit3Driver/",
        "src/Mutato.Xunit2Driver/",
        "src/Mutato.VsTestDriver/",
        "src/Mutato.MtpDriver/",
        "src/Mutato.Cli/Sweep/WorkerPool.cs",
        "src/Mutato.Cli/Sweep/IWorkerPool.cs",
        "src/Mutato.Cli/Sweep/IWorker.cs",
        // The folder each test process starts in, and whether the suite writes into it.
        "src/Mutato.Cli/Build/OutputFolder.cs",
        "src/Mutato.Cli/Build/OutputFolderPrint.cs",
        "src/Mutato.Cli/Sweep/TestHostEnv.cs",
        "src/Mutato.Cli/Infra/TestSlot.cs",
        // How the instrumented build is made and loaded: a stale cache, a wrong id base or another code generator all
        // run a different mutant under the same key.
        "src/Mutato.Cli/Build/BuildTooling.cs",
        "src/Mutato.Cli/Build/PropertyReads.cs",
        "src/Mutato.Cli/Build/SuiteBuild.cs",
        "src/Mutato.Cli/Build/RunBuild.cs",
        "src/Mutato.Cli/Build/InstrumentCache.cs",
        "src/Mutato.Cli/Build/InstrumentationRecovery.cs",
        "src/Mutato.Cli/Build/Precompile.cs",
        "src/Mutato.Cli/History/IdBases.cs",
        "src/Mutato.Cli/Setup/LinkedSources.cs",
        // Scoring: budgets and timeouts, hang and kill classification, clean replay, the rechecks, the routing a
        // verdict comes out of, and the history rules that send a mutant to a fresh read.
        "src/Mutato.Cli/Run/Orchestrator.cs",
        "src/Mutato.Cli/Sweep/SuiteRun.cs",
        "src/Mutato.Cli/Sweep/SweptSuite.cs",
        "src/Mutato.Cli/Sweep/SweepPriors.cs",
        "src/Mutato.Cli/Sweep/AfterSweep.cs",
        "src/Mutato.Cli/Sweep/SweepDoubts.cs",
        "src/Mutato.Cli/Sweep/ColdHandover.cs",
        "src/Mutato.Cli/History/RunObservations.cs",
        "src/Mutato.Cli/Build/SuiteBuilds.cs",
        "src/Mutato.Cli/Scope/RunScope.cs",
        "src/Mutato.Cli/Setup/Suite.cs",
        "src/Mutato.Cli/History/SuiteHistory.cs",
        "src/Mutato.Cli/Coverage/SuiteCoverage.cs",
        "src/Mutato.Cli/Sweep/SuiteSweep.cs",
        "src/Mutato.Cli/Setup/RunPlan.cs",
        "src/Mutato.Cli/Setup/RunPlan.Resolve.cs",
        "src/Mutato.Cli/Coverage/CoverageMap.cs",
        "src/Mutato.Cli/Coverage/SuiteBaseline.cs",
        "src/Mutato.Cli/Coverage/SuiteRoutes.cs",
        "src/Mutato.Cli/Sweep/SweepBudget.cs",
        "src/Mutato.Cli/Sweep/BudgetedTests.cs",
        "src/Mutato.Cli/Sweep/WarmSweep.cs",
        "src/Mutato.Cli/Sweep/WarmSweep.MutantRead.cs",
        "src/Mutato.Cli/Sweep/LaneQueue.cs",
        "src/Mutato.Cli/Sweep/WarmKills.cs",
        "src/Mutato.Cli/Sweep/ColdSweep.cs",
        "src/Mutato.Cli/Sweep/ColdPhaseOutcome.cs",
        "src/Mutato.Cli/Sweep/Rechecks.cs",
        "src/Mutato.Cli/Sweep/HeldKill.cs",
        "src/Mutato.Cli/Sweep/CollisionKill.cs",
        "src/Mutato.Cli/Sweep/DriftDetector.cs",
        "src/Mutato.Cli/Sweep/ColdOutput.cs",
        "src/Mutato.Cli/Sweep/ColdProbePlan.cs",
        "src/Mutato.Cli/Sweep/FirstTouchShelf.cs",
        "src/Mutato.Cli/Coverage/FirstTouchScan.cs",
        "src/Mutato.Cli/Coverage/SharedFailures.cs",
        "src/Mutato.Cli/Verdicts/AloneRescore.cs",
        "src/Mutato.Cli/Sweep/SpinWatch.cs",
        "src/Mutato.Cli/History/RecheckMemory.cs",
        "src/Mutato.Cli/History/HistoryReuse.cs",
        "src/Mutato.Cli/History/RunHistory.cs",
        "src/Mutato.Cli/History/TestCodeFingerprint.cs",
        "src/Mutato.Cli/History/TestSet.cs",
        "src/Mutato.Cli/Verdicts/SuiteVerdicts.cs",
        "src/Mutato.Cli/Verdicts/VerdictLedger.cs",
        "src/Mutato.Cli/Verdicts/MutantDecision.cs",
        "src/Mutato.Cli/Verdicts/RecheckPlan.cs",
        "src/Mutato.Cli/Verdicts/Readings.cs",
        "src/Mutato.Cli/Verdicts/ReadingPath.cs",
        "src/Mutato.Cli/Verdicts/KillTrust.cs",
        "src/Mutato.Cli/Verdicts/ColdDecision.cs",
    ];

    /// <summary>The repo checkout these tests were built from.</summary>
    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mutato.slnx")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new InvalidOperationException("no Mutato.slnx above the test output");
        }
    }

    /// <summary>The files <paramref name="scope"/> names under <paramref name="root"/>, repo-relative with forward
    /// slashes, in ordinal order. A named file or folder that is gone throws: a rename would otherwise drop it from
    /// the guard without a word.</summary>
    public static List<string> Files(string root, IEnumerable<string> scope)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in scope)
        {
            var full = Path.Combine(root, entry);
            if (entry.EndsWith('/'))
            {
                if (!Directory.Exists(full))
                {
                    throw new DirectoryNotFoundException($"the verdict guard names {entry}, which is gone");
                }
                foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    if (Kind(rel) is not null && !rel.Contains("/bin/") && !rel.Contains("/obj/"))
                    {
                        files.Add(rel);
                    }
                }
            }
            else if (File.Exists(full))
            {
                files.Add(entry);
            }
            else
            {
                throw new FileNotFoundException($"the verdict guard names {entry}, which is gone");
            }
        }
        return [.. files];
    }

    /// <summary>The hash of every file in <paramref name="scope"/>, each by its path and its normalised text: 16 hex
    /// digits.</summary>
    public static string Hash(string root, IEnumerable<string> scope)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var rel in Files(root, scope))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(rel + "\0"));
            sha.AppendData(Encoding.UTF8.GetBytes(Normalise(rel, File.ReadAllText(Path.Combine(root, rel))) + "\0"));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset())[..16];
    }

    private enum SourceKind
    {
        CSharp,
        FSharp,
        Xml,
    }

    private static SourceKind? Kind(string path) => Path.GetExtension(path) switch
    {
        ".cs" => SourceKind.CSharp,
        ".fs" or ".fsi" => SourceKind.FSharp,
        ".csproj" or ".fsproj" or ".props" or ".targets" => SourceKind.Xml,
        _ => null,
    };

    /// <summary>The text with what a formatter or a comment edit changes taken out.</summary>
    public static string Normalise(string path, string text) => Kind(path) switch
    {
        SourceKind.CSharp => CSharp(text),
        SourceKind.FSharp => FSharp(text),
        SourceKind.Xml => Xml(text),
        _ => text.ReplaceLineEndings("\n"),
    };

    /// <summary>C#: Roslyn's tokens, one per line, with no trivia but the preprocessor's, after
    /// <see cref="CurbForms"/>. Code an <c>#if</c> turns off is trivia too, so it is read as tokens of its
    /// own.</summary>
    private static string CSharp(string text)
    {
        var sb = new StringBuilder();
        var root = new CurbForms().Visit(CSharpSyntaxTree.ParseText(text).GetRoot());
        foreach (var token in root.DescendantTokens())
        {
            Trivia(token.LeadingTrivia);
            sb.Append(token.Text).Append('\n');
            Trivia(token.TrailingTrivia);
        }
        return sb.ToString();

        void Trivia(SyntaxTriviaList list)
        {
            foreach (var t in list)
            {
                if (t.IsDirective)
                {
                    foreach (var d in t.GetStructure()!.DescendantTokens())
                    {
                        sb.Append(d.Text).Append(' ');
                    }
                    sb.Append('\n');
                }
                else if (t.IsKind(SyntaxKind.DisabledTextTrivia))
                {
                    foreach (var d in SyntaxFactory.ParseTokens(t.ToString()))
                    {
                        sb.Append(d.Text).Append('\n');
                    }
                }
            }
        }
    }

    /// <summary>
    /// The choices Curb makes beyond layout, each written one way: braces around every statement a loop, an <c>if</c>,
    /// a <c>using</c> or a <c>lock</c> controls, and an expression body for a body that is one expression (Curb turns
    /// <c>{ return x; }</c> into <c>=&gt; x</c> when it fits a line, and back when it doesn't). Nothing that holds a
    /// directive is collapsed: the tokens it drops would take an <c>#if</c> and the code it turns off with them.
    /// </summary>
    private sealed class CurbForms : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitIfStatement(IfStatementSyntax node) =>
            base.VisitIfStatement(node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitElseClause(ElseClauseSyntax node) => base.VisitElseClause(
            node.Statement is IfStatementSyntax ? node : node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitForStatement(ForStatementSyntax node) =>
            base.VisitForStatement(node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node) =>
            base.VisitForEachStatement(node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node) =>
            base.VisitForEachVariableStatement(node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node) =>
            base.VisitWhileStatement(node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitDoStatement(DoStatementSyntax node) =>
            base.VisitDoStatement(node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitLockStatement(LockStatementSyntax node) =>
            base.VisitLockStatement(node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitFixedStatement(FixedStatementSyntax node) =>
            base.VisitFixedStatement(node.WithStatement(Braced(node.Statement)));

        // using (a) using (b) { } stacks, as Curb leaves it.
        public override SyntaxNode? VisitUsingStatement(UsingStatementSyntax node) => base.VisitUsingStatement(
            node.Statement is UsingStatementSyntax ? node : node.WithStatement(Braced(node.Statement)));

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node) =>
            base.VisitMethodDeclaration(Arrow(node.Body) is { } e
                ? node.WithBody(null).WithExpressionBody(e).WithSemicolonToken(Semicolon)
                : node);

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) =>
            base.VisitLocalFunctionStatement(Arrow(node.Body) is { } e
                ? node.WithBody(null).WithExpressionBody(e).WithSemicolonToken(Semicolon)
                : node);

        public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node) =>
            base.VisitConstructorDeclaration(Arrow(node.Body) is { } e
                ? node.WithBody(null).WithExpressionBody(e).WithSemicolonToken(Semicolon)
                : node);

        public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node) =>
            base.VisitOperatorDeclaration(Arrow(node.Body) is { } e
                ? node.WithBody(null).WithExpressionBody(e).WithSemicolonToken(Semicolon)
                : node);

        public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node) =>
            base.VisitConversionOperatorDeclaration(Arrow(node.Body) is { } e
                ? node.WithBody(null).WithExpressionBody(e).WithSemicolonToken(Semicolon)
                : node);

        public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node) =>
            base.VisitAccessorDeclaration(Arrow(node.Body) is { } e
                ? node.WithBody(null).WithExpressionBody(e).WithSemicolonToken(Semicolon)
                : node);

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) =>
            base.VisitParenthesizedLambdaExpression(Returned(node.Block) is { } e
                ? node.WithBlock(null).WithExpressionBody(e)
                : node);

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) =>
            base.VisitSimpleLambdaExpression(Returned(node.Block) is { } e
                ? node.WithBlock(null).WithExpressionBody(e)
                : node);

        // int P { get => x; } and int P => x.
        public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node)
        {
            var visited = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(node)!;
            return visited.AccessorList is { Accessors: [var get], ContainsDirectives: false }
                && get.IsKind(SyntaxKind.GetAccessorDeclaration)
                && get is { AttributeLists.Count: 0, Modifiers.Count: 0, ExpressionBody: { } body }
                ? visited.WithAccessorList(null).WithExpressionBody(body).WithSemicolonToken(Semicolon)
                : visited;
        }

        /// <summary>The expression a lambda's block returns, when returning it is all the block does. Not a block that
        /// only calls: <c>() =&gt; { P(); }</c> converts to an <c>Action</c> alone, and an overload can tell it from
        /// <c>() =&gt; P()</c>.</summary>
        private static ExpressionSyntax? Returned(BlockSyntax? block) =>
            block?.Statements is [ReturnStatementSyntax { Expression: { } x }]
            && !block.ContainsDirectives
                ? x
                : null;

        private static SyntaxToken Semicolon => SyntaxFactory.Token(SyntaxKind.SemicolonToken);

        private static StatementSyntax Braced(StatementSyntax s) => s is BlockSyntax ? s : SyntaxFactory.Block(s);

        /// <summary>The one expression a block body is: its only statement, a <c>return x;</c>, an expression or a
        /// <c>throw</c>.</summary>
        private static ArrowExpressionClauseSyntax? Arrow(BlockSyntax? body) => body?.Statements is [var only]
            && !body.ContainsDirectives
            && only switch
            {
                ReturnStatementSyntax { Expression: { } x } => x,
                ExpressionStatementSyntax { Expression: var x } => x,
                ThrowStatementSyntax { Expression: { } x } => SyntaxFactory.ThrowExpression(x),
                _ => null,
            } is { } e
            ? SyntaxFactory.ArrowExpressionClause(e)
            : null;
    }

    /// <summary>F#: the text with comments, whitespace and semicolons taken out, except inside string and character
    /// literals, and kept as one space between two names, so <c>f x</c> (an application) is not <c>fx</c>, and before
    /// a prefix sign, so <c>a -b</c> (another application) is not <c>a - b</c>. Fantomas
    /// moves line breaks and indentation and trades a list's semicolons for line breaks, so none of the three may count.
    /// The price: an indentation-only edit that changes what F# code means, or <c>[ a; b ]</c> becoming
    /// <c>[ a b ]</c>, goes unseen.</summary>
    private static string FSharp(string text)
    {
        var sb = new StringBuilder(text.Length);
        // String and character literals, kept aside while the code around them is normalised: sb holds a placeholder
        // for each, so nothing below rewrites what is inside one.
        var literals = new List<string>();
        var i = 0;
        // Where in sb the last identifier or keyword began: with the whitespace gone, sb alone can't tell "with" from
        // the end of "startswith".
        var word = -1;
        // Whether layout, a semicolon or a comment came since the last thing kept: between two names it stays as one
        // space, so f x (an application) is not fx (a name).
        var gap = false;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '/' && At(i + 1, '/'))
            {
                gap = true;
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '(' && At(i + 1, '*') && !At(i + 2, ')'))
            {
                gap = true;
                // Block comments nest; (*) is the multiplication operator, not one.
                var depth = 0;
                do
                {
                    if (text[i] == '(' && At(i + 1, '*'))
                    {
                        depth++;
                        i += 2;
                    }
                    else if (text[i] == '*' && At(i + 1, ')'))
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                } while (depth > 0 && i < text.Length);
            }
            else if (c == '"')
            {
                var start = i;
                var verbatim = i > 0 && text[i - 1] == '@' || i > 1 && text[i - 1] == '$' && text[i - 2] == '@';
                if (At(i + 1, '"') && At(i + 2, '"'))
                {
                    var end = text.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 3;
                }
                else
                {
                    i++;
                    while (i < text.Length)
                    {
                        if (text[i] == '\\' && !verbatim)
                        {
                            i += 2;
                        }
                        else if (text[i] == '"' && verbatim && At(i + 1, '"'))
                        {
                            i += 2;
                        }
                        else if (text[i] == '"')
                        {
                            i++;
                            break;
                        }
                        else
                        {
                            i++;
                        }
                    }
                }
                Literal(text[start..Math.Min(i, text.Length)]);
                gap = false;
            }
            else if (c == '\'' && CharLiteralLength(i) is var n and > 0)
            {
                Literal(text.Substring(i, n));
                i += n;
                gap = false;
            }
            else if (char.IsWhiteSpace(c) || c == ';' || (c == '|' && LeadingBar(i)))
            {
                gap = true;
                i++;
            }
            else if (c is '-' or '+' && gap && sb.Length > 0 && (IsIdentifier(sb[^1]) || sb[^1] is ')' or ']' or '}')
                && i + 1 < text.Length && (char.IsLetterOrDigit(text[i + 1]) || text[i + 1] is '(' or '[' or '_' or '"'))
            {
                // f -1 applies f to -1 where f - 1 subtracts: a prefix sign keeps the space before it.
                sb.Append(' ').Append(c);
                gap = false;
                i++;
            }
            else
            {
                if (IsIdentifier(c) && (i == 0 || !IsIdentifier(text[i - 1])))
                {
                    // After an attribute too, so [<Literal>] let x reads the same wherever the attribute sits.
                    if (gap && sb.Length > 0 && (IsIdentifier(
                            sb[^1]) || sb[^1] == ']' && sb.Length > 1 && sb[^2] == '>'))
                    {
                        sb.Append(' ');
                    }
                    word = sb.Length;
                }
                sb.Append(c);
                gap = false;
                i++;
            }
        }
        // let [<Literal>] x and [<Literal>] let x: Fantomas writes the second.
        return Placeholder().Replace(LetAttributes().Replace(sb.ToString(), "$1 let"),
            m => literals[int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture)]);

        void Literal(string literal)
        {
            sb.Append('\u0001').Append(literals.Count.ToString(CultureInfo.InvariantCulture)).Append('\u0002');
            literals.Add(literal);
        }

        bool At(int at, char ch) => at < text.Length && text[at] == ch;

        // The bar before a match's or a union's first case, which Fantomas adds: after with, function or =, and not an
        // operator (||, |>, |], |}).
        bool LeadingBar(int at)
        {
            if (at + 1 < text.Length && text[at + 1] is '|' or '>' or ']' or '}')
            {
                return false;
            }
            if (sb.Length > 0 && sb[^1] == '=')
            {
                return true;
            }
            var last = word >= 0 ? sb.ToString(word, sb.Length - word) : "";
            return last is "with" or "function";
        }

        static bool IsIdentifier(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '\'';

        // 'a', '\n', '\'', 'A', '"': a character literal, not a type parameter ('T) or a prime (x').
        int CharLiteralLength(int at)
        {
            if (at > 0 && (char.IsLetterOrDigit(text[at - 1]) || text[at - 1] == '_'))
            {
                return 0;
            }
            if (At(at + 1, '\\'))
            {
                var close = text.IndexOf('\'', at + 3);
                return close > 0 && close - at <= 10 ? close - at + 1 : 0;
            }
            return At(at + 2, '\'') ? 3 : 0;
        }
    }

    // The let, with the space that parted it from a name before it: the attribute needs none.
    [GeneratedRegex(@"(?:(?<=[\w']) |(?<![\w' ]))let((?:\[<.*?>\])+)")]
    private static partial Regex LetAttributes();

    [GeneratedRegex("\u0001([0-9]+)\u0002")]
    private static partial Regex Placeholder();

    /// <summary>Project and build files: the elements and attributes, without comments or layout.</summary>
    private static string Xml(string text)
    {
        var doc = XDocument.Parse(text);
        doc.DescendantNodes().OfType<XComment>().ToList().ForEach(c => c.Remove());
        return doc.Root!.ToString(SaveOptions.DisableFormatting);
    }
}

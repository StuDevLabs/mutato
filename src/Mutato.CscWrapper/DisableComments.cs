using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;

/// <summary>
/// The disable comments in one file (ADR 0004). <c>// Stryker disable …</c> is read the way Stryker.NET reads it, so a
/// repo that moves over loses the same mutants; <c>// mutation disable …</c> is mutato's own grammar. <see cref="Reason"/>
/// answers for one mutant; <see cref="Warnings"/>, once the file is rewritten, names each comment that took nothing out
/// or couldn't be read.
/// </summary>
sealed partial class DisableComments
{
    public static readonly DisableComments None = new("", []);

    private readonly string file;
    private readonly List<Directive> directives;
    private readonly Dictionary<int, Directive> strykerAt;

    // The Stryker spelling: what each node's context holds, for the nodes where it holds anything.
    private readonly Dictionary<SyntaxNode, (ImmutableHashSet<string> Categories, Directive Source)> stryker = [];

    // The mutation spelling: what `once` and end-of-line comments cover, and each scope's own regions, in order.
    private readonly List<(SyntaxNode Target, Directive Source)> covers = [];
    private readonly Dictionary<SyntaxNode, List<Directive>> regions = [];

    private DisableComments(string file, List<Directive> directives)
    {
        this.file = file;
        this.directives = directives;
        strykerAt = directives.Where(d => d.Stryker && d.Applies).ToDictionary(d => d.Trivia.SpanStart);
    }

    /// <summary>True for a file without a disable comment.</summary>
    public bool IsEmpty => directives.Count == 0;

    /// <summary>The disable comments in <paramref name="tree"/>, <see cref="None"/> for a file without any.</summary>
    public static DisableComments Read(SyntaxTree tree, string file)
    {
        var text = tree.GetText().ToString();
        if (!text.Contains("stryker", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("mutation", StringComparison.OrdinalIgnoreCase))
        {
            return None;
        }

        var root = tree.GetRoot();
        var found = root.DescendantTrivia(descendIntoTrivia: false)
            .Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia))
            .Select(Directive.Parse)
            .OfType<Directive>()
            .ToList();
        if (found.Count == 0)
        {
            return None;
        }

        var comments = new DisableComments(file, found);
        if (found.Any(d => d.Stryker))
        {
            comments.WalkStryker(root);
        }
        comments.PlaceMutation(found.Where(d => !d.Stryker && d.Applies));
        return comments;
    }

    /// <summary>Why a comment takes out the mutant of <paramref name="category"/> at <paramref name="loc"/>, or null
    /// when none does. <paramref name="loc"/> and <paramref name="symbol"/> tell apart the mutants of one category that
    /// Stryker makes with different mutators.</summary>
    public string? Reason(SyntaxNode loc, string category, string symbol)
    {
        if (directives.Count == 0)
        {
            return null;
        }

        if (stryker.TryGetValue(loc, out var context)
            && context.Categories.Contains(StrykerKind(loc, category, symbol)))
        {
            context.Source.Used = true;
            return context.Source.Reason;
        }

        foreach (var (target, source) in covers)
        {
            if (source.Categories.Contains(category) && target.Span.Contains(loc.SpanStart))
            {
                source.Used = true;
                return source.Reason;
            }
        }

        if (ActiveAt(loc, loc.SpanStart).GetValueOrDefault(category) is { } region)
        {
            region.Used = true;
            return region.Reason;
        }

        return null;
    }

    /// <summary>Each comment that took nothing out, couldn't be read, or (the mutation spelling) restored nothing or
    /// had nothing to cover, as <c>File.cs:12: `comment`: why</c>. <paramref name="unused"/> false leaves out the
    /// comments that took nothing out, for a rewrite that didn't visit every type.</summary>
    public IEnumerable<string> Warnings(bool unused)
    {
        foreach (var d in directives)
        {
            var why = d.Error
                ?? (d.Disable && unused && !d.Used ? "leaves no mutant out" : null)
                ?? (!d.Stryker && !d.Disable && !RestoresAnything(d) ? "has nothing to restore" : null);
            if (why is not null)
            {
                yield return $"{Path.GetFileName(file)}:{d.Line}: `{d.Text}` {why}";
            }
        }
    }

    // ----- the Stryker spelling -----

    // A category Stryker spreads over several mutators (MutationOperators.StrykerShared) is held as one kind per
    // mutator, `Pattern(Logical)`. Each mutant of it is the kind of the mutator that makes the same change; one Stryker
    // has no counterpart to (some forced conditions, a removed `?.`) keeps the bare category, which only `all` holds.
    private static string Part(string category, string mutator) => $"{category}({mutator})";

    private static string StrykerKind(SyntaxNode loc, string category, string symbol) => category switch
    {
        "Pattern" => Part(category, symbol is "and -> or" or "or -> and" ? "Logical" : "Equality"),
        "ForcedConditional" when loc.Parent is ConditionalExpressionSyntax t && t.Condition == loc
            => Part(category, "Conditional"),
        "ForcedConditional" when StrykerNegates(loc) => Part(category, "Boolean"),
        "NullHandling" when symbol is "a ?? b -> a" or "a ?? b -> b" => Part(category, "NullCoalescing"),
        "NullHandling" when symbol is "??= -> =" => Part(category, "Assignment"),
        _ => category,
    };

    // The kinds a Stryker mutator name covers.
    private static IEnumerable<string> StrykerKinds(string mutator, IEnumerable<string> categories) =>
        categories.Select(c => MutationOperators.StrykerShared.TryGetValue(c, out var owners)
            ? Part(c, owners.First(o => o.Equals(mutator, StringComparison.OrdinalIgnoreCase)))
            : c);

    // Stryker's Boolean mutator negates an `if`'s or a `while`'s condition (its NegateConditionMutator), except an `is`
    // pattern written bare and the conditions its other mutators already flip: `!x`, `==` and `!=`, in parentheses
    // or not.
    private static bool StrykerNegates(SyntaxNode loc) =>
        loc is ExpressionSyntax condition and not IsPatternExpressionSyntax
        && loc.Parent switch
        {
            IfStatementSyntax s => s.Condition == loc,
            WhileStatementSyntax s => s.Condition == loc,
            _ => false,
        }
        && !FlippedByOthers(condition);

    private static bool FlippedByOthers(ExpressionSyntax e) =>
        e is ParenthesizedExpressionSyntax p ? FlippedByOthers(p.Expression)
            : e.Kind() is SyntaxKind.LogicalNotExpression or SyntaxKind.EqualsExpression
                or SyntaxKind.NotEqualsExpression;

    // Stryker.NET's orchestrators, in order down the tree: a block or a member gets a context of its own, then the
    // comments before the node apply to the context in hand. `once` applies to a copy that only the node's subtree
    // sees; without it, the change is to the context in hand, so it carries on to the siblings after the node until
    // that block or member ends.
    private void WalkStryker(SyntaxNode root)
    {
        var stack = new Stack<(SyntaxNode Node, StrykerContext Context)>();
        stack.Push((root, new StrykerContext()));
        while (stack.Count > 0)
        {
            var (node, context) = stack.Pop();
            if (node is BlockSyntax or MemberDeclarationSyntax or AccessorDeclarationSyntax
                or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax or ConstructorInitializerSyntax)
            {
                context = context.Copy();
            }

            foreach (var d in StrykerBefore(node))
            {
                if (d.Once)
                {
                    context = context.Copy();
                }
                context.Apply(d);
            }

            if (context.Source is { } source && !context.Categories.IsEmpty)
            {
                stryker[node] = (context.Categories, source);
            }

            foreach (var child in node.ChildNodes().Reverse())
            {
                stack.Push((child, context));
            }
        }
    }

    // The comments Stryker reads for a node: those after the token before it, on the same line, then those before its
    // first token.
    private IEnumerable<Directive> StrykerBefore(SyntaxNode node)
    {
        var first = node.GetFirstToken(includeZeroWidth: true);
        foreach (var t in first.GetPreviousToken(includeZeroWidth: true).TrailingTrivia.Concat(first.LeadingTrivia))
        {
            if (strykerAt.TryGetValue(t.SpanStart, out var d) && d.Trivia == t)
            {
                yield return d;
            }
        }
    }

    private sealed class StrykerContext
    {
        public ImmutableHashSet<string> Categories
        {
            get; private set;
        } = [];

        public Directive? Source
        {
            get; private set;
        }

        public StrykerContext Copy() => new() { Categories = Categories, Source = Source };

        // `disable` replaces the set; `restore` takes its operators out of it.
        public void Apply(Directive d)
        {
            if (d.Disable)
            {
                Categories = d.Categories;
                Source = d;
            }
            else
            {
                Categories = Categories.Except(d.Categories);
            }
        }
    }

    // ----- the mutation spelling -----

    private void PlaceMutation(IEnumerable<Directive> found)
    {
        foreach (var d in found)
        {
            var token = d.Trivia.Token;
            if (token.TrailingTrivia.Contains(d.Trivia))
            {
                if (!d.Disable)
                {
                    d.Error = "restores at the end of a line; put it on a line of its own";
                }
                else if (StatementEnding(token) is { } statement)
                {
                    covers.Add((statement, d));
                }
                else
                {
                    d.Error = "ends no statement; put a `disable once` on the line above instead";
                }
            }
            else if (d.Once)
            {
                if (!d.Disable)
                {
                    d.Error = "`restore` takes no `once`";
                }
                else if (NodeStarting(token) is { } node)
                {
                    covers.Add((node, d));
                }
                else
                {
                    d.Error = "has no statement or declaration after it to cover";
                }
            }
            else
            {
                var scope = ScopeOf(d.Trivia.Token.Parent!, d.Trivia.SpanStart);
                if (!regions.TryGetValue(scope, out var list))
                {
                    regions[scope] = list = [];
                }
                list.Add(d);
            }
        }
    }

    // The innermost statement or declaration that `token` ends: after a braceless `else`, its statement, not the
    // whole `if` the same `;` ends.
    private static SyntaxNode? StatementEnding(SyntaxToken token)
    {
        for (var n = token.Parent; n is not null && n.GetLastToken() == token; n = n.Parent)
        {
            if (n is StatementSyntax or MemberDeclarationSyntax or AccessorDeclarationSyntax)
            {
                return n;
            }
        }
        return null;
    }

    // The outermost node that starts at `token`, short of the whole file.
    private static SyntaxNode? NodeStarting(SyntaxToken token)
    {
        SyntaxNode? found = null;
        for (var n = token.Parent; n is not null and not CompilationUnitSyntax && n.GetFirstToken() == token; n = n.Parent)
        {
            found = n;
        }
        return found;
    }

    // Every node with braces of its own a comment can sit inside.
    private static bool IsScope(SyntaxNode n) =>
        n is BlockSyntax or SwitchStatementSyntax or SwitchExpressionSyntax or InitializerExpressionSyntax
            or AnonymousObjectCreationExpressionSyntax or AccessorListSyntax or BaseTypeDeclarationSyntax
            or BaseNamespaceDeclarationSyntax or CompilationUnitSyntax;

    // The innermost braces that hold `position` (the file, for none).
    private static SyntaxNode ScopeOf(SyntaxNode from, int position) =>
        from.AncestorsAndSelf().First(n => IsScope(n) && (n is CompilationUnitSyntax || n.Span.Contains(position)));

    // What the regions leave disabled at `position`, by category: each scope around it, outermost first, applies its
    // own comments before `position` in order. A scope's comments end with it, so an inner one that closed before
    // `position` doesn't count.
    private Dictionary<string, Directive> ActiveAt(SyntaxNode from, int position)
    {
        var active = new Dictionary<string, Directive>(StringComparer.Ordinal);
        if (regions.Count == 0)
        {
            return active;
        }

        var scopes = from.AncestorsAndSelf()
            .Where(n => IsScope(n) && (n is CompilationUnitSyntax || n.Span.Contains(position)))
            .Reverse();
        foreach (var scope in scopes)
        {
            if (!regions.TryGetValue(scope, out var list))
            {
                continue;
            }

            foreach (var d in list.Where(d => d.Trivia.SpanStart < position))
            {
                foreach (var category in d.Categories)
                {
                    if (d.Disable)
                    {
                        active[category] = d;
                    }
                    else
                    {
                        active.Remove(category);
                    }
                }
            }
        }
        return active;
    }

    private bool RestoresAnything(Directive restore) =>
        restore.Error is not null
        || ActiveAt(restore.Trivia.Token.Parent!, restore.Trivia.SpanStart).Keys.Any(restore.Categories.Contains);

    // ----- one comment -----

    private sealed partial class Directive
    {
        public required SyntaxTrivia Trivia
        {
            get; init;
        }

        public required bool Stryker
        {
            get; init;
        }

        public required bool Disable
        {
            get; init;
        }

        public bool Once
        {
            get; init;
        }

        public ImmutableHashSet<string> Categories
        {
            get; init;
        } = [];

        public string Reason
        {
            get; init;
        } = "";

        public string? Error
        {
            get; set;
        }

        /// <summary>False for a comment that couldn't be read at all; one that only names an operator it doesn't know
        /// still applies the names it does.</summary>
        public bool Applies
        {
            get; init;
        } = true;

        public bool Used
        {
            get; set;
        }

        public int Line => Trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        public string Text => Trivia.ToString().Trim();

        // `// <word> <rest>` or `/* <word> <rest> */`.
        [GeneratedRegex(@"^(?://|/\*)\s*(?<word>stryker|mutation)\b(?<rest>.*?)(?:\*/)?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
        private static partial Regex Comment();

        // Stryker.NET's own parser, CommentParser in 5.2.
        [GeneratedRegex(@"^\s*(?<verb>disable|restore)\s*(?<once>once|)\s*(?<what>[^:]*)\s*:?(?<why>.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
        private static partial Regex StrykerCommand();

        [GeneratedRegex(@"^\s+(?<verb>disable|restore)\b(?<what>[^:]*)(?::(?<why>.*))?$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
        private static partial Regex MutationCommand();

        /// <summary>The comment as a directive; null for a comment that isn't one, such as prose that happens to
        /// start with either word.</summary>
        public static Directive? Parse(SyntaxTrivia trivia)
        {
            var comment = Comment().Match(trivia.ToString());
            if (!comment.Success)
            {
                return null;
            }

            var rest = comment.Groups["rest"].Value;
            return comment.Groups["word"].Value.Equals("stryker", StringComparison.OrdinalIgnoreCase)
                ? ParseStryker(trivia, rest)
                : ParseMutation(trivia, rest);
        }

        // A comment that starts like a directive but doesn't parse, such as `disableonce`, is warned about; any other
        // is prose.
        private static Directive? Unreadable(SyntaxTrivia trivia, string rest, bool stryker) =>
            rest.TrimStart().StartsWith("disable", StringComparison.OrdinalIgnoreCase)
            || rest.TrimStart().StartsWith("restore", StringComparison.OrdinalIgnoreCase)
                ? new Directive
                {
                    Trivia = trivia,
                    Stryker = stryker,
                    Disable = false,
                    Error = "can't be read",
                    Applies = false,
                }
                : null;

        private static Directive? ParseStryker(SyntaxTrivia trivia, string rest)
        {
            var m = StrykerCommand().Match(rest);
            if (!m.Success)
            {
                return Unreadable(trivia, rest, stryker: true);
            }

            var what = m.Groups["what"].Value.Trim();
            var categories = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
            string? error = null;
            if (what.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                categories.UnionWith(MutationOperators.Categories);
                categories.UnionWith(MutationOperators.StrykerShared.SelectMany(
                    shared => shared.Value.Select(mutator => Part(shared.Key, mutator))));
            }
            else
            {
                foreach (var label in what.Split(',', StringSplitOptions.TrimEntries))
                {
                    if (MutationOperators.Stryker.TryGetValue(label, out var mapped))
                    {
                        categories.UnionWith(StrykerKinds(label, mapped));
                    }
                    else
                    {
                        error = label.Length == 0
                            ? "names no mutator: write `all` or Stryker's mutator names"
                            : $"names `{label}`, which isn't one of Stryker's mutators";
                    }
                }
            }

            var why = m.Groups["why"].Value.Trim();
            return new Directive
            {
                Trivia = trivia,
                Stryker = true,
                Disable = m.Groups["verb"].Value.Equals("disable", StringComparison.OrdinalIgnoreCase),
                Once = m.Groups["once"].Length > 0,
                Categories = categories.ToImmutable(),
                Reason = why.Length > 0 ? why : "Ignored via code comment.",
                Error = error,
            };
        }

        private static Directive? ParseMutation(SyntaxTrivia trivia, string rest)
        {
            var m = MutationCommand().Match(rest);
            if (!m.Success)
            {
                return Unreadable(trivia, rest, stryker: false);
            }

            var words = m.Groups["what"].Value.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var once = words.Length > 0 && words[0].Equals("once", StringComparison.OrdinalIgnoreCase);
            var names = once ? words[1..] : words;
            var categories = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
            string? error = null;
            if (names.Length == 0 || (names.Length == 1 && names[0].Equals("all", StringComparison.OrdinalIgnoreCase)))
            {
                categories.UnionWith(MutationOperators.Categories);
            }
            else
            {
                foreach (var name in names)
                {
                    if (MutationOperators.Category(name) is { } category)
                    {
                        categories.Add(category);
                    }
                    else
                    {
                        error = $"names `{name}`, which isn't one of mutato's operators";
                    }
                }
            }

            var why = m.Groups["why"].Value.Trim();
            return new Directive
            {
                Trivia = trivia,
                Stryker = false,
                Disable = m.Groups["verb"].Value.Equals("disable", StringComparison.OrdinalIgnoreCase),
                Once = once,
                Categories = categories.ToImmutable(),
                Reason = why.Length > 0 ? why : "no reason given",
                Error = error,
            };
        }
    }
}

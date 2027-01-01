using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Mutato;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

/// <summary>
/// Type-aware schemata rewriter. Each mutation point becomes a runtime selection on
/// MutantContext.ActiveId — expressions via a ternary chain `(IsActive(id) ? mutant : orig)`,
/// statements via `if (IsActive(id)) … else …`. Because it runs against a semantic model it only
/// emits mutations valid for the operand types (the class of bug the IL weave hit: cgt.un /
/// ref !=), and it skips constant contexts, expression trees, and declaration-duplicating
/// operands. A type filter restricts mutation to matching declaring types.
/// </summary>
sealed partial class SchemataRewriter : CSharpSyntaxRewriter
{
    private readonly SemanticModel _model;
    private readonly string _file;
    private readonly Func<int> _nextId;
    private readonly List<CatalogMutant> _catalog;
    private readonly Func<string, bool> _typeMatches;
    private readonly bool _numericLiterals;
    private readonly bool _dataDetail;
    private readonly IReadOnlySet<GatedOperator> _gated;
    private readonly StaticInitReach _staticInit;
    private readonly IReadOnlyList<SiblingTable> _siblingTables;
    private readonly IgnoredMethods _ignoredMethods;
    private readonly IReadOnlySet<string> _excludeOperators;
    private readonly DisableComments _comments;
    private readonly DiagnosticOnly _diagnosticOnly;

    // Set while recursing the ELEMENTS of a detected static data table (only in
    // --data-detail mode). Read by Record so those per-element mutants are tagged
    // Data == true and land in the "data coverage" bucket instead of the score.
    private bool _inDataTable;

    // A static literal collection of at least this many elements is treated as DATA:
    // its per-element string/numeric mutants are collapsed into ONE "table gutted"
    // higher-order mutant. Below the threshold, tables mutate element-by-element:
    // the dilution/cost only bites on large tables.
    private const int DataTableMinElements = 8;

    public SchemataRewriter(SemanticModel model, string file, Func<int> nextId, List<CatalogMutant> catalog,
        RewriteOptions options, StaticInitReach staticInit, IgnoredMethods ignoredMethods,
        DisableComments? comments = null)
    {
        _model = model;
        _file = file;
        _nextId = nextId;
        _catalog = catalog;
        _typeMatches = options.TypeMatches;
        _numericLiterals = options.NumericLiterals;
        _dataDetail = options.DataDetail;
        _gated = options.Gated;
        _staticInit = staticInit;
        _siblingTables = SiblingSwap.TablesFor(
            _gated.Contains(GatedOperator.MathMethods), _gated.Contains(GatedOperator.DateTimeUnits));
        _ignoredMethods = ignoredMethods;
        _awaitGuard = options.AwaitGuard;
        _excludeOperators = options.ExcludeOperators ?? new HashSet<string>();
        _comments = comments ?? DisableComments.None;
        _diagnosticOnly = new DiagnosticOnly(model, ignoredMethods);
    }

    // A declaration marked [ExcludeFromCodeCoverage] is returned untouched: no mutant inside
    // it, nested types, initializers, accessors and local functions included. The author has
    // declared it out of the suite's scope, coverage tools leave it out, and Stryker.NET skips
    // it by default, so a migrated repo would otherwise gain survivors it had triaged away
    // (FlatSharp's generator emits it on constructors that only set defaults).
    //
    // So is a call the user listed in `ignore-methods` (IgnoredMethods.cs), and a statement
    // that only makes one: the project has declared it out of scope, as the registry's
    // invariants are by default. So is code that only feeds a diagnostic (DiagnosticOnly.cs),
    // and a member whose compiled IL InlineIL.Fody rewrites (InlineIl.cs).
    // Each is recorded in Excluded, so a run left with few mutants or none can say why.
    public override SyntaxNode? Visit(SyntaxNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (ExcludedFromCoverage(node) is { } excluded)
        {
            ExcludeDeclaration(node, excluded);
            return node;
        }

        if (UsesInlineIl(node))
        {
            ExcludeInlineIl(node);
            return node;
        }

        if (_ignoredMethods.Matches(node, _model))
        {
            ExcludeCall(Exclusions.IgnoreMethods, node);
            return node;
        }

        _diagnosticOnly.Enter(node);
        if (_diagnosticOnly.Taken(node) is var (kind, position))
        {
            if (_typeMatches(Describe(node).Type))
            {
                Excluded.Add(new ExcludedSite(Exclusions.DiagnosticOnly, kind, $"{_file}:{position}"));
            }

            return node;
        }

        return base.Visit(node);
    }

    /// <summary>What this file's rewrite left out on purpose: declarations marked
    /// <c>[ExcludeFromCodeCoverage]</c>, members that call InlineIL, calls <c>ignore-methods</c> matched, and invariant
    /// calls, each once.</summary>
    public List<ExcludedSite> Excluded
    {
        get;
    } = [];

    // A type counts when the type filter reaches it or any type nested in it in this file, since the
    // attribute takes those out with it; another part's nested types count when its own file is
    // rewritten, so a part outside --files counts none. A field-like event declares one member per declarator. A local
    // function's name is only unique within its method, so it is keyed by place; a member by
    // name, so a partial member's parts count once.
    private void ExcludeDeclaration(SyntaxNode node, ISymbol excluded)
    {
        if (excluded is INamedTypeSymbol type)
        {
            if (FilterReaches(type, node.SyntaxTree))
            {
                Excluded.Add(new ExcludedSite(Exclusions.ExcludeFromCodeCoverage, Exclusions.Type,
                    type.ToDisplayString()));
            }

            return;
        }

        if (!_typeMatches(excluded.ContainingType?.ToDisplayString() ?? "?"))
        {
            return;
        }

        IEnumerable<ISymbol> members = node is EventFieldDeclarationSyntax ef
            ? ef.Declaration.Variables.Select(v => _model.GetDeclaredSymbol(v)).OfType<ISymbol>()
            : [excluded];
        foreach (var member in members)
        {
            var key = member is IMethodSymbol { MethodKind: MethodKind.LocalFunction }
                ? $"{_file}:{node.SpanStart}"
                : member.ToDisplayString();
            Excluded.Add(new ExcludedSite(Exclusions.ExcludeFromCodeCoverage, Exclusions.Member, key));
        }
    }

    private bool FilterReaches(INamedTypeSymbol type, SyntaxTree tree) =>
        _typeMatches(type.ToDisplayString())
        || type.GetTypeMembers().Any(nested =>
            nested.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == tree) && FilterReaches(nested, tree));

    private void ExcludeCall(string reason, SyntaxNode node)
    {
        if (_typeMatches(Describe(node).Type))
        {
            Excluded.Add(new ExcludedSite(reason, Exclusions.Call, $"{_file}:{node.SpanStart}"));
        }
    }

    // csc lexes a hole up to its first top-level `:` and reads the rest as a format string, so
    // a hole rewritten to `{global::Mutato.MutantContext.GuardSync(t).Result}` is the name
    // `global` with format `:Mutato…` (CS0103). A rewritten hole is parenthesised, whatever put the
    // `::` or `?:` in it.
    public override SyntaxNode? VisitInterpolation(InterpolationSyntax node)
    {
        var rw = (InterpolationSyntax)base.VisitInterpolation(node)!;
        return ReferenceEquals(rw, node) || rw.Expression is ParenthesizedExpressionSyntax
            ? rw
            : rw.WithExpression(ParenthesizedExpression(rw.Expression.WithoutTrivia()).WithTriviaFrom(rw.Expression));
    }

    // Read off the declared symbol, not the syntax: the attribute on one part of a partial
    // type covers every part, and a user attribute that only shares the name is not the BCL's.
    // Returns the symbol that carries the attribute (the getter, when only it does), or null when
    // the node isn't excluded.
    private ISymbol? ExcludedFromCoverage(SyntaxNode node)
    {
        if (node is not (BaseTypeDeclarationSyntax or BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax
            or EventFieldDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax))
        {
            return null;
        }

        // Only a partial type or member (or a partial property's accessor) can carry the
        // attribute on another part's declaration.
        if (node is not BaseTypeDeclarationSyntax && !IsPartialMember(node) && !HasAttributeLists(node))
        {
            return null;
        }

        // A field-like event declares its symbols on the declarators, and the attribute list
        // covers every one of them, so the first stands for the declaration.
        var declared = node is EventFieldDeclarationSyntax ef ? ef.Declaration.Variables[0] : node;
        if (_model.GetDeclaredSymbol(declared) is not { } symbol)
        {
            return null;
        }

        if (HasCodeAnalysisAttribute(symbol, "ExcludeFromCodeCoverageAttribute"))
        {
            return symbol;
        }

        // an expression body is the getter, which a partial property's defining part
        // can attribute on its own (`{ [ExcludeFromCodeCoverage] get; }`)
        return node is PropertyDeclarationSyntax { ExpressionBody: not null }
                or IndexerDeclarationSyntax { ExpressionBody: not null }
            && symbol is IPropertySymbol { GetMethod: { } getter }
            && HasCodeAnalysisAttribute(getter, "ExcludeFromCodeCoverageAttribute")
            ? getter
            : null;
    }

    private static bool IsPartialMember(SyntaxNode node) => node switch
    {
        MemberDeclarationSyntax m => m.Modifiers.Any(SyntaxKind.PartialKeyword),
        AccessorDeclarationSyntax { Parent.Parent: MemberDeclarationSyntax p } => p.Modifiers.Any(
            SyntaxKind.PartialKeyword),
        _ => false,
    };

    private static bool HasAttributeLists(SyntaxNode node) => node switch
    {
        MemberDeclarationSyntax m => m.AttributeLists.Count > 0,
        AccessorDeclarationSyntax a => a.AttributeLists.Count > 0,
        LocalFunctionStatementSyntax f => f.AttributeLists.Count > 0,
        _ => false,
    };

    // ======================================================================
    //  Schemata builders
    // ======================================================================

    // Expression ternary chain with a distinct coverage id per mutant:
    //   (IsActive(a) ? m1 : IsActive(b) ? m2 : original)
    private ExpressionSyntax Schemata(SyntaxNode loc, ExpressionSyntax original, string category,
        List<(ExpressionSyntax mut, string sym, string repl)> mutants)
        => Schemata(loc, original, mutants.Select(m => (category, m.mut, m.sym, m.repl)).ToList());

    // The same chain with a category per mutant: Logical's & -> | and Bitwise's & -> ^ share one site.
    private ExpressionSyntax Schemata(SyntaxNode loc, ExpressionSyntax original,
        List<(string category, ExpressionSyntax mut, string sym, string repl)> mutants)
    {
        // A schema repeats the site once per arm. A directive inside the site (`a || b #if NET
        // || c #endif`, an operand split across #if/#else) would repeat with it and unbalance
        // the file (CS1027), and the backstop could only revert the whole file. Leave such a site alone; the operands
        // inside it are separate sites and keep their own mutants.
        if (HasInnerDirective(original))
        {
            return original;
        }

        var (type, method) = Describe(loc);
        var woven = new List<(int id, ExpressionSyntax mut)>();
        foreach (var m in mutants)
        {
            if (Admit(loc, type, method, m.category, m.sym, m.repl) is { } id)
            {
                woven.Add((id, m.mut));
            }
        }

        if (woven.Count == 0)
        {
            return original;
        }

        ExpressionSyntax chain = ParenNoTrivia(original);
        for (int i = woven.Count - 1; i >= 0; i--)
        {
            chain = ConditionalExpression(IsActive(woven[i].id), ParenNoTrivia(Deschema(woven[i].mut)), chain)
                .WithAdditionalAnnotations(SchemaArm);
        }

        return ParenthesizedExpression(chain).WithTriviaFrom((SyntaxNode)original);
    }

    // A directive in the trivia of any token of the node but its first token's leading trivia,
    // which the schema keeps once (WithTriviaFrom).
    private static bool HasInnerDirective(SyntaxNode n)
    {
        if (!n.ContainsDirectives)
        {
            return false;
        }

        var first = n.GetFirstToken(includeZeroWidth: true);
        foreach (var t in n.DescendantTokens())
        {
            if ((t != first && t.LeadingTrivia.Any(x => x.IsDirective)) || t.TrailingTrivia.Any(x => x.IsDirective))
            {
                return true;
            }
        }

        return false;
    }

    // Marks the ternary a schema builds, so a mutant arm can drop the schemata nested in it.
    internal static readonly SyntaxAnnotation SchemaArm = new("mutato-schema");

    // A mutant's arm runs only while that mutant is active, and only one mutant is active at a
    // time, so every schema nested in the arm would take its original branch there: keep only
    // that branch. Without this, each arm copies its operands WITH their schemata, and a chain
    // of n mutated operators doubles n times, enough IL for a fresh worker's JIT alone to blow
    // its test budget. Rewrites that
    // are not schemata (the guards) stay. No id changes: ids are
    // assigned before the arm is built, and the arm loses only other mutants' copies.
    // Deferred code is the exception: a lambda or query clause built in the arm can be kept
    // and run after its mutant's activation, under another mutant, so its schemata stay live.
    private static ExpressionSyntax Deschema(ExpressionSyntax e) =>
        StripNestedSchemata && e.ContainsAnnotations ? (ExpressionSyntax)SchemaStripper.Instance.Visit(e)! : e;

    // Off only in NestedSchemataTests, which weaves both ways and compares every mutant.
    internal static bool StripNestedSchemata = true;

    private sealed class SchemaStripper : CSharpSyntaxRewriter
    {
        public static readonly SchemaStripper Instance = new();

        public override SyntaxNode? VisitConditionalExpression(ConditionalExpressionSyntax node) =>
            node.HasAnnotation(SchemaArm) ? Visit(node.WhenFalse) : base.VisitConditionalExpression(node);

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) =>
            node;

        public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;

        // Every clause after the first `from` compiles to a lambda.
        public override SyntaxNode? VisitQueryBody(QueryBodySyntax node) => node;
    }

    // { if (IsActive(id)) { mutated } else { original } }
    // The outer BLOCK is load-bearing: the schema replaces a bare statement, and when
    // that statement is the then-branch of a brace-less if/else, an unbraced `if`
    // replacement re-binds the original `else` to ITSELF (dangling else) — silently
    // changing INACTIVE behaviour (Brighter's SubscriberRegistry lost its else-branch
    // and dropped every second handler registration).
    private StatementSyntax StmtSwitch(ExpressionStatementSyntax loc, ExpressionStatementSyntax original,
        ExpressionStatementSyntax mutated, string category, string symbol, string replacement)
    {
        var (type, method) = Describe(loc);
        if (Admit(loc, type, method, category, symbol, replacement) is not { } id)
        {
            return original;
        }

        return Block(IfStatement(IsActive(id), Block(mutated.WithoutTrivia()))
            .WithElse(ElseClause(Block(original.WithoutTrivia())))).WithTriviaFrom(loc);
    }

    // { if (IsActive(a)) { m1 } else { if (IsActive(b)) { m2 } else { original } } } — several
    // mutants of one statement (x ^= y -> x &= y, x |= y). Nested blocks, not `else if`:
    // csc lexes the text, and a token-built `else if` prints as `elseif`.
    private StatementSyntax StmtSwitch(ExpressionStatementSyntax loc, ExpressionStatementSyntax original,
        string category, List<(ExpressionStatementSyntax mutated, string symbol, string replacement)> mutants)
    {
        var (type, method) = Describe(loc);
        var woven = new List<(int id, ExpressionStatementSyntax mutated)>();
        foreach (var m in mutants)
        {
            if (Admit(loc, type, method, category, m.symbol, m.replacement) is { } id)
            {
                woven.Add((id, m.mutated));
            }
        }

        if (woven.Count == 0)
        {
            return original;
        }

        StatementSyntax chain = Block(original.WithoutTrivia());
        for (int i = woven.Count - 1; i >= 0; i--)
        {
            chain = Block(IfStatement(IsActive(woven[i].id), Block(woven[i].mutated.WithoutTrivia()))
                .WithElse(ElseClause(chain)));
        }

        return chain.WithTriviaFrom(loc);
    }

    // { if (!IsActive(id)) { statement } } — statement runs UNLESS this mutant is active
    // (outer block for the same dangling-else reason as StmtSwitch). Typed on
    // StatementSyntax, not ExpressionStatementSyntax: BlockRemoval removes a void CALL and
    // guard removal removes a whole `if`, and the schema is the same either way.
    private StatementSyntax StmtGuard(StatementSyntax loc, StatementSyntax original,
        string category, string symbol)
    {
        var (type, method) = Describe(loc);
        if (Admit(loc, type, method, category, symbol, "") is not { } id) // "" = statement removed
        {
            return original;
        }

        var cond = PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, IsActive(id));
        return Block(IfStatement(cond, Block(original.WithoutTrivia()))).WithTriviaFrom(loc);
    }

    // A mutant the run gets: its id, once it is recorded, or null for one to leave unwoven. An operator
    // `exclude-operators` names makes no mutant at all; one a disable comment covers is recorded with the comment's
    // reason and an id that no arm tests, so the report can list it and nothing runs it.
    private int? Admit(SyntaxNode loc, string type, string method, string category, string symbol, string replacement)
    {
        // Asked first, so a comment that names an excluded operator still counts as used and isn't warned about.
        var disabled = _comments.Reason(loc, category, symbol);
        if (_excludeOperators.Contains(category))
        {
            Excluded.Add(new ExcludedSite(Exclusions.ExcludeOperators, Exclusions.Mutant,
                $"{_file}:{loc.SpanStart}:{loc.Span.Length}:{category}:{symbol}:{replacement}"));
            return null;
        }

        var id = _nextId();
        Record(id, loc, type, method, category, symbol, replacement, disabled);
        if (disabled is null)
        {
            return id;
        }

        Excluded.Add(new ExcludedSite(Exclusions.DisableComment, Exclusions.Mutant, $"{_file}:{id}"));
        return null;
    }

    private void Record(
        int id,
        SyntaxNode loc,
        string type,
        string method,
        string category,
        string symbol,
        string replacement,
        string? disabled = null)
    {
        var span = loc.GetLocation().GetLineSpan();
        var lineText = loc.SyntaxTree.GetText().Lines[span.StartLinePosition.Line].ToString();
        _catalog.Add(new CatalogMutant(id, type, method, category, symbol, replacement, _file,
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1, lineText, _inDataTable,
            _staticInit.Covers(loc, _model), MemberHash(loc), Idiom(loc, category, replacement),
            LazyStaticInit.Covers(loc, _model, _staticInit), disabled,
            Declarations.OwnerId(_model.GetEnclosingSymbol(loc.SpanStart))));
    }

    // The report groups a fluent overload's Return survivors: `return this;`, or an extension method handing
    // back its receiver. Each `→ null` survives where no test chains a call after that overload, so a fluent API
    // yields one near-identical survivor per overload. The value matches Mutato.MutantIdioms.
    // Only the `→ null` replacement: a receiver of a value type or string (`this int n` returning `n`) gets `0` or `""`,
    // an ordinary mutant the report shouldn't fold under "fluent return → null".
    private string? Idiom(SyntaxNode loc, string category, string replacement)
    {
        if (category != "Return" || replacement != "null" || loc is not ExpressionSyntax e)
        {
            return RepeatedCallIdiom(loc);
        }

        var bare = Unparenthesize(e);
        return bare is ThisExpressionSyntax
            || bare is IdentifierNameSyntax && _model.GetSymbolInfo(bare).Symbol is IParameterSymbol
            {
                Ordinal: 0, ContainingSymbol: IMethodSymbol { IsExtensionMethod: true }
            }
            ? "fluent-return"
            : null;
    }

    private readonly Dictionary<SyntaxNode, string> _memberHashes = new();

    /// <summary>
    /// A hash of the code of the member <paramref name="loc"/> sits in: its tokens, so an edit to a comment or to
    /// whitespace leaves it alone and any other edit to the member changes it. The run history reuses a verdict
    /// only while it is unchanged: a change elsewhere in the mutant's own method can decide whether a test notices
    /// it, though the mutant's own lines are untouched. A member is a method,
    /// constructor, property, field, event or operator, with the lambdas and local functions inside it; a mutant
    /// outside any member (a primary constructor's base arguments) takes its type, and top-level statements take
    /// the whole file, since they are one method.
    /// </summary>
    private string MemberHash(SyntaxNode loc)
    {
        var root = loc.SyntaxTree.GetRoot();
        SyntaxNode member = root.FindToken(loc.SpanStart).Parent?.AncestorsAndSelf()
            .FirstOrDefault(n => n is MemberDeclarationSyntax and not BaseNamespaceDeclarationSyntax) ?? root;
        if (member is GlobalStatementSyntax)
        {
            member = root;
        }

        if (!_memberHashes.TryGetValue(member, out var hash))
        {
            var tokens = string.Join("\u0001", member.DescendantTokens().Select(t => t.Text));
            hash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(tokens)), 0, 8);
            _memberHashes[member] = hash;
        }
        return hash;
    }

    // The call every schema selects on. LoopWrapper.IsActiveCall and the backstop recognise exactly this name.
    internal const string IsActiveName = "global::Mutato.MutantContext.IsActive";

    // Marks the numeric literal token inside every emitted IsActive(id) call so parallel
    // per-file rewrites can shift local IDs to deterministic global IDs without re-walking strings.
    internal static readonly SyntaxAnnotation MutantIdToken = new("mutato-id");

    private static readonly ExpressionSyntax IsActiveExpr = ParseExpression(IsActiveName);

    private static ExpressionSyntax IsActive(int id) =>
        InvocationExpression(IsActiveExpr,
            ArgumentList(SingletonSeparatedList(Argument(LiteralExpression(
                SyntaxKind.NumericLiteralExpression,
                Literal(id).WithAdditionalAnnotations(MutantIdToken))))));

    internal static SyntaxNode OffsetMutantIds(SyntaxNode root, int offset) =>
        offset == 0
            ? root
            : root.ReplaceTokens(
                root.GetAnnotatedTokens(MutantIdToken),
                (orig, _) => Literal((int)orig.Value! + offset).WithTriviaFrom(orig));

    private static ExpressionSyntax ParenNoTrivia(ExpressionSyntax e) => ParenthesizedExpression(e.WithoutTrivia());

    // ======================================================================
    //  Guards & helpers
    // ======================================================================

    // A node is mutable if its declaring type matches the filter and it is not in a
    // context where an IsActive() schema is invalid (constant context / expression tree).
    private bool ExprMutable(SyntaxNode node) =>
        _typeMatches(Describe(node).Type) && !InConstantContext(node) && !InExpressionTree(node);

    // `M(out x)` assigns x, and so does `M(&x)`: taking a local's address counts as definitely
    // assigning it.
    private static bool WritesThrough(SyntaxNode d) =>
        d is ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword }
        || d.IsKind(SyntaxKind.AddressOfExpression);

    // The site writes a local or parameter declared outside it that is not definitely
    // assigned on entry: `M(out x)` is what assigns x. Making that write conditional
    // (BlockRemoval) or skippable (an && / || swap) leaves the next read CS0165, or an out
    // parameter CS0177 at the method's exit. Either lands outside every schema, where the
    // backstop can only revert the file. AssignmentRemovable's rule, for writes it does
    // not see; anything region analysis cannot answer is refused. The site itself counts:
    // a forced condition can BE the write (`bool b; if (b = flag) …`).
    private bool FirstAssignsOuterVariable(SyntaxNode site)
    {
        if (!site.DescendantNodesAndSelf().Any(d => WritesThrough(d) || d is AssignmentExpressionSyntax))
        {
            return false;
        }

        var flow = site is ExpressionSyntax e
            ? _model.AnalyzeDataFlow(e)
            : _model.AnalyzeDataFlow((StatementSyntax)site);
        return flow is not { Succeeded: true }
            || flow.WrittenInside.Any(v => v is ILocalSymbol or IParameterSymbol
                && !flow.DefinitelyAssignedOnEntry.Contains(v)
                && !v.DeclaringSyntaxReferences.Any(r => site.Span.Contains(r.Span)));
    }

    // The site's VALUE decides whether a variable declared outside it is definitely assigned:
    // the site writes it, it isn't assigned on entry, and not every evaluation of the site
    // assigns it (Roslyn's AlwaysAssigned, per variable). `map?.TryGetValue(k, out value) ==
    // true` assigns `value` only when true, so a mutant that flips the site's value (== -> !=,
    // !x -> x, is -> is not) reaches the branch with the write skipped: an out parameter is
    // CS0177 at the method's exit, a local CS0165 at its next read, both outside every schema.
    // A write every evaluation makes keeps its mutants: `M(out v) == true`, and
    // `(flag ? A(out v) : B(out v)) == true`, whose arms both assign. With
    // <paramref name="nonNull"/>, the site is a comparison with a constant whose other operand
    // is that `?.` access: a variable its non-null branch always assigns doesn't count, since
    // the comparison is false on null whichever constant it has, so `== true` -> `== false`
    // still holds only when the call ran.
    private bool ValueDecidesAssignment(SyntaxNode site, ConditionalAccessExpressionSyntax? nonNull = null)
    {
        if (!site.DescendantNodes().Any(d => WritesThrough(d) || d is AssignmentExpressionSyntax))
        {
            return false;
        }

        var flow = site is ExpressionSyntax e
            ? _model.AnalyzeDataFlow(e)
            : _model.AnalyzeDataFlow((StatementSyntax)site);
        if (flow is not { Succeeded: true })
        {
            return true;
        }

        var undecided = flow.WrittenInside.Where(v => v is ILocalSymbol or IParameterSymbol
                && !flow.DefinitelyAssignedOnEntry.Contains(v)
                && !flow.AlwaysAssigned.Contains(v)
                && !v.DeclaringSyntaxReferences.Any(r => site.Span.Contains(r.Span)))
            .ToList();
        if (undecided.Count == 0 || nonNull is null)
        {
            return undecided.Count > 0;
        }

        var inner = _model.AnalyzeDataFlow(nonNull.WhenNotNull);
        return inner is not { Succeeded: true } || !undecided.All(inner.AlwaysAssigned.Contains);
    }

    private static bool DeclaresVariable(SyntaxNode n) =>
        n.DescendantNodesAndSelf().Any(d => d is SingleVariableDesignationSyntax or DeclarationExpressionSyntax);

    // True if the node is inside a lambda converted to an expression tree
    // (Expression<TDelegate>) — injecting an IsActive() call would corrupt query translation.
    private bool InExpressionTree(SyntaxNode node)
    {
        foreach (var a in node.Ancestors())
        {
            if (a is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)
            {
                var ct = _model.GetTypeInfo(a).ConvertedType;
                if (ct?.ToDisplayString().StartsWith("System.Linq.Expressions.Expression") == true)
                {
                    return true;
                }
            }

            // Query syntax over an IQueryable source compiles its clauses (where / select /
            // let / orderby / join conditions) to an expression tree with NO lambda syntax
            // node, so the lambda branch above never catches it. The LINQ
            // provider must TRANSLATE that tree, so an injected IsActive() schema is a runtime
            // NotSupportedException the compile backstop never sees — it poisons the very
            // baseline. Suppress mutation of any expression inside a query whose source binds
            // to System.Linq.IQueryable. (IEnumerable query syntax compiles to real delegates
            // and mutates correctly — it is deliberately left untouched.)
            if (a is QueryExpressionSyntax q && QueryHasQueryableSource(q))
            {
                return true;
            }
        }

        return false;
    }

    // A query's clauses are provider-translated when ANY of its sources — the main `from`
    // or an additional `from` (SelectMany) — binds to System.Linq.IQueryable.
    private bool QueryHasQueryableSource(QueryExpressionSyntax q)
    {
        if (SourceIsQueryable(q.FromClause.Expression))
        {
            return true;
        }

        foreach (var extra in q.Body.DescendantNodes().OfType<FromClauseSyntax>())
        {
            if (SourceIsQueryable(extra.Expression))
            {
                return true;
            }
        }

        return false;
    }

    private bool SourceIsQueryable(ExpressionSyntax source) =>
        _model.GetTypeInfo(source).Type is { } t && (IsIQueryable(t) || t.AllInterfaces.Any(IsIQueryable));

    // Matches both the non-generic System.Linq.IQueryable and the generic IQueryable<T>
    // (both carry Name "IQueryable" in namespace System.Linq).
    private static bool IsIQueryable(ITypeSymbol t) =>
        t is INamedTypeSymbol
        {
            Name: "IQueryable",
            ContainingNamespace: { Name: "Linq", ContainingNamespace.Name: "System" }
        };

    private static bool InConstantContext(SyntaxNode node)
    {
        foreach (var a in node.Ancestors())
        {
            switch (a)
            {
                case AttributeSyntax:
                case AttributeArgumentSyntax:
                case EnumMemberDeclarationSyntax:
                case CaseSwitchLabelSyntax:
                case ConstantPatternSyntax:
                case RelationalPatternSyntax:
                // `{x,-(width * 2 + 1)}`: an interpolation's alignment is a constant (CS0150).
                case InterpolationAlignmentClauseSyntax:
                // `new int[3] { 1, 2, 3 }`: a size beside an initializer is a constant (CS0150).
                case ArrayRankSpecifierSyntax
                {
                    Parent.Parent: ArrayCreationExpressionSyntax { Initializer: not null }
                        or StackAllocArrayCreationExpressionSyntax { Initializer: not null }
                }:
                    return true;
                // `goto case <const>;` requires a compile-time constant target — an IsActive()
                // schema in that slot is CS0150 "constant value expected". The `case` label
                // above is CaseSwitchLabelSyntax; the goto-case form is a GotoStatementSyntax
                // the ancestor-walk otherwise never matches.
                case GotoStatementSyntax g when g.IsKind(SyntaxKind.GotoCaseStatement):
                    return true;
                case ParameterSyntax p when p.Default is not null:
                    return true;
                case FieldDeclarationSyntax f when f.Modifiers.Any(SyntaxKind.ConstKeyword)
                    || f.Modifiers.Any(SyntaxKind.FixedKeyword):
                    return true;
                case LocalDeclarationStatementSyntax l when l.IsConst:
                    return true;
                case BlockSyntax:
                case ExpressionStatementSyntax:
                case ArrowExpressionClauseSyntax:
                case AccessorDeclarationSyntax:
                    return false;
            }
        }
        return false;
    }

    private static bool IsNumeric(ITypeSymbol? t) => t?.SpecialType is
        SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_UInt32 or
        SpecialType.System_UInt64 or SpecialType.System_Int16 or SpecialType.System_UInt16 or
        SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Double or
        SpecialType.System_Single or SpecialType.System_Decimal;

    private (string Type, string Method) Describe(SyntaxNode node)
    {
        var sym = _model.GetEnclosingSymbol(node.SpanStart);
        var nested = false;
        while (sym is IMethodSymbol lm && lm.MethodKind is MethodKind.LambdaMethod
               or MethodKind.LocalFunction or MethodKind.AnonymousFunction)
        {
            sym = sym.ContainingSymbol;
            nested = true;
        }

        string method = sym switch
        {
            IMethodSymbol m => m.MethodKind switch
            {
                MethodKind.StaticConstructor => ".cctor",
                MethodKind.Constructor => ".ctor",
                _ => m.Name
            },
            IFieldSymbol f => f.IsStatic ? ".cctor" : ".ctor",
            IPropertySymbol p => p.IsStatic ? ".cctor" : ".ctor",
            _ => "?"
        };
        // ".cctor" routes a mutant cold, so it is only for code that runs during type initialization.
        // A lambda or local function a static initializer only builds runs at call time, every time
        // (`IntegerInt64 { get; } = input => …`): it keeps the member's own name
        // and is scored warm. StaticInitReach decides both, so the two cannot drift. Instance
        // initializers need no such split: ".ctor" is only a name, and routes nothing.
        if (nested && method == ".cctor" && !StaticInitReach.RunsDuringTypeInit(node, _model))
        {
            // An auto-property's initializer belongs to its backing field: name the property.
            method = sym switch
            {
                IFieldSymbol { AssociatedSymbol: { } prop } => prop.Name,
                IFieldSymbol or IPropertySymbol => sym.Name,
                _ => "<.cctor>",
            };
        }
        return (sym?.ContainingType?.ToDisplayString() ?? "?", method);
    }
    // A body whose expression is a statement, not a value: void, or async with no result.
    private static bool ReturnsNoValue(IMethodSymbol m) =>
        m.ReturnsVoid || m.IsAsync && m.ReturnType is not INamedTypeSymbol { Arity: 1 };

    private static ExpressionSyntax Grouped(ExpressionSyntax e) =>
        e is BinaryExpressionSyntax or PrefixUnaryExpressionSyntax ? ParenNoTrivia(e) : e;

    // A constant expression from `node` up to the outermost one reaches its slot through a
    // conversion only a constant has: `short s = -1;`, `byte b = 1 << 3;`, `M(1 << 3)` for an
    // M(byte), and less visibly `byte? b = 128 >> 1;`, `E e = 1 >> 1;` (a zero) and the inner
    // `(1 << 3)` of `uint v = 256u + (1 << 3);`, or the `5` of `b += 5;`. An IsActive() ternary
    // at `node` makes every one of them a plain value, which no longer converts (CS0266). So each
    // level's conversion is classified by its types alone, and one that is implicit only for a
    // constant refuses.
    private bool ConvertsOnlyAsConstant(ExpressionSyntax node)
    {
        for (var e = node; _model.GetConstantValue(e).HasValue; e = (ExpressionSyntax)e.Parent!)
        {
            var info = _model.GetTypeInfo(e);
            if (_model.GetConversion(e).IsConstantExpression
                || info is { Type: { } from, ConvertedType: { } to }
                && !SymbolEqualityComparer.IncludeNullability.Equals(from, to)
                && !_model.Compilation.ClassifyConversion(from, to).IsImplicit
                || e.Parent is AssignmentExpressionSyntax asn && asn.Right == e && NarrowsAsConstant(asn))
            {
                return true;
            }

            if (e.Parent is not ExpressionSyntax)
            {
                break;
            }
        }

        return false;
    }

    // `b += 5` on a byte computes an int and converts it back, which csc allows only when the right operand converts to
    // a byte by itself. A shift's count need not.
    private bool NarrowsAsConstant(AssignmentExpressionSyntax asn) =>
        asn.Kind() is not (SyntaxKind.LeftShiftAssignmentExpression or SyntaxKind.RightShiftAssignmentExpression
            or SyntaxKind.UnsignedRightShiftAssignmentExpression)
        && _model.GetSymbolInfo(asn).Symbol is IMethodSymbol { MethodKind: MethodKind.BuiltinOperator } op
        && _model.GetTypeInfo(asn.Left).Type is { } target
        && !_model.Compilation.ClassifyConversion(op.ReturnType, target).IsImplicit
        && _model.GetTypeInfo(asn.Right).Type is { } operand
        && !_model.Compilation.ClassifyConversion(operand, target).IsImplicit;

    private static bool IsIntegral(ITypeSymbol? t) => t?.SpecialType is
        SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or
        SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
        SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Char or
        SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    // The symbol carries System.Diagnostics.CodeAnalysis.<name>: the BCL's, not a user type
    // that shares the name.
    private static bool HasCodeAnalysisAttribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().Any(a => a.AttributeClass is
            {
                ContainingNamespace:
                {
                    Name: "CodeAnalysis",
                    ContainingNamespace:
                    {
                        Name: "Diagnostics",
                        ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
                    }
                },
            } attribute && attribute.Name == name);

    private static ExpressionSyntax Unparenthesize(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p)
        {
            e = p.Expression;
        }

        return e;
    }
}

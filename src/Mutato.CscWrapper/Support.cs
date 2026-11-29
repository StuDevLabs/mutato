using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

// Rich catalog record — carries everything the mutato CLI's Mutant POCO needs
// (declaring type, method incl. ".cctor" routing, operator category, source span).
// Replacement is the EXACT source text that replaces the node span ("" = removed) —
// derived from the ORIGINAL operands, so nested schemata never leak into diffs.
record Mutant(
    int Id, string DeclaringType, string MethodName, string Category, string Symbol, string Replacement,
    string File, int StartLine, int StartColumn, int EndLine, int EndColumn, string LineText,
    // True for the per-element mutants of a large static data table (emitted only under
    // --data-detail): they are RUN but scored as "data coverage", not test adequacy —
    // see docs/DATA-TABLE-MUTANTS.md. The table's one collapse HOM has Data == false.
    bool Data = false,
    // True when the mutant sits in a function that only static initializers reach
    // (StaticInitReach): it runs once per process, like a .cctor body, so it is routed cold.
    bool StaticInit = false,
    // A hash of the code of the member the mutant sits in (see SchemataRewriter.MemberHash): the run history
    // reuses a verdict only while it is unchanged.
    string? Member = null,
    // A recurring shape the reports group survivors by (Mutato.MutantIdioms, #575): "fluent-return" for a Return
    // mutant of `return this` or of an extension method returning its receiver. Null otherwise.
    string? Idiom = null,
    // True when the mutant sits in a lazy initialization of a static field (LazyStaticInit, #569): only the first
    // evaluation decides anything, and a warm worker has made it before the mutant is active, so it is routed cold.
    bool LazyInit = false);

static class ResponseFile
{
    // Minimal csc response-file tokenizer. Returns each token's RAW text (quotes
    // intact) plus its unquoted value. We must preserve raw text verbatim: csc's
    // comma-list switches (/embed:"a,b" /analyzer:...) rely on the quotes staying
    // exactly where they were, so we only rewrite the tokens we actually change.
    public static List<(string Raw, string Value)> Tokenize(string text)
    {
        var toks = new List<(string, string)>();
        var raw = new System.Text.StringBuilder();
        var val = new System.Text.StringBuilder();
        bool inQuote = false, has = false;

        void Flush()
        {
            if (has)
            {
                toks.Add((raw.ToString(), val.ToString()));
                raw.Clear();
                val.Clear();
                has = false;
            }
        }

        foreach (var c in text)
        {
            if (c == '"')
            {
                raw.Append(c);
                inQuote = !inQuote;
                has = true;
            }
            else if (!inQuote && (c == ' ' || c == '\t' || c == '\r' || c == '\n'))
            {
                Flush();
            }
            else
            {
                raw.Append(c);
                val.Append(c);
                has = true;
            }
        }
        Flush();
        return toks;
    }
}

/// <summary>
/// Type-aware schemata rewriter. Each mutation point becomes a runtime selection on
/// MutantContext.ActiveId — expressions via a ternary chain `(Sel(id)==id ? mutant : orig)`,
/// statements via `if (Sel(id)…) … else …`. Because it runs against a semantic model it only
/// emits mutations valid for the operand types (the class of bug the IL weave hit: cgt.un /
/// ref !=), and it skips constant contexts, expression trees, and declaration-duplicating
/// operands. A type filter restricts mutation to matching declaring types.
/// </summary>
sealed partial class SchemataRewriter : CSharpSyntaxRewriter
{
    private readonly SemanticModel _model;
    private readonly string _file;
    private readonly Func<int> _nextId;
    private readonly List<Mutant> _catalog;
    private readonly Func<string, bool> _typeMatches;
    private readonly bool _numericLiterals;
    private readonly bool _dataDetail;
    private readonly bool _guardRemoval;
    private readonly bool _assignmentRemoval;
    private readonly bool _callRemoval;
    private readonly bool _forceConditionals;
    private readonly StaticInitReach _staticInit;
    private readonly bool _patternConstants;
    private readonly bool _linqUnwrap;
    private readonly IReadOnlyList<SiblingTable> _siblingTables;
    private readonly bool _numericUnary;
    private readonly bool _forIncrements;
    private readonly IgnoredMethods _ignoredMethods;

    // Set while recursing the ELEMENTS of a detected static data table (only in
    // --data-detail mode). Read by Record so those per-element mutants are tagged
    // Data == true and land in the "data coverage" bucket instead of the score.
    private bool _inDataTable;

    // A static literal collection of at least this many elements is treated as DATA:
    // its per-element string/numeric mutants are collapsed into ONE "table gutted"
    // higher-order mutant (A3). Below the threshold, tables mutate element-by-element
    // as before — the dilution/cost only bites on large tables.
    private const int DataTableMinElements = 8;

    public SchemataRewriter(SemanticModel model, string file, Func<int> nextId, List<Mutant> catalog,
        Func<string, bool> typeMatches, bool numericLiterals, bool dataDetail = false,
        bool guardRemoval = false, bool assignmentRemoval = false, bool callRemoval = false,
        bool forceConditionals = false, StaticInitReach? staticInit = null, bool patternConstants = false,
        bool linqUnwrap = false,
        bool mathMethods = false, bool dateTimeUnits = false,
        bool numericUnary = false, IgnoredMethods? ignoredMethods = null, bool forIncrements = false,
        bool awaitGuard = true)
    {
        _model = model;
        _file = file;
        _nextId = nextId;
        _catalog = catalog;
        _typeMatches = typeMatches;
        _numericLiterals = numericLiterals;
        _dataDetail = dataDetail;
        _guardRemoval = guardRemoval;
        _assignmentRemoval = assignmentRemoval;
        _callRemoval = callRemoval;
        _forceConditionals = forceConditionals;
        _staticInit = staticInit ?? StaticInitReach.None;
        _patternConstants = patternConstants;
        _linqUnwrap = linqUnwrap;
        _siblingTables = SiblingSwap.TablesFor(mathMethods, dateTimeUnits);
        _numericUnary = numericUnary;
        _forIncrements = forIncrements;
        _ignoredMethods = ignoredMethods ?? IgnoredMethods.None;
        _awaitGuard = awaitGuard;
    }

    // A declaration marked [ExcludeFromCodeCoverage] is returned untouched: no mutant inside
    // it, nested types, initializers, accessors and local functions included. The author has
    // declared it out of the suite's scope, coverage tools leave it out, and Stryker.NET skips
    // it by default, so a migrated repo would otherwise gain survivors it had triaged away
    // (FlatSharp's generator emits it on constructors that only set defaults).
    //
    // So is a call the user listed in `ignore-methods` (IgnoredMethods.cs), and a statement
    // that only makes one: the project has declared it out of scope, as the registry's
    // invariants are by default.
    public override SyntaxNode? Visit(SyntaxNode? node) =>
        node is not null && (ExcludedFromCoverage(node) || _ignoredMethods.Matches(node, _model))
            ? node
            : base.Visit(node);

    // Read off the declared symbol, not the syntax: the attribute on one part of a partial
    // type covers every part, and a user attribute that only shares the name is not the BCL's.
    private bool ExcludedFromCoverage(SyntaxNode node)
    {
        if (node is not (BaseTypeDeclarationSyntax or BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax
            or EventFieldDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax))
        {
            return false;
        }

        // Only a partial type or member (or a partial property's accessor) can carry the
        // attribute on another part's declaration.
        if (node is not BaseTypeDeclarationSyntax && !IsPartialMember(node) && !HasAttributeLists(node))
        {
            return false;
        }

        // A field-like event declares its symbols on the declarators, and the attribute list
        // covers every one of them, so the first stands for the declaration.
        var declared = node is EventFieldDeclarationSyntax ef ? ef.Declaration.Variables[0] : node;
        return _model.GetDeclaredSymbol(declared) is { } symbol
            && (HasCodeAnalysisAttribute(symbol, "ExcludeFromCodeCoverageAttribute")
                // an expression body is the getter, which a partial property's defining part
                // can attribute on its own (`{ [ExcludeFromCodeCoverage] get; }`)
                || (node is PropertyDeclarationSyntax { ExpressionBody: not null } or IndexerDeclarationSyntax
                {
                    ExpressionBody: not null
                }
                    && symbol is IPropertySymbol { GetMethod: { } getter }
                    && HasCodeAnalysisAttribute(getter, "ExcludeFromCodeCoverageAttribute")));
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
    //  Expression-level mutations (ternary schemata)
    // ======================================================================

    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        // A long || chain of constant ranges is a data table (#613, RangeTables.cs). A directive
        // inside it would leave the collapse unemitted (Schemata), so that chain mutates per term.
        if (AsRangeTable(node) is { } table && ExprMutable(node) && !HasInnerDirective(node))
        {
            return EmitRangeTable(node, table, () => (ExpressionSyntax)MutateBinary(node));
        }

        return MutateBinary(node);
    }

    private SyntaxNode MutateBinary(BinaryExpressionSyntax node)
    {
        var rewritten = (BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
        if (TypeTestFlip(node, rewritten) is { } typeTest)
        {
            return typeTest;
        }

        var (category, ops) = BinaryCandidates(node);
        var bitwiseOps = BitwiseCandidates(node);
        if (ops.Count == 0 && bitwiseOps.Count == 0)
        {
            return rewritten;
        }
        // The ternary duplicates operands; a declaration in one (`is T x`, `out var x`)
        // would be redeclared. And a Sel()-ternary is not valid in a constant context.
        if (!ExprMutable(node) || DeclaresVariable(node.Left) || DeclaresVariable(node.Right))
        {
            return rewritten;
        }

        // && <-> || changes which operand is sure to run, so a local the original assigns
        // through `out` is no longer definitely assigned where it is read next (CS0165).
        if (node.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression
            && FirstAssignsOuterVariable(node))
        {
            return rewritten;
        }

        // == <-> != flips the value an operand's conditional `out` write rides on. The other
        // swaps keep it: a relational on a lifted `x?.Count(out v)` is false on null either way,
        // and arithmetic carries no when-true state at all.
        if (node.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
            && ValueDecidesAssignment(node))
        {
            return rewritten;
        }

        // A constant that reaches its slot only because it is constant (`byte b = 127 + 1;`,
        // `byte b = 1 << 3;`) would stop converting once it is a Sel() ternary (CS0266).
        if (ConvertsOnlyAsConstant(node))
        {
            return rewritten;
        }

        // Two constant operands stay constant in the mutant, so csc folds it there as well,
        // and an overflow (`int.MaxValue - 1` -> `+`, CS0220) or a division by a constant
        // zero (`n * 0` -> `/`, CS0020) is a compile error rather than a mutant.
        ops.RemoveAll(op => FoldsToError(node, op));
        if (ops.Count == 0 && bitwiseOps.Count == 0)
        {
            return rewritten;
        }

        // Bitwise (#417): its rows join the same schema as the & <-> | swap, after it, so
        // the shipped rows keep their shape.
        // csc lexes the schema's text, so a bare binary operand of a Bitwise swap is
        // parenthesised: ^ -> & binds tighter than the ^ it replaces.
        var mutants = ops.Select(op => (category, op, rewritten.Left, rewritten.Right))
            .Concat(bitwiseOps.Select(op => ("Bitwise", op, Grouped(rewritten.Left), Grouped(rewritten.Right))))
            .Select(m => (
                m.Item1,
                (ExpressionSyntax)BinaryExpression(m.op, m.Item3, m.Item4),
                $"{node.OperatorToken.Text}  ->  {OpText(m.op)}",
                $"{node.Left} {OpText(m.op)} {node.Right}")).ToList();
        return Schemata(node, rewritten, mutants);
    }

    public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
    {
        var kind = node.Kind();

        // Boolean literal flip: true <-> false.
        if (kind is SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression)
        {
            // Skip the argument to ConfigureAwait(...): flipping continueOnCapturedContext has no
            // observable behavioural difference in a test host (no captured SynchronizationContext),
            // so it is an equivalent-mutant factory — on async-heavy code it dominates the survivor
            // list and depresses the score with noise no assertion can catch. (Real-world:
            // EnumerableAsyncProcessor, 53 of 96 survivors were ConfigureAwait(false)->true.)
            // Skip an infinite loop's condition too: reachability reads `while (true)` as a
            // constant, and a method whose only exits are returns inside the loop compiles only
            // because the loop's end is unreachable. A Sel() ternary is not constant, so the
            // method falls off its end (CS0161) on its NAME, where no mutant can be blamed and
            // the backstop reverts the whole file. (Real-world: Dekaf, a CAS-retry loop.)
            if (IsConfigureAwaitArgument(node) || IsLoopCondition(node) || !ExprMutable(node)
                || OperandOfValueDecidingSite(node))
            {
                return node;
            }

            var flip = kind == SyntaxKind.TrueLiteralExpression
                ? SyntaxKind.FalseLiteralExpression
                : SyntaxKind.TrueLiteralExpression;
            var flipText = kind == SyntaxKind.TrueLiteralExpression ? "false" : "true";
            return Schemata(node, node, "Boolean",
                new() { ((ExpressionSyntax)LiteralExpression(flip), $"{node} -> {flipText}", flipText) });
        }

        // String literal: "x" -> "" (or a marker if already empty).
        if (kind == SyntaxKind.StringLiteralExpression)
        {
            // Skip diagnostic message text, an argument to any call in the carve-out registry
            // (CarveOuts.cs: exception ctors, ILogger.Log*, Debug / Trace): no assertion checks
            // the wording, so blanking it is an equivalent-mutant factory that dominates the
            // survivor list on guard-heavy code — same failure mode as ConfigureAwait above.
            // (Real-world: Polly.Specs, 56 of 114 survivors were exception-message strings;
            // Polly.Core, all 14 String survivors were exception / Debug.Assert messages.)
            if (CarveOuts.IsCarvedArgument(node, _model) || !ExprMutable(node))
            {
                return node;
            }

            var s = node.Token.ValueText;
            var repl = s.Length == 0 ? "Mutato mutato mutato!" : "";
            return Schemata(node, node, "String", new()
            {
                ((ExpressionSyntax)LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(repl)),
                 $"\"{Trunc(s)}\" -> \"{Trunc(repl)}\"", $"\"{repl}\"")
            });
        }

        // Numeric literal: n -> n±1 (opt-in; noisy, many equivalents). A literal that reaches
        // its slot only as a constant (`byte b = 127;`) stops converting inside a Sel() ternary.
        if (_numericLiterals && kind == SyntaxKind.NumericLiteralExpression && node.Token.Value is int v)
        {
            if (!ExprMutable(node) || ConvertsOnlyAsConstant(node))
            {
                return node;
            }

            return Schemata(node, node, "Literal", new()
            {
                ((ExpressionSyntax)LiteralExpression(
                    SyntaxKind.NumericLiteralExpression,
                    Literal(v + 1)), $"{v} -> {v + 1}", $"{v + 1}"),
                ((ExpressionSyntax)LiteralExpression(
                    SyntaxKind.NumericLiteralExpression,
                    Literal(v - 1)), $"{v} -> {v - 1}", $"{v - 1}"),
            });
        }

        return base.VisitLiteralExpression(node);
    }

    // string.Empty -> the marker "" gets (#528): the field spelling of the same value, so
    // `return string.Empty;` scores as `return "";` does. Same carve-outs as a
    // literal. Being a static readonly field, not a constant, it never sits in a constant
    // context; what a literal never meets is a nameof, a ref / in slot (the ternary is not a
    // variable, CS8156), and an expression tree (ExprMutable).
    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        var rewritten = GuardResult(node, base.VisitMemberAccessExpression(node));
        if (!IsStringEmpty(node) || InNameof(node) || IsRefOperand(node)
            || CarveOuts.IsCarvedArgument(node, _model) || !ExprMutable(node))
        {
            return rewritten;
        }

        const string marker = "Mutato mutato mutato!";
        return Schemata(node, node, "String", new()
        {
            ((ExpressionSyntax)LiteralExpression(SyntaxKind.StringLiteralExpression, Literal(marker)),
             $"{node} -> \"{marker}\"", $"\"{marker}\""),
        });
    }

    // Bound to System.String.Empty, however it is spelled (`string.Empty`, `String.Empty`,
    // `System.String.Empty`, an alias): a user type's own `Empty` is not this value.
    private bool IsStringEmpty(MemberAccessExpressionSyntax node) =>
        node.IsKind(SyntaxKind.SimpleMemberAccessExpression)
        && node.Name.Identifier.ValueText == "Empty"
        && _model.GetSymbolInfo(node).Symbol is IFieldSymbol
        {
            Name: "Empty",
            ContainingType.SpecialType: SpecialType.System_String
        };

    private static bool InNameof(SyntaxNode node) =>
        node.Ancestors().Any(a => a is InvocationExpressionSyntax
        {
            Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }
        });

    // `ref string.Empty` and `M(in string.Empty)` need a variable; a ternary is a value.
    private static bool IsRefOperand(SyntaxNode node)
    {
        var n = node;
        while (n.Parent is ParenthesizedExpressionSyntax p)
        {
            n = p;
        }

        return n.Parent is RefExpressionSyntax
            || n.Parent is ArgumentSyntax a && !a.RefKindKeyword.IsKind(SyntaxKind.None);
    }

    // ======================================================================
    //  Static data tables (A3) — see docs/DATA-TABLE-MUTANTS.md
    // ======================================================================
    // A large `static readonly` collection of literals (stop-word list, lookup table,
    // denylist) is DATA, not logic: mutating each element to "" produces N noisy,
    // expensive (cold .cctor) mutants that mostly survive and measure test-corpus
    // coverage, not adequacy. We collapse the whole table into ONE higher-order mutant
    // that guts it to its first element ("does any test depend on this table holding
    // more than a token entry?"), and skip the per-element mutants. --data-detail
    // restores them as a separate, score-excluded "data coverage" bucket.

    public override SyntaxNode? VisitImplicitArrayCreationExpression(ImplicitArrayCreationExpressionSyntax node)
    {
        // `new[]` takes its element type from every entry, so the kept entry must have that type
        // itself: `new[] { 1, 2L, … }` is long[], `new[] { 1 }` int[]. No such entry, no collapse.
        if (IsDataTable(node, node.Initializer?.Expressions, out int n) && EntryOfArrayType(node) is { } kept)
        {
            return EmitDataTable(node, n,
                () => node.WithInitializer(node.Initializer!.WithExpressions(SingletonSeparatedList(kept))),
                () => (ExpressionSyntax)base.VisitImplicitArrayCreationExpression(node)!);
        }
        return base.VisitImplicitArrayCreationExpression(node);
    }

    // Target-typed entries (`new(1)`, `default`) report the array's type but give none alone.
    private ExpressionSyntax? EntryOfArrayType(ImplicitArrayCreationExpressionSyntax node) =>
        _model.GetTypeInfo(node).Type is IArrayTypeSymbol { ElementType: var element }
            ? node.Initializer.Expressions.FirstOrDefault(e =>
                e is not ImplicitObjectCreationExpressionSyntax && !e.IsKind(SyntaxKind.DefaultLiteralExpression)
                && SymbolEqualityComparer.Default.Equals(_model.GetTypeInfo(e).Type, element))
            : null;

    public override SyntaxNode? VisitArrayCreationExpression(ArrayCreationExpressionSyntax node)
    {
        // An explicit size (new string[119] { … }) would mismatch a trimmed initializer —
        // leave those to per-element mutation.
        bool sized = node.Type.RankSpecifiers.Any(r => r.Sizes.Any(s => s is not OmittedArraySizeExpressionSyntax));
        if (!sized && IsDataTable(node, node.Initializer?.Expressions, out int n))
        {
            return EmitDataTable(node, n,
                () => node.WithInitializer(
                    node.Initializer!.WithExpressions(SingletonSeparatedList(node.Initializer!.Expressions[0]))),
                () => (ExpressionSyntax)base.VisitArrayCreationExpression(node)!);
        }
        return base.VisitArrayCreationExpression(node);
    }

    public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
    {
        // The collection-initializer form (new HashSet<string> { … }) and the dictionary/indexer
        // form (new Dictionary<K,V> { [k] = v, … }) are data tables; the constructor-arg form
        // (new Set<string>(new[]{…})) recurses to the inner array. IsDataTable's per-entry
        // IsDataEntry check rejects object-property initializers (`new Foo { Bar = 1 }`).
        if (node.Initializer is { } init && IsTableInitializer(init)
            && IsDataTable(node, init.Expressions, out int n))
        {
            return EmitDataTable(node, n,
                () => node.WithInitializer(init.WithExpressions(SingletonSeparatedList(init.Expressions[0]))),
                () => (ExpressionSyntax)base.VisitObjectCreationExpression(node)!);
        }
        return base.VisitObjectCreationExpression(node);
    }

    // Target-typed new: `static readonly HashSet<string> Stop = new() { … }` — a distinct
    // node from ObjectCreation, and a common modern idiom for static reference tables.
    public override SyntaxNode? VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
    {
        if (node.Initializer is { } init && IsTableInitializer(init)
            && IsDataTable(node, init.Expressions, out int n))
        {
            return EmitDataTable(node, n,
                () => node.WithInitializer(init.WithExpressions(SingletonSeparatedList(init.Expressions[0]))),
                () => (ExpressionSyntax)base.VisitImplicitObjectCreationExpression(node)!);
        }
        return base.VisitImplicitObjectCreationExpression(node);
    }

    public override SyntaxNode? VisitCollectionExpression(CollectionExpressionSyntax node)
    {
        var elems = node.Elements;
        if (elems.Count > DataTableMinElements
            && elems.All(e => e is ExpressionElementSyntax ee && IsDataEntry(ee.Expression))
            && IsDataContext(node) && !HasInnerDirective(node) && !DeclaresVariable(node)
            && !FirstAssignsOuterVariable(node))
        {
            return EmitDataTable(node, elems.Count,
                () => node.WithElements(SingletonSeparatedList(elems[0])),
                () => (ExpressionSyntax)base.VisitCollectionExpression(node)!);
        }
        return base.VisitCollectionExpression(node);
    }

    // A collection initializer (`{ a, b, c }`) or a dictionary/indexer initializer
    // (`{ [k] = v, … }`, an ObjectInitializerExpression). Object-PROPERTY initializers are the
    // same node kind but are filtered out per-entry by IsDataEntry (their assignments have an
    // IdentifierName LHS, not an ImplicitElementAccess).
    private static bool IsTableInitializer(InitializerExpressionSyntax init) =>
        init.IsKind(SyntaxKind.CollectionInitializerExpression) || init.IsKind(SyntaxKind.ObjectInitializerExpression);

    // A "data context" holding > threshold all-data elements. Such a table keeps its per-element
    // mutants instead when the collapse can't stand in for it: a directive inside makes Schemata
    // leave the site alone while the default arm skips the entries, a key that is a variable's
    // first write (`[last = 1] = "b"` with `out int last`) would leave it unassigned (CS0177), and
    // one that declares a variable (`[Key(out var k)]`) would declare it again in the arm (CS0128).
    private bool IsDataTable(SyntaxNode node, SeparatedSyntaxList<ExpressionSyntax>? elems, out int count)
    {
        count = elems?.Count ?? 0;
        return elems is { } e && e.Count > DataTableMinElements
            && e.All(IsDataEntry) && IsDataContext(node) && !HasInnerDirective(node)
            && !DeclaresVariable(node) && !FirstAssignsOuterVariable(node);
    }

    // One collapse HOM (scored, cold). Default: the "off" arm is the untouched table, so
    // its element literals are never visited → no per-element mutants. --data-detail: visit
    // the elements (each becomes a Data-tagged mutant via _inDataTable) AND keep the HOM.
    private SyntaxNode EmitDataTable(ExpressionSyntax node, int count,
        Func<ExpressionSyntax> reduce, Func<ExpressionSyntax> baseVisit)
    {
        var sym = $"data table ({count} entries) -> (1 entry)";
        return EmitCollapsed(node, baseVisit, new() { (reduce(), sym, sym) });
    }

    // The collapse mutants of a table (a collection here, a range chain in RangeTables.cs), around
    // either the untouched table or, under --data-detail, its Data-tagged per-element mutants.
    private SyntaxNode EmitCollapsed(ExpressionSyntax node, Func<ExpressionSyntax> baseVisit,
        List<(ExpressionSyntax mut, string sym, string repl)> collapse)
    {
        ExpressionSyntax original;
        if (_dataDetail)
        {
            // Restore, don't clear: a table nested in an entry of another (an Add-style
            // `{ key, new List<T> { … } }`) would otherwise untag the outer entries after it.
            bool outer = _inDataTable;
            _inDataTable = true;
            try
            {
                original = baseVisit();
            }
            finally
            {
                _inDataTable = outer;
            }
        }
        else
        {
            original = node;
        }

        return Schemata(node, original, "DataTable", collapse);
    }

    // A single static-data-table entry counts as immutable DATA when it is a literal, a
    // unary-signed literal, an object creation whose arguments and initializer values are
    // themselves data (new("string", format: "date"), new()), or a dictionary/indexer entry
    // `[key] = value` whose VALUE is data (the key is table structure, not mutated content).
    // This lets A3 collapse lookup tables of small record/struct values, not just tables of
    // bare literals — a static `Dictionary<K, V>` of `new(...)` entries is data, not logic.
    private bool IsDataEntry(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax => true, // string / numeric / bool / char / null
        // string.Empty is "" spelled as a field (#528): data wherever "" is.
        MemberAccessExpressionSyntax ma when IsStringEmpty(ma) => true,
        PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax } u when u.IsKind(
            SyntaxKind.UnaryMinusExpression) || u.IsKind(SyntaxKind.UnaryPlusExpression) => true,
        // `[key] = value` dictionary/indexer initializer (ImplicitElementAccess LHS). Property
        // initializers (`Prop = x`, an IdentifierName LHS) are deliberately NOT matched.
        // A reference value (#684) also needs data keys: a computed key (`[prefix + "a"] = Rule`) is
        // logic the collapse would hide. Literal values keep accepting any key, as before.
        AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax lhs } a => IsDataEntry(a.Right)
            || (IsStaticReference(a.Right) && lhs.ArgumentList.Arguments.All(k => IsDataEntry(k.Expression))),
        // `{ key, value }` Add-style entry (new Dictionary<K, V> { { "a", "b" }, … }, or any
        // collection type with a multi-argument Add): data when the key is and every value is.
        InitializerExpressionSyntax c when c.IsKind(SyntaxKind.ComplexElementInitializerExpression) =>
            c.Expressions.Count > 0 && IsDataEntry(c.Expressions[0]) && c.Expressions.Skip(1).All(IsDataValue),
        // new(...) / new T(...) { ... } — every constructor argument and initializer value is data.
        BaseObjectCreationExpressionSyntax oc =>
            (oc.ArgumentList is null || oc.ArgumentList.Arguments.All(a => IsDataEntry(a.Expression)))
            && (oc.Initializer is null || oc.Initializer.Expressions.All(IsDataEntry)),
        _ => false,
    };

    // The VALUE of a keyed entry (`[key] = value`, or an Add-style entry after its key) is data
    // when it is data, or a plain reference to a static member or static method (#684: SmartFormat's
    // PluralRules, `{ "az", Singular }` ×149). Such an entry holds no logic of its own; the member
    // it names keeps its own mutants. A reference is a bare name or a dotted chain of names, with
    // no call, index or `?.` in it. Locals, parameters and instance state are runtime values, not
    // data, so a table naming them keeps its per-key mutants.
    private bool IsDataValue(ExpressionSyntax e) => IsDataEntry(e) || IsStaticReference(e);

    private bool IsStaticReference(ExpressionSyntax e)
    {
        if (!IsNameChain(e))
        {
            return false;
        }

        // Static only: an instance method group or member is bound to `this`, so its value depends on
        // the instance (a table factory on an instance member) and is not data.
        var info = _model.GetSymbolInfo(e);
        var symbols = info.Symbol is { } s ? [s]
            : info.CandidateReason == CandidateReason.MemberGroup ? info.CandidateSymbols : [];
        return symbols.Length > 0 && symbols.All(symbol => symbol switch
        {
            IMethodSymbol m => m.IsStatic, // a method group, converted to a delegate
            IFieldSymbol f => f.IsStatic || f.IsConst,
            IPropertySymbol p => p.IsStatic,
            _ => false,
        });
    }

    private static bool IsNameChain(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax => true,
        MemberAccessExpressionSyntax ma when ma.IsKind(SyntaxKind.SimpleMemberAccessExpression) =>
            ma.Name is IdentifierNameSyntax && IsNameChain(ma.Expression),
        AliasQualifiedNameSyntax or PredefinedTypeSyntax => true, // global::X, int.MaxValue
        _ => false,
    };

    // Where a large literal collection is treated as DATA rather than logic:
    //   (a) a static field/property initializer (the classic reference table — its
    //       initializer runs in the .cctor, so these are the expensive cold mutants), OR
    //   (b) a collection the author DECLARED immutable by target type (ReadOnlySpan<T>,
    //       IReadOnlyList<T>, ImmutableArray<T>, FrozenSet<T>, …) — "effectively immutable"
    //       by construction, so it can't be an accumulator/buffer, wherever it lives.
    //   (c) a table factory: the collection is the whole body of a member that returns it, its only
    //       statement `return <table>;` or its expression body `=> <table>`. The member is the
    //       table spelled as a call (Markdig's EmojiMapping.GetDefaultEmojiShortcodeToUnicode(),
    //       1,603 pairs), so its entries are as much data as a static initializer's.
    // A bare `int[]`/`List<T>` local that merely HAPPENS never to be mutated is NOT covered:
    // proving that needs whole-method flow analysis, and mutable-typed locals are a weaker
    // proxy for reference data (more likely an algorithm table whose entries are tested).
    // Gated by the same type filter as ordinary mutations (ExprMutable): a data-table
    // collapse is still a mutant in its enclosing type, so a --filter run must not emit
    // tables from unrelated types (they inflate the cold .cctor phase and pollute survivors).
    private bool IsDataContext(SyntaxNode node) =>
        _typeMatches(Describe(node).Type)
        && (InStaticDataMember(node) || IsReadOnlyCollectionTarget(node) || IsTableFactoryBody(node));

    // The table is everything its member does. A lambda is not a member (it may run long after,
    // over captured state), a void or async Task body only keeps an initializer's Add side effects, and a table
    // inside a larger returned expression (`new[] { … }[i]`) is a lookup in logic, not a factory.
    private bool IsTableFactoryBody(SyntaxNode node)
    {
        var owner = node.Parent switch
        {
            ArrowExpressionClauseSyntax arrow => arrow.Parent,
            ReturnStatementSyntax { Parent: BlockSyntax { Statements.Count: 1 } block } => block.Parent,
            _ => null,
        };
        return owner is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax
                or PropertyDeclarationSyntax or IndexerDeclarationSyntax
            && _model.GetEnclosingSymbol(node.SpanStart) is IMethodSymbol m && !ReturnsNoValue(m);
    }

    // The literal's directly-enclosing symbol is a static field/property (i.e. its
    // initializer runs in the type's .cctor). Lazy forms (a lambda in the initializer)
    // resolve to the lambda symbol and are correctly excluded.
    private bool InStaticDataMember(SyntaxNode node) =>
        _model.GetEnclosingSymbol(node.SpanStart) is IFieldSymbol { IsStatic: true } or IPropertySymbol
        {
            IsStatic: true
        };

    // The collection's TARGET type is a read-only collection — the author's own promise
    // that the sequence is fixed (you cannot mutate through such a reference).
    private static readonly HashSet<string> ReadOnlyCollectionTypes = new()
    {
        "System.ReadOnlySpan<T>",
        "System.ReadOnlyMemory<T>",
        "System.Collections.Generic.IReadOnlyList<T>",
        "System.Collections.Generic.IReadOnlyCollection<T>",
        "System.Collections.Generic.IReadOnlySet<T>",
        "System.Collections.Immutable.ImmutableArray<T>",
        "System.Collections.Immutable.ImmutableList<T>",
        "System.Collections.Immutable.ImmutableHashSet<T>",
        "System.Collections.Immutable.ImmutableSortedSet<T>",
        "System.Collections.Frozen.FrozenSet<T>",
    };
    private bool IsReadOnlyCollectionTarget(SyntaxNode node) =>
        node is ExpressionSyntax e
        && _model.GetTypeInfo(e).ConvertedType?.OriginalDefinition is { } d
        && ReadOnlyCollectionTypes.Contains(d.ToDisplayString());

    // Unary ! removal: !x -> x. With --numeric-unary (#417) also -x <-> +x and ~x -> x.
    public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        var rewritten = (PrefixUnaryExpressionSyntax)base.VisitPrefixUnaryExpression(node)!;
        if (UnarySwap(node.Kind()) is { } flipped)
        {
            return ExpressionIncrement(node, rewritten, node.Operand, rewritten.Operand, flipped);
        }

        if (node.Kind() is SyntaxKind.UnaryMinusExpression or SyntaxKind.UnaryPlusExpression
            or SyntaxKind.BitwiseNotExpression)
        {
            return _numericUnary ? NumericUnary(node, rewritten) : rewritten;
        }

        if (node.Kind() != SyntaxKind.LogicalNotExpression)
        {
            return rewritten;
        }

        if (!ExprMutable(node) || DeclaresVariable(node.Operand) || ValueDecidesAssignment(node.Operand))
        {
            return rewritten;
        }

        return Schemata(node, rewritten, "Unary", new() { (rewritten.Operand, "!x -> x", node.Operand.ToString()) });
    }

    public override SyntaxNode? VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax node)
    {
        var rewritten = (PostfixUnaryExpressionSyntax)base.VisitPostfixUnaryExpression(node)!;
        return UnarySwap(node.Kind()) is { } flipped
            ? ExpressionIncrement(node, rewritten, node.Operand, rewritten.Operand, flipped)
            : rewritten;
    }

    // ++/-- outside statement position (#527). `x++;` as a statement is VisitExpressionStatement's;
    // everywhere else the site's slot decides the mutants. All are default-on but the for
    // incrementor, which is behind --for-increments: measured on six targets, its kills were four
    // in five index faults or loop-budget trips, and no covered one survived, so it reports that
    // the loop ran (docs/wayfinder/EXPRESSION-INCREMENTS.md).
    // - a value slot (`buf[pos++]`, `if (--refs == 0)`, `var id = _next++`): the direction
    //   flip `x++ -> x--` and the fix swap `x++ -> ++x`. Postfix, the flip reads the same
    //   value and moves the cursor the wrong way; prefix, it changes the value read too. The
    //   swap keeps the final state and changes only the value read.
    // - a statement-expression slot (a for incrementor or initializer, the body of a void
    //   lambda or member): the value is discarded, so only the flip, and the swap would be
    //   equivalent. A ternary is not a statement expression (CS0201), so the schema is
    //   `_ = (Sel(n)==n ? i-- : i++)`. Labelled (for) for an incrementor, which runs every
    //   iteration, and (stmt) for the rest, which are the shipped statement row in another
    //   spelling.
    // Refused:
    // - a user-defined ++ (its type need not define --) and `dynamic` (resolved at run time);
    // - an operand that declares a variable (`a[F(out var k)]++`): both arms would declare it;
    // - a discard slot where a symbol named `_` is in scope (`items.ForEach(_ => n++)`): the
    //   assignment would bind to it instead of discarding.
    // Only one arm of the ternary runs, so the operand's side effects (an indexer argument, a
    // property getter and setter) happen exactly once, as before.
    private ExpressionSyntax ExpressionIncrement(ExpressionSyntax node, ExpressionSyntax rewritten,
        ExpressionSyntax operand, ExpressionSyntax rwOperand, SyntaxKind flipped)
    {
        var slot = IncrementSlot(node);
        if (slot is null || slot == "for" && !_forIncrements)
        {
            return rewritten;
        }

        if (!ExprMutable(node) || DeclaresVariable(operand) || !BuiltinIncrement(node, operand))
        {
            return rewritten;
        }

        var discard = slot is "for" or "stmt";
        if (discard && _model.LookupSymbols(node.SpanStart, name: "_").Any())
        {
            return rewritten;
        }

        var prefix = node is PrefixUnaryExpressionSyntax;
        var op = node.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PostIncrementExpression ? "++" : "--";
        var other = op == "++" ? "--" : "++";
        var text = operand.WithoutTrivia().ToString();
        var bare = rwOperand.WithoutTrivia();
        var mutants = new List<(ExpressionSyntax mut, string sym, string repl)>
        {
            (prefix ? PrefixUnaryExpression(flipped, bare) : PostfixUnaryExpression(flipped, bare),
                $"{op} -> {other} ({slot})", prefix ? other + text : text + other),
        };
        if (!discard)
        {
            // A prefix operand is grouped before the postfix goes on: `++*p` swapped must print
            // `(*p)++`, since the text csc lexes reads `*p++` as `*(p++)`, which moves the pointer.
            var swapped = SwapFix(node.Kind());
            var grouped = operand is PrefixUnaryExpressionSyntax;
            mutants.Add((prefix ? PostfixUnaryExpression(swapped, Grouped(bare)) : PrefixUnaryExpression(swapped, bare),
                prefix ? $"{op}x -> x{op} ({slot})" : $"x{op} -> {op}x ({slot})",
                prefix ? (grouped ? $"({text})" : text) + op : op + text));
        }

        var schema = Schemata(node, rewritten, "Update", mutants);
        return discard
            ? AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, IdentifierName("_"), schema.WithoutTrivia())
                .WithTriviaFrom(rewritten)
            : schema;
    }

    // Where a ++/-- sits, which sets the mutants it gets; null for a statement `x++;`, which
    // the shipped Update row already mutates. The labels match the #527 counter
    // (experiments/E527_ExprIncrement), so the measured split reads against the counted one.
    private string? IncrementSlot(ExpressionSyntax node)
    {
        SyntaxNode child = node;
        var parent = node.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            child = parent;
            parent = parent.Parent;
        }

        switch (parent)
        {
            case ExpressionStatementSyntax:
                return null;
            case ForStatementSyntax f when f.Incrementors.Contains(child):
                return "for";
            case ForStatementSyntax f when f.Initializers.Contains(child):
                return "stmt";
            case AnonymousFunctionExpressionSyntax fn when fn.ExpressionBody == child:
                return _model.GetSymbolInfo(fn).Symbol is IMethodSymbol lambda && ReturnsNoValue(lambda)
                    ? "stmt"
                    : "value";
            case ArrowExpressionClauseSyntax arrow:
                return arrow.Parent is not (PropertyDeclarationSyntax or IndexerDeclarationSyntax)
                    && _model.GetDeclaredSymbol(arrow.Parent!) is IMethodSymbol member && ReturnsNoValue(member)
                    ? "stmt"
                    : "value";
            case ArgumentSyntax { Parent: BracketedArgumentListSyntax }:
                return "index";
            case BinaryExpressionSyntax b when b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
                or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression:
                return "cond";
            default:
                return "value";
        }
    }

    // A body whose expression is a statement, not a value: void, or async with no result.
    private static bool ReturnsNoValue(IMethodSymbol m) =>
        m.ReturnsVoid || m.IsAsync && m.ReturnType is not INamedTypeSymbol { Arity: 1 };

    // The built-in ++/-- on a numeric, char, enum or pointer operand (or a nullable of one),
    // where the other direction exists by construction.
    private bool BuiltinIncrement(ExpressionSyntax node, ExpressionSyntax operand)
    {
        if (_model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator })
        {
            return false;
        }

        var t = _model.GetTypeInfo(operand).Type;
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n)
        {
            t = n.TypeArguments[0];
        }

        return t is not null && (t.TypeKind is TypeKind.Enum or TypeKind.Pointer || t.SpecialType is SpecialType.System_Char
            or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16
            or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_IntPtr
            or SpecialType.System_UIntPtr or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_Decimal);
    }

    private static SyntaxKind SwapFix(SyntaxKind k) => k switch
    {
        SyntaxKind.PostIncrementExpression => SyntaxKind.PreIncrementExpression,
        SyntaxKind.PreIncrementExpression => SyntaxKind.PostIncrementExpression,
        SyntaxKind.PostDecrementExpression => SyntaxKind.PreDecrementExpression,
        _ => SyntaxKind.PostDecrementExpression,
    };

    private static ExpressionSyntax Grouped(ExpressionSyntax e) =>
        e is BinaryExpressionSyntax or PrefixUnaryExpressionSyntax ? ParenNoTrivia(e) : e;

    // -x <-> +x on a numeric operand, ~x -> x on an integral one. The index-from-end `^1` is a
    // prefix operator too, but of its own kind, so it never reaches here. Refused:
    // - unsigned operands: `+u` is a uint and `-u` a long, so the flip changes the type the
    //   schema has to fit (`uint v = +u;` CS0266), and `-` on a ulong does not exist;
    // - a constant that converts only because it is constant: `short s = -1;` and
    //   `uint u = +5;` stop compiling once the literal is inside a Sel() ternary (CS0266);
    // - a zero operand, where -0 is 0;
    // - a signed minimum (`+int.MinValue`): its negation overflows a checked constant
    //   (CS0220), and in an unchecked context it is itself again.
    // `~b` on a byte is an int and `b` a byte, but the ternary's type is the int again.
    private ExpressionSyntax NumericUnary(PrefixUnaryExpressionSyntax node, PrefixUnaryExpressionSyntax rewritten)
    {
        if (!ExprMutable(node) || DeclaresVariable(node.Operand) || ConvertsOnlyAsConstant(node))
        {
            return rewritten;
        }

        var operand = _model.GetTypeInfo(node.Operand).Type;
        if (node.IsKind(SyntaxKind.BitwiseNotExpression))
        {
            return IsIntegral(operand)
                ? Schemata(node, rewritten, "Unary", new() { (rewritten.Operand, "~x -> x", node.Operand.ToString()) })
                : rewritten;
        }

        if (!IsNumeric(operand) || operand!.SpecialType is SpecialType.System_UInt32 or SpecialType.System_UInt64
            || _model.GetConstantValue(node.Operand) is { HasValue: true, Value: IConvertible c } && c.ToDouble(
                null) == 0
            || _model.GetConstantValue(node.Operand) is { HasValue: true, Value: int.MinValue or long.MinValue })
        {
            return rewritten;
        }

        var minus = node.IsKind(SyntaxKind.UnaryMinusExpression);
        var (flip, text) = minus ? (SyntaxKind.UnaryPlusExpression, "+") : (SyntaxKind.UnaryMinusExpression, "-");
        return Schemata(node, rewritten, "Unary", new()
        {
            // a bare signed operand would print `+ +x` as `++x`
            (PrefixUnaryExpression(flip, Grouped(rewritten.Operand)), minus
                ? "-x -> +x"
                : "+x -> -x", text + node.Operand),
        });
    }

    // Would `left op right` be a constant csc refuses to fold? Integral results are folded
    // exactly and range-checked against the result type; decimal arithmetic throws on the
    // same overflow csc reports. Floating-point folds to infinity or NaN, which is legal. An
    // explicit unchecked context would allow the overflow, but refusing there too is cheap.
    private bool FoldsToError(BinaryExpressionSyntax node, SyntaxKind op)
    {
        if (op is not (SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
                or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression)
            || _model.GetConstantValue(node.Left) is not { HasValue: true, Value: { } l }
            || _model.GetConstantValue(node.Right) is not { HasValue: true, Value: { } r }
            || _model.GetTypeInfo(node).Type is not { } type)
        {
            return false;
        }

        try
        {
            if (type.SpecialType == SpecialType.System_Decimal)
            {
                decimal a = Convert.ToDecimal(l), b = Convert.ToDecimal(r);
                _ = op switch
                {
                    SyntaxKind.AddExpression => a + b,
                    SyntaxKind.SubtractExpression => a - b,
                    SyntaxKind.MultiplyExpression => a * b,
                    _ => a / b,
                };
                return false;
            }

            if (IntegralRange(type.SpecialType) is not var (min, max))
            {
                return false;
            }

            System.Numerics.BigInteger x = Whole(l), y = Whole(r);
            if (op == SyntaxKind.DivideExpression && y.IsZero)
            {
                return true;
            }

            var v = op switch
            {
                SyntaxKind.AddExpression => x + y,
                SyntaxKind.SubtractExpression => x - y,
                SyntaxKind.MultiplyExpression => x * y,
                _ => x / y,
            };
            return v < min || v > max;
        }
        catch (Exception e) when (e is OverflowException or DivideByZeroException or InvalidCastException)
        {
            return true;
        }

        static System.Numerics.BigInteger Whole(object o) =>
            o is char c ? c : new System.Numerics.BigInteger(Convert.ToDecimal(o));
    }

    private static (System.Numerics.BigInteger Min, System.Numerics.BigInteger Max)? IntegralRange(SpecialType t) =>
        t switch
        {
            SpecialType.System_Int32 => (int.MinValue, int.MaxValue),
            SpecialType.System_UInt32 => (uint.MinValue, uint.MaxValue),
            SpecialType.System_Int64 => (long.MinValue, long.MaxValue),
            SpecialType.System_UInt64 => (ulong.MinValue, ulong.MaxValue),
            _ => null,
        };

    // A constant expression from `node` up to the outermost one reaches its slot through a
    // conversion only a constant has: `short s = -1;`, `byte b = 1 << 3;`, `M(1 << 3)` for an
    // M(byte), and less visibly `byte? b = 128 >> 1;`, `E e = 1 >> 1;` (a zero) and the inner
    // `(1 << 3)` of `uint v = 256u + (1 << 3);`. A Sel() ternary at `node` makes every one of
    // them a plain value, which no longer converts (CS0266). So each level's conversion is
    // classified by its types alone, and one that is implicit only for a constant refuses.
    private bool ConvertsOnlyAsConstant(ExpressionSyntax node)
    {
        for (var e = node; _model.GetConstantValue(e).HasValue; e = (ExpressionSyntax)e.Parent!)
        {
            var info = _model.GetTypeInfo(e);
            if (_model.GetConversion(e).IsConstantExpression
                || info is { Type: { } from, ConvertedType: { } to }
                && !SymbolEqualityComparer.IncludeNullability.Equals(from, to)
                && !_model.Compilation.ClassifyConversion(from, to).IsImplicit)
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

    // Sibling swap: xs.First() -> xs.Last(), s.StartsWith(p) -> s.EndsWith(p), etc. One
    // mechanism over every table in _siblingTables (SiblingSwap.cs), verified against the semantic model
    // so we never emit a swap without a matching overload (would break the build).
    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        // A declared invariant (Debug.Assert, ThrowIf*): no mutant anywhere inside it.
        if (CarveOuts.Of(node, _model) == Carve.Invariant)
        {
            return node;
        }

        var rewritten = GuardSyncWait(node, (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!);
        if (node.Expression is not MemberAccessExpressionSyntax ma)
        {
            return rewritten;
        }

        if (_model.GetSymbolInfo(node).Symbol is not IMethodSymbol sym)
        {
            return rewritten;
        }

        if (_linqUnwrap && LinqUnwrap(node, rewritten, ma, sym) is { } unwrapped)
        {
            return unwrapped;
        }

        if (SiblingSwap.Find(sym, _siblingTables) is not var (table, sibling))
        {
            return rewritten;
        }

        // Both arms carry the whole call, so a variable the receiver or an argument declares
        // (outside a lambda, whose locals are its own) would be declared twice (CS0128).
        if (!ExprMutable(node) || DeclaresVariable(node.Expression) || DeclaresVariableOutsideLambdas(node))
        {
            return rewritten;
        }

        // Two sites where the swapped call is fine but the schema around it is not: inside a
        // `?.` chain the receiver is a member BINDING (`s?.Trim().ToUpper()`), which a ternary
        // cannot carry out of the chain (CS1525); and a discarded result (`s.ToUpper();`,
        // `() => s.ToUpper()` as an Action) is a statement a ternary cannot be (CS0201) — an
        // equivalent mutant besides. Every table, the original Linq one included (#547): its
        // emission at these sites never compiled, and the backstop's revert took the whole
        // file's mutants with it.
        if (IsDiscarded(node) || InConditionalAccessChain(node))
        {
            return rewritten;
        }

        // A same-signature sibling is not yet a proof that the swapped call binds: a named
        // argument keeps its name, and `Math.Round(a: x)` has no `Truncate(a:)`. Every table
        // after the original Linq one (whose emission is pinned as is) binds the swap first.
        if (table != SiblingSwap.Linq && !SwapBinds(node, ma, sym, sibling))
        {
            return rewritten;
        }

        // IndexOf and LastIndexOf agree on whether the value occurs at all, so where the result
        // is only tested for that (`s.IndexOf(c) != -1`, `>= 0`) the swap is a provable
        // equivalent. Measured, not guessed: it was 5 of the first 10 survivors on LunrCore
        // and Shouldly (docs/wayfinder/STRING-METHOD-SWAP.md).
        if (table == SiblingSwap.StringMethods && sym.Name is "IndexOf" or "LastIndexOf"
            && SearchesWholeString(sym) && IsExistenceTest(node))
        {
            return rewritten;
        }

        // Floor, Ceiling, Round and Truncate all return an integral value unchanged, so
        // rounding one (`Math.Floor((double)(a / b))`) is a provable equivalent whichever way.
        if (table.Category == "Math" && sym.Name is "Floor" or "Ceiling" or "Round" or "Truncate"
            && node.ArgumentList.Arguments is [var rounded] && IsIntegralValue(rounded.Expression))
        {
            return rewritten;
        }

        // Zero of one unit is zero of every unit: `t.AddDays(0)`, `TimeSpan.FromSeconds(0)`.
        if (table.Category == "DateTime" && node.ArgumentList.Arguments is [var amount]
            && IsConstantZero(amount.Expression))
        {
            return rewritten;
        }

        var rwMa = (MemberAccessExpressionSyntax)rewritten.Expression;
        var swapped = rewritten.WithExpression(rwMa.WithName(IdentifierName(sibling).WithTriviaFrom(rwMa.Name)));
        var mutants = new List<(ExpressionSyntax, string, string)>
        {
            (swapped, $"{ma.Name.Identifier.Text}() -> {sibling}()",
                node.WithExpression(ma.WithName(IdentifierName(sibling).WithTriviaFrom(ma.Name))).ToString()),
        };
        return Schemata(node, rewritten, table.Category, mutants);
    }

    // The sibling tables' proof (#414, #419, #420): the swapped call, bound where the original stands,
    // resolves to the sibling on the same type and returns exactly what the original did, so
    // nothing around the site can tell the two apart at compile time.
    private bool SwapBinds(InvocationExpressionSyntax node, MemberAccessExpressionSyntax ma, IMethodSymbol sym,
        string sibling)
    {
        var swapped = node.WithExpression(ma.WithName(IdentifierName(sibling).WithTriviaFrom(ma.Name)));
        return _model.GetSpeculativeSymbolInfo(node.SpanStart, swapped, SpeculativeBindingOption.BindAsExpression)
            .Symbol is IMethodSymbol bound
            && bound.Name == sibling
            && SymbolEqualityComparer.Default.Equals(bound.ContainingType, sym.ContainingType)
            && SymbolEqualityComparer.Default.Equals(bound.ReturnType, sym.ReturnType);
    }

    // Linq unwrap (#415): `xs.Where(p)` -> `xs`, `xs.Distinct()` -> `xs`, `xs.Reverse()` -> `xs`.
    // Only Enumerable's own extension, called in reduced form, and only where the receiver's
    // static type IS the call's result type, so the unwrapped site has the type the original
    // had and nothing downstream rebinds: a List<T>, an array, an IOrderedEnumerable<T> or a
    // string receiver is refused rather than left to the backstop. Queryable.Where,
    // List<T>.Reverse() (void, an instance method) and MemoryExtensions.Reverse (a span, void)
    // are other methods and never reach here.
    private static readonly HashSet<string> Unwrappable = ["Where", "Distinct", "Reverse"];

    private ExpressionSyntax? LinqUnwrap(InvocationExpressionSyntax node, InvocationExpressionSyntax rewritten,
        MemberAccessExpressionSyntax ma, IMethodSymbol sym)
    {
        if (!Unwrappable.Contains(sym.Name) || sym.ReducedFrom is null
            || sym.ContainingType?.ToDisplayString() != "System.Linq.Enumerable"
            || ma.Expression is BaseExpressionSyntax
            || _model.GetTypeInfo(ma.Expression).Type is not { } receiverType
            || !SymbolEqualityComparer.Default.Equals(receiverType, sym.ReturnType))
        {
            return null;
        }

        // A variable declared in the call (outside a lambda, whose locals are its own) would be
        // declared in both arms; an outer local the arguments first assign is unassigned after
        // the unwrap arm, which skips them (CS0165); inside a `?.` chain or discarded, a ternary
        // cannot stand.
        if (!ExprMutable(node) || DeclaresVariableOutsideLambdas(node) || FirstAssignsOuterVariable(node)
            || IsDiscarded(node) || InConditionalAccessChain(node))
        {
            return null;
        }

        var receiver = ((MemberAccessExpressionSyntax)rewritten.Expression).Expression;
        return Schemata(node, rewritten, "LinqUnwrap",
            [(receiver.WithoutTrivia(), $"unwrap {sym.Name}()", ma.Expression.ToString())]);
    }

    private static bool DeclaresVariableOutsideLambdas(SyntaxNode n) =>
        n.DescendantNodesAndSelf(d => d is not AnonymousFunctionExpressionSyntax)
            .Any(d => d is SingleVariableDesignationSyntax or DeclarationExpressionSyntax);

    // An expression whose value is already a whole number: integral by type, or converted
    // from one (`(double)(a / b)`, `(double)(long)x`). A built-in cast to a floating type is
    // looked through; a cast to an integral one is the answer. A user-defined conversion is
    // user code, which may return a fraction, so it is never looked through.
    private bool IsIntegralValue(ExpressionSyntax e)
    {
        while (true)
        {
            switch (e)
            {
                case ParenthesizedExpressionSyntax p:
                    e = p.Expression;
                    continue;
                case CastExpressionSyntax c when !IsIntegral(_model.GetTypeInfo(c).Type)
                    && _model.GetOperation(c) is Microsoft.CodeAnalysis.Operations.IConversionOperation
                    {
                        Conversion.IsUserDefined: false
                    }:
                    e = c.Expression;
                    continue;
                default:
                    return IsIntegral(_model.GetTypeInfo(e).Type);
            }
        }
    }

    private static bool IsIntegral(ITypeSymbol? t) => t?.SpecialType is
        SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or
        SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
        SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Char or
        SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    // The call's value goes nowhere: an expression statement, or the expression body of a
    // lambda / member whose result is void (or a bare Task, for an async lambda).
    private bool IsDiscarded(ExpressionSyntax call)
    {
        if (call.Parent is ExpressionStatementSyntax)
        {
            return true;
        }

        if (call.Parent is not (ArrowExpressionClauseSyntax or LambdaExpressionSyntax { ExpressionBody: not null }))
        {
            return false;
        }

        return _model.GetEnclosingSymbol(call.SpanStart) is IMethodSymbol m
            && (m.ReturnsVoid || (m.IsAsync && m.ReturnType is INamedTypeSymbol { Arity: 0 }));
    }

    // No startIndex / count: the two searches cover the same whole string, which is what
    // makes them agree on found / not found. `IndexOf(v, 5)` searches forward from 5 and
    // `LastIndexOf(v, 5)` backward from it, so a bounded existence test is a real mutant.
    // The searched value is a char, string or Rune, never an int.
    private static bool SearchesWholeString(IMethodSymbol sym) =>
        sym.Parameters.All(p => p.Type.SpecialType != SpecialType.System_Int32);

    // The index is compared only against "not found": `== -1`, `!= -1`, `> -1`, `<= -1`,
    // `>= 0`, `< 0`, either way round, or the same as a pattern (`is -1`, `is not -1`,
    // `is >= 0`). `== 0` ("starts with") and `> 0` are positions, not existence, and stay
    // swappable.
    private bool IsExistenceTest(ExpressionSyntax call)
    {
        SyntaxNode e = call;
        while (e.Parent is ParenthesizedExpressionSyntax p)
        {
            e = p;
        }

        if (e.Parent is IsPatternExpressionSyntax isp && isp.Expression == e)
        {
            return IsExistencePattern(isp.Pattern);
        }

        if (e.Parent is not BinaryExpressionSyntax bin)
        {
            return false;
        }

        var callOnLeft = bin.Left == e;
        var other = callOnLeft ? bin.Right : bin.Left;
        if (ConstantInt(other) is not { } k)
        {
            return false;
        }

        // Normalise to `call <op> k`.
        var kind = callOnLeft ? bin.Kind() : bin.Kind() switch
        {
            SyntaxKind.LessThanExpression => SyntaxKind.GreaterThanExpression,
            SyntaxKind.GreaterThanExpression => SyntaxKind.LessThanExpression,
            SyntaxKind.LessThanOrEqualExpression => SyntaxKind.GreaterThanOrEqualExpression,
            SyntaxKind.GreaterThanOrEqualExpression => SyntaxKind.LessThanOrEqualExpression,
            var same => same,
        };
        return IsExistenceComparison(kind, k);
    }

    private bool IsExistencePattern(PatternSyntax pattern) => pattern switch
    {
        ParenthesizedPatternSyntax p => IsExistencePattern(p.Pattern),
        UnaryPatternSyntax { RawKind: (int)SyntaxKind.NotPattern } n => IsExistencePattern(n.Pattern),
        ConstantPatternSyntax c => ConstantInt(c.Expression) is -1,
        RelationalPatternSyntax r => ConstantInt(
                r.Expression) is { } k && IsExistenceComparison(r.OperatorToken.Kind() switch
            {
                SyntaxKind.LessThanToken => SyntaxKind.LessThanExpression,
                SyntaxKind.LessThanEqualsToken => SyntaxKind.LessThanOrEqualExpression,
                SyntaxKind.GreaterThanToken => SyntaxKind.GreaterThanExpression,
                SyntaxKind.GreaterThanEqualsToken => SyntaxKind.GreaterThanOrEqualExpression,
                _ => SyntaxKind.None,
            }, k),
        _ => false,
    };

    // A constant's integer value whatever its numeric type: `0L` and `0u` ask the same
    // question of an index as `0` (the comparison widens both sides).
    private int? ConstantInt(ExpressionSyntax e) =>
        _model.GetConstantValue(e) is { HasValue: true, Value: { } v } ? v switch
        {
            sbyte or byte or short or ushort or int or uint or long or ulong =>
                Convert.ToDecimal(v) is var d && d is >= int.MinValue and <= int.MaxValue ? (int)d : null,
            float or double => Convert.ToDouble(v) is var x && x == Math.Floor(
                x) && x is >= int.MinValue and <= int.MaxValue ? (int)x : null,
            decimal m => m == decimal.Truncate(m) && m is >= int.MinValue and <= int.MaxValue ? (int)m : null,
            _ => null,
        } : null;

    // `index <op> k` asks only whether the value occurs.
    private static bool IsExistenceComparison(SyntaxKind kind, int k) => (kind, k) switch
    {
        (SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
            or SyntaxKind.GreaterThanExpression or SyntaxKind.LessThanOrEqualExpression, -1) => true,
        (SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.LessThanExpression, 0) => true,
        _ => false,
    };

    // The call's receiver chain bottoms out in a `?.` binding: `.Trim().ToUpper()` in
    // `s?.Trim().ToUpper()`.
    private static bool InConditionalAccessChain(ExpressionSyntax e)
    {
        while (true)
        {
            switch (e)
            {
                case InvocationExpressionSyntax i:
                    e = i.Expression;
                    break;
                case MemberAccessExpressionSyntax m:
                    e = m.Expression;
                    break;
                case ElementAccessExpressionSyntax a:
                    e = a.Expression;
                    break;
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } p:
                    e = p.Operand;
                    break;
                case MemberBindingExpressionSyntax or ElementBindingExpressionSyntax:
                    return true;
                default:
                    return false;
            }
        }
    }

    // ======================================================================
    //  Statement-level mutations (if-switch / if-guard)
    // ======================================================================

    public override SyntaxNode? VisitExpressionStatement(ExpressionStatementSyntax node)
    {
        var rw = (ExpressionStatementSyntax)base.VisitExpressionStatement(node)!;
        if (!ExprMutable(node.Expression))
        {
            return rw;
        }

        // Compound assignment operator swap: x += y -> x -= y (etc). Not when the statement
        // declares a variable (`total += Read(out var n);`): it would be scoped to each switch
        // arm's block, out of reach of the statements after it (CS0103).
        if (node.Expression is AssignmentExpressionSyntax asn && CompoundSwap(asn.Kind()) is { } swapKind
            && !DeclaresVariable(asn) && CompoundOperandsValid(asn, swapKind))
        {
            var rwAsn = (AssignmentExpressionSyntax)rw.Expression;
            var mutated = ExpressionStatement(AssignmentExpression(swapKind, rwAsn.Left, rwAsn.Right));
            return StmtSwitch(node, rw, mutated, "Assignment",
                $"{asn.OperatorToken.Text} -> {CompoundText(swapKind)}",
                $"{asn.Left} {CompoundText(swapKind)} {asn.Right};");
        }

        // Bitwise compound swap (#417): x ^= y -> x &= y / x |= y, x <<= n <-> x >>= n.
        if (node.Expression is AssignmentExpressionSyntax bAsn && BitwiseCompound(bAsn) is
            {
                Count: > 0
            } bKinds)
        {
            var rwAsn = (AssignmentExpressionSyntax)rw.Expression;
            return StmtSwitch(node, rw, "Bitwise", bKinds.Select(k => (
                ExpressionStatement(AssignmentExpression(k, rwAsn.Left, rwAsn.Right)),
                $"{bAsn.OperatorToken.Text} -> {CompoundText(k)}",
                $"{bAsn.Left} {CompoundText(k)} {bAsn.Right};")).ToList());
        }

        // Increment/decrement swap: x++ <-> x-- as a statement. Inside an expression, and in a for
        // initializer or incrementor, it is ExpressionIncrement's (#527).
        if (node.Expression is PostfixUnaryExpressionSyntax post && UnarySwap(post.Kind()) is { } postKind)
        {
            var rwPost = (PostfixUnaryExpressionSyntax)rw.Expression;
            var opText = postKind == SyntaxKind.PostDecrementExpression ? "--" : "++";
            var mutated = ExpressionStatement(PostfixUnaryExpression(postKind, rwPost.Operand));
            return StmtSwitch(node, rw, mutated, "Update", $"{post.OperatorToken.Text} -> {opText}",
                $"{post.Operand}{opText};");
        }
        if (node.Expression is PrefixUnaryExpressionSyntax pre && UnarySwap(pre.Kind()) is { } preKind)
        {
            var rwPre = (PrefixUnaryExpressionSyntax)rw.Expression;
            var opText = preKind == SyntaxKind.PreDecrementExpression ? "--" : "++";
            var mutated = ExpressionStatement(PrefixUnaryExpression(preKind, rwPre.Operand));
            return StmtSwitch(node, rw, mutated, "Update", $"{pre.OperatorToken.Text} -> {opText}",
                $"{opText}{pre.Operand};");
        }

        // Statement removal: drop a void-returning call statement (side-effect removal).
        // Not when the call DECLARES a variable (`M(out var x);`) — the guard block would
        // shrink x's scope and break every later use (CS0103 far from the schema). Not a call
        // that only writes diagnostics either (logging, Trace, Debug.Write*,
        // GC.SuppressFinalize): nothing observable is left to kill, so the carve-out registry
        // (F2) skips it, unless its operands do work of their own. So is a declared invariant
        // (Debug.Assert, ThrowIf*): asserting it holds is not the suite's job.
        if (node.Expression is InvocationExpressionSyntax inv
            && _model.GetSymbolInfo(inv).Symbol is IMethodSymbol m && m.ReturnsVoid
            && !DeclaresVariable(node.Expression)
            && !FirstAssignsOuterVariable(node)
            && !CarveOuts.RemovalIsUnobservable(inv, _model))
        {
            return StmtGuard(node, rw, "BlockRemoval", $"remove {m.Name}()");
        }

        // Call removal (#418) — the same rule past void: a call statement whose result is
        // discarded (`list.Remove(x);`, `sb.Append(y);`, `dict.TryAdd(k, v);`). Gated behind
        // --call-removal. The refusals are BlockRemoval's, through the same registry. It keys
        // on the statement, so a fluent chain `sb.A().B();` is one mutant, and a void call has
        // already returned above, so the two never both emit. `await M();`, `x?.M();` and
        // `=> M()` are not invocation statements and are never reached.
        //
        // Gated on N by composition, measured (docs/wayfinder/CALL-REMOVAL.md): 9.6% of covered
        // survive against the shipped set's 17.9%, but 19 of 30 survivors repeat state another
        // statement already establishes (a pool that clears on Rent AND Return, a reader
        // advanced to the token it is on), which no registry context can spell. Fluent calls
        // returning their receiver survive least (3.2%), but 4 of their 7 survivors are that
        // same class, so return type is not the split that would promote a subset.
        if (_callRemoval && node.Expression is InvocationExpressionSyntax call
            && _model.GetSymbolInfo(call).Symbol is IMethodSymbol cm && !cm.ReturnsVoid
            && !DeclaresVariable(node.Expression)
            && !FirstAssignsOuterVariable(node)
            && !CarveOuts.RemovalIsUnobservable(call, _model))
        {
            return StmtGuard(node, rw, "CallRemoval", $"remove {cm.Name}()");
        }

        // Assignment removal (#361) — DELETE a simple assignment statement: `_x = x;`,
        // `this.Prop = value;`, `items[i] = v;`. Gated behind --assignment-removal. This is
        // the largest shape no shipped operator reaches (#354: 12.4 sites/kLOC at the median
        // target, present in 38 of 38), because a bare `x = y;` carries no operator and no
        // literal for any expression-position schema to key on.
        //
        // Gated on a close-call N, measured (docs/wayfinder/ASSIGNMENT-REMOVAL.md): it
        // survives at the shipped set's own rate (18.4% vs 15.8% on Shouldly, 2.8% vs 9.2% on
        // OpenMcdf), but on Shouldly 14 of its 27 survivors are one idiom — a parameter
        // re-normalised only to appear in a failure message — which is F1's family in a slot
        // the carve-out registry cannot spell. V is not in doubt: 26/27 and 5/9 survivors sit
        // at sites no shipped mutant touches, and a ctor parameter-to-field write is killed
        // by anything that then uses the object.
        //
        // The general jump-removal row is parked behind CS0161; this shape cannot trip it,
        // but it has a hazard of its own — CS0165. The schema makes the statement
        // CONDITIONAL, so a local that was assigned only here becomes "possibly unassigned"
        // at every later read. AssignmentRemovable answers that with Roslyn's own
        // definite-assignment analysis rather than a syntactic guess.
        if (_assignmentRemoval && node.Expression is AssignmentExpressionSyntax plain
            && plain.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && AssignmentRemovable(node, plain) is { } label)
        {
            return StmtGuard(node, rw, "AssignmentRemoval", $"remove {label} assignment");
        }

        return rw;
    }

    // Is deleting this assignment a type-valid mutant, and what is it an assignment TO?
    // Returns the catalog label (`ctor field`, `setter field`, `local`, `element`, …) or
    // null when the site is refused. The label is not decoration: #361's V question is
    // whether a constructor parameter-to-field write is the strong case the audited sample
    // suggested, and the N question is whether never-read options fields are the noise, so
    // the target kind and the enclosing member have to be scorable apart.
    private string? AssignmentRemovable(ExpressionStatementSyntax stmt, AssignmentExpressionSyntax asn)
    {
        // Only a plain target. A deconstruction `(a, b) = …`, `this = …` in a struct, or
        // anything odder is out of scope for the census's shape and for this operator.
        if (asn.Left is not (IdentifierNameSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax))
        {
            return null;
        }

        foreach (var d in asn.DescendantNodes())
        {
            switch (d)
            {
                // A declaration anywhere in the statement (`x = M(out var y)`) would be
                // re-scoped into the schema's block — the BlockRemoval `M(out var x)` case.
                case SingleVariableDesignationSyntax or DeclarationExpressionSyntax:
                // A nested write (`a = b = c`, `x = M(out y)`, `x = y = z`) makes a SECOND
                // variable conditionally assigned, and the definite-assignment check below
                // covers only the statement's own target. Refuse rather than analyse both.
                case AssignmentExpressionSyntax:
                case ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword }:
                // `x = ref y;` re-points a ref local — a different statement kind in spirit,
                // and one whose conditional form has its own ref-safety rules.
                case RefExpressionSyntax:
                // A stackalloc (or a collection expression / ref-struct value that might
                // hide one) assigned from INSIDE the schema's block escapes that block —
                // CS8353 / CS9203. The ref-like check on the target below catches the rest.
                case StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax:
                    return null;
            }
        }

        if (_model.GetTypeInfo(asn.Left).Type is { IsRefLikeType: true })
        {
            return null;
        }

        var sym = _model.GetSymbolInfo(asn.Left).Symbol;
        string kind;
        switch (sym)
        {
            case ILocalSymbol or IParameterSymbol:
                // The CS0165 answer. Making the statement conditional is only safe when the
                // variable is already definitely assigned on entry to it — a local with an
                // initialiser, a reassignment, an `out` parameter written earlier on every
                // path. Roslyn's region analysis says exactly that; anything it cannot
                // analyse (Succeeded == false) is refused, never assumed.
                if (sym is ILocalSymbol { IsRef: true })
                {
                    return null;
                }

                var flow = _model.AnalyzeDataFlow(stmt);
                if (flow is not { Succeeded: true } || !flow.DefinitelyAssignedOnEntry.Contains(sym))
                {
                    return null;
                }

                kind = sym is ILocalSymbol ? "local" : "parameter";
                break;
            case IFieldSymbol f:
                // A struct constructor must definitely assign every field before it returns
                // (CS0171 below C# 11); a conditional write no longer does. Refuse the
                // shape outright rather than reason about the target's LangVersion.
                //
                // Outside the constructor a value-type field write has the same hazard one
                // level out: field-wise initialisation (`Pair p; p.A = 1; p.B = 2;`, or the
                // same on an `out Pair p`) is what makes the RECEIVER definitely assigned,
                // so a conditional write leaves every later read CS0170 / the method's exit
                // CS0177. Ask Roslyn about the variable the target roots at.
                if (f.ContainingType.IsValueType && !f.IsStatic
                    && (InConstructorOf(stmt, f.ContainingType) || !RootDefinitelyAssigned(stmt, asn.Left)))
                {
                    return null;
                }

                kind = "field";
                break;
            case IPropertySymbol p:
                if (p.ContainingType.IsValueType && !p.IsStatic && InConstructorOf(stmt, p.ContainingType))
                {
                    return null;
                }

                kind = p.IsIndexer ? "indexer" : "property";
                break;
            case IEventSymbol:
                kind = "event";
                break;
            case null when asn.Left is ElementAccessExpressionSyntax:
                // Array element writes bind to no symbol.
                kind = "element";
                break;
            default:
                return null;
        }

        // The enclosing member, with lambdas and local functions walked out of (the same
        // outward walk Describe does) — a `ctor` label means the write is the constructor's
        // own, even if it sits inside a lambda the constructor builds.
        var enclosing = _model.GetEnclosingSymbol(stmt.SpanStart);
        while (enclosing is IMethodSymbol
            {
                MethodKind: MethodKind.LambdaMethod or MethodKind.LocalFunction or MethodKind.AnonymousFunction
            })
        {
            enclosing = enclosing.ContainingSymbol;
        }

        var context = enclosing switch
        {
            IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "ctor ",
            IMethodSymbol { MethodKind: MethodKind.PropertySet } => "setter ",
            _ => "",
        };
        return context + kind;
    }

    // Is the variable this target roots at already definitely assigned on entry to the
    // statement? `p.A = n` walks out to `p`, `w.Slots[i].X = n` to `w`. Only a local or a
    // non-`this` parameter can be un-assigned at all — a field, an array element or a
    // struct method's `this` is always assigned — so anything else needs no check and is
    // allowed. Same question, same Roslyn call as the local/parameter case above.
    private bool RootDefinitelyAssigned(ExpressionStatementSyntax stmt, ExpressionSyntax target)
    {
        var node = target;
        while (node is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            node = node switch
            {
                MemberAccessExpressionSyntax ma => ma.Expression,
                ElementAccessExpressionSyntax ea => ea.Expression,
                _ => ((ParenthesizedExpressionSyntax)node).Expression,
            };
        }

        var root = _model.GetSymbolInfo(node).Symbol;
        if (root is not (ILocalSymbol or IParameterSymbol { IsThis: false }))
        {
            return true;
        }

        var flow = _model.AnalyzeDataFlow(stmt);
        return flow is { Succeeded: true } && flow.DefinitelyAssignedOnEntry.Contains(root);
    }

    private bool InConstructorOf(SyntaxNode node, INamedTypeSymbol type)
    {
        var enclosing = _model.GetEnclosingSymbol(node.SpanStart);
        while (enclosing is IMethodSymbol
            {
                MethodKind: MethodKind.LambdaMethod or MethodKind.LocalFunction or MethodKind.AnonymousFunction
            })
        {
            enclosing = enclosing.ContainingSymbol;
        }

        return enclosing is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor
            && SymbolEqualityComparer.Default.Equals(ctor.ContainingType, type);
    }

    // Guard-clause removal (#357) — DELETE an else-less `if` whose whole body is a jump:
    // `if (x is null) throw new ArgumentNullException(…);`, `if (!Enabled) return;`. Gated
    // behind --guard-removal on the NOISE floor, measured: survivors run at roughly twice
    // the shipped set's rate on both targets #357 scored, and a fast-path guard — one whose
    // two paths agree by design — is an equivalent no syntactic carve-out can spot.
    //
    // This is not the mutant that flipping the condition already gives. A negated guard
    // fires on VALID input, so any happy-path test through the method kills it; the guard
    // REMOVED never fires, so the only test that can kill it is one that feeds invalid
    // input and asserts the rejection. The two are killed by disjoint populations, which is
    // why "76.5% of guards are already reachable" (#354) measures reach and not value.
    //
    // Flow-validity — the CS0161 blocker parked on the general jump/return/throw removal
    // row — cannot fire on this shape. The schema KEEPS the original statement and makes it
    // conditional on Sel(), so the compiler sees exactly the guard-not-taken fall-through
    // the original `if` already forced it to accept. `Else: null` is load-bearing for that:
    // removing an `if/else` whose arms both return would delete every return on the path.
    public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
    {
        var rw = (IfStatementSyntax)base.VisitIfStatement(node)!;

        // Force-FALSE on the guard shape IS guard removal (#357) — the same behaviour minus
        // the condition's evaluation — so it belongs to --guard-removal and is never offered
        // here, with that flag on or off: one site, one operator.
        var guardShaped = node.Else is null && GuardJump(node.Statement) is not null;
        if (ForceCondition(node.Condition, rw.Condition, node.Else is null ? "if" : "if-else",
                forceFalse: !guardShaped) is { } forced)
        {
            rw = rw.WithCondition(forced);
        }

        if (!_guardRemoval || node.Else is not null || GuardJump(node.Statement) is not { } jump
            || !_typeMatches(Describe(node).Type)
            // Not when the CONDITION declares a variable (`if (v is not string text) return;`,
            // `if (!map.TryGetValue(k, out var found)) return;`). Such a declaration is scoped
            // to the ENCLOSING block, which is precisely why the jump-bodied idiom works —
            // `text` is definitely assigned on the fall-through. The schema's wrapper block
            // re-scopes it, and every later use becomes CS0103 reported at `Use(text)`, OUTSIDE
            // the schema, so the backstop cannot pin it on a Sel() id and reverts the whole
            // file — taking every innocent mutant in it. Same reason BlockRemoval refuses
            // `M(out var x);`, and deliberately the same conservative shape: a condition whose
            // declaration is used only inside the jump would be safe, but proving that needs a
            // reference walk to buy back a sub-case the corpus barely has.
            || DeclaresVariable(node.Condition)
            // Nor when the condition is what first assigns an outer variable
            // (`if (!map.TryGetValue(k, out value)) return false;`): the mutant never evaluates
            // it, so `value` is unassigned at the exit (CS0177) or the next read (CS0165).
            // FirstAssignsOuterVariable, as ForceCondition refuses the same site.
            || FirstAssignsOuterVariable(node.Condition))
        {
            return rw;
        }

        // Guard proper vs mid-algorithm early exit. #354 expected the V case to be much
        // stronger for preconditions; #357 measured it and it is NOT — pooled 31% vs 25%
        // survival, and the two targets contradict each other (22/5 against 38/34), so the
        // split is a property of the target, not of the shape. Both are emitted. The label
        // is kept because it costs nothing and it is what made the negative result
        // visible — drop it and the next ticket re-asks the same question blind.
        var position = InOpeningRun(node) ? "guard" : "early-exit";
        return StmtGuard(node, rw, "GuardRemoval", $"remove {jump} {position}");
    }

    // Conditional forcing (#453) — replace a condition with `true` and with `false`, the C#
    // half of fsc-mutato's gated row and the same category name. Every site carries its
    // sub-shape in the symbol (`force ternary false (bare)`), because the roadmap's blanket V
    // verdict was never split and the measurement disposed each sub-shape on its own
    // (docs/wayfinder/FORCE-CONDITIONALS.md). ONE sub-shape is default-on: a ternary whose
    // condition is a bare bool (`ctx.IsInList ? a : b`). No shipped operator offers any
    // mutant there, its survivors run at the shipped set's rate and half are plain test gaps.
    // Every other sub-shape stays behind --force-conditionals: a comparison, negation,
    // pattern or compound condition already has its own mutants at the site, and the `if`
    // and loop sub-shapes failed on rate or composition.
    //
    // Loops are forced FALSE only. A loop forced true never exits on its own; the loop guard
    // the second pass weaves in is what ends it, so its kill says nothing about any assertion
    // and costs the iteration budget every time.
    public override SyntaxNode? VisitConditionalExpression(ConditionalExpressionSyntax node)
    {
        var rw = (ConditionalExpressionSyntax)base.VisitConditionalExpression(node)!;
        return ForceCondition(node.Condition, rw.Condition, "ternary") is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var rw = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return ForceCondition(node.Condition, rw.Condition, "while", forceTrue: false) is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var rw = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return ForceCondition(node.Condition, rw.Condition, "do", forceTrue: false) is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var rw = (ForStatementSyntax)base.VisitForStatement(node)!;
        return node.Condition is { } c
            && ForceCondition(c, rw.Condition!, "for", forceTrue: false) is { } forced
            ? rw.WithCondition(forced)
            : rw;
    }

    // The forced condition, or null where the row is off or refuses the site:
    // - a constant condition (`true`, `Debug && x` over a `const`): forcing it is a no-op or
    //   the Boolean operator's mutant, and Sel() makes it non-constant, which changes
    //   reachability — `while (true)` with only inner returns becomes CS0161 on the method
    //   name, outside every schema (InfiniteLoopConditionTests);
    // - a condition that is not `bool` (a user type's `operator true`): no common type with
    //   the literal;
    // - a condition that declares a variable (`is T t`, `out var v`): forced true, `t` is
    //   read unassigned in the body;
    // - a condition that is what assigns an outer local (`int v; if (TryGet(out v)) Use(v)`):
    //   forced true skips the write, CS0165 — FirstAssignsOuterVariable, as for `&&`↔`||`.
    private ExpressionSyntax? ForceCondition(ExpressionSyntax cond, ExpressionSyntax rewritten, string site,
        bool forceTrue = true, bool forceFalse = true)
    {
        var kind = ConditionKind(Unparenthesize(cond));
        if (!(_forceConditionals || site == "ternary" && kind == "bare") || !ExprMutable(cond)
            || _model.GetTypeInfo(cond).Type?.SpecialType != SpecialType.System_Boolean
            || _model.GetConstantValue(cond).HasValue
            || DeclaresVariable(cond) || FirstAssignsOuterVariable(cond))
        {
            return null;
        }

        var mutants = new List<(ExpressionSyntax mut, string sym, string repl)>();
        if (forceTrue)
        {
            mutants.Add((LiteralExpression(SyntaxKind.TrueLiteralExpression), $"force {site} true ({kind})", "true"));
        }

        if (forceFalse)
        {
            mutants.Add(
                (LiteralExpression(SyntaxKind.FalseLiteralExpression), $"force {site} false ({kind})", "false"));
        }

        return mutants.Count == 0 ? null : Schemata(cond, rewritten, "ForcedConditional", mutants);
    }

    // What a forced condition overlaps: a comparison already gets Equality/Comparison
    // mutants, `!x` gets Unary's `x`, `a && b` gets Logical's swap; a bare bool (`flag`,
    // `ctx.IsInList`, `M()`) gets nothing from the shipped set. The label is how the
    // measurement reads that overlap per sub-shape.
    private static string ConditionKind(ExpressionSyntax bare) => bare switch
    {
        PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression) => "negation",
        BinaryExpressionSyntax b when b.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression
            or SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression or SyntaxKind.ExclusiveOrExpression
            => "compound",
        BinaryExpressionSyntax b when b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
            or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
            or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression => "comparison",
        IsPatternExpressionSyntax => "pattern",
        BinaryExpressionSyntax b when b.IsKind(SyntaxKind.IsExpression) => "pattern",
        _ => "bare",
    };

    // Return-value family (#412) — replace the value a member returns with its type's
    // default, or negate it for bool: `return e` -> `return !(e)` / `return 0` / `return ""`
    // / `return null`. Kills only where a caller asserts the answer, which is the point: a
    // method whose result no test checks scored well because no operator offered a mutant AT
    // the result. Default-on, measured on five targets (docs/wayfinder/RETURN-VALUES.md):
    // per-file counts of every shipped category unchanged, and survival of covered about a
    // third of the shipped set's.
    //
    // A block `return e;` and an expression body `=> e` are the same site, so both visitors
    // hand the returned expression to ReturnValue, which decides everything else.
    public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
    {
        var rw = (ReturnStatementSyntax)base.VisitReturnStatement(node)!;
        return node.Expression is { } e && ReturnValue(e, rw.Expression!) is { } m
            ? rw.WithExpression(m)
            : rw;
    }

    public override SyntaxNode? VisitArrowExpressionClause(ArrowExpressionClauseSyntax node)
    {
        var rw = (ArrowExpressionClauseSyntax)base.VisitArrowExpressionClause(node)!;
        if (ReturnValue(node.Expression, rw.Expression) is { } m)
        {
            rw = rw.WithExpression(m);
        }

        // Tell the guard pass, which has no semantic model, whether this body is a value. It
        // turns a mutated body into a block and must choose `return e;` or `e;`, and syntax
        // alone cannot read an aliased task type (`using IntTask = Task<int>;`).
        return node.Parent is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax
            && _model.GetDeclaredSymbol(node.Parent) is IMethodSymbol fn
            ? rw.WithAdditionalAnnotations(GuardRewriter.ArrowReturns(
                !fn.ReturnsVoid && !(fn.IsAsync && fn.ReturnType is not INamedTypeSymbol { Arity: 1 })))
            : rw;
    }

    // An expression lambda's body is its returned value; ReturnedType decides which lambdas
    // qualify (those assigned to a member).
    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
    {
        var rw = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
        return node.ExpressionBody is { } body && ReturnValue(body, rw.ExpressionBody!) is { } m
            ? rw.WithExpressionBody(m)
            : rw;
    }

    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
    {
        var rw = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
        return node.ExpressionBody is { } body && ReturnValue(body, rw.ExpressionBody!) is { } m
            ? rw.WithExpressionBody(m)
            : rw;
    }

    // The schema for one returned expression, or null when the site is refused. The type
    // class comes from the DECLARED return type (the awaited T of an async Task<T> /
    // ValueTask<T>), because that is what the replacement has to convert to; the
    // expression's own type is checked too, so the ternary around it has a natural type.
    private ExpressionSyntax? ReturnValue(ExpressionSyntax e, ExpressionSyntax rw)
    {
        // A collection expression has no natural type, but a return is a target-typed slot,
        // so `(Sel(id)==id ? null : [x])` binds exactly as `return [x];` did.
        //
        // A preprocessor directive INSIDE the value (`o is int\n#if NET5_0_OR_GREATER\n or
        // Half\n#endif`) is refused: the schema writes the value twice for the negation,
        // and a repeated `#if` whose `#endif` stays on the `;` is CS1027 for the whole file
        // (Shouldly's Numerics.cs, reverted by the backstop on the first corpus pass).
        var info = _model.GetTypeInfo(e);
        if (!ExprMutable(e) || e.ContainsDirectives || _ignoredMethods.MatchesValue(e, _model) || ReturnedType(
                e) is not { } declared
            || (info.Type ?? (e is CollectionExpressionSyntax ? info.ConvertedType : null))
                is not { TypeKind: not TypeKind.Error } actual
            || !PlainConversion(e))
        {
            return null;
        }

        var admitsNull = declared.IsReferenceType && declared.TypeKind != TypeKind.Dynamic
            && declared.NullableAnnotation != NullableAnnotation.NotAnnotated && !IsTask(declared);

        // A constant in place of the value skips the value's evaluation, so an `out`
        // parameter the value assigns (`return Generate(out hash);`, `=> hash = …`) is
        // unassigned at the return: CS0177, reported on the statement and pinned by the
        // backstop on whatever schema encloses it (Cake.Core's PropertyAliasGenerator lost an
        // `if`'s Equality and Logical mutants that way on the second corpus pass). A local
        // has no such hazard: nothing after a return reads it. Asked last, because it is the
        // one region analysis per site.
        if (DefaultValue(e, rw, declared, actual, admitsNull, "return e -> return ") is not var (mut, sym, repl)
            || _model.AnalyzeDataFlow(e) is not { Succeeded: true } flow
            || flow.WrittenInside.Any(v => v is IParameterSymbol { RefKind: RefKind.Out }))
        {
            return null;
        }

        return Schemata(e, rw, "Return", new() { (mut, sym, repl) });
    }

    // The Return family's type table, shared with InitializerValue (#553): the value of
    // `declared` a slot of that type gets in place of `e`, or null where the family has none.
    // `!(e)` for bool, a typed zero for numbers, "" for string, and null where the caller
    // says the slot admits it. The value already being that default, or a shipped operator
    // already offering the same mutant, is refused here, once for both sites. `site` is the
    // Symbol's prefix ("return e -> return "), completed by the replacement's shape.
    private (ExpressionSyntax Mutant, string Symbol, string Replacement)? DefaultValue(
        ExpressionSyntax e, ExpressionSyntax rw, ITypeSymbol declared, ITypeSymbol actual, bool admitsNull,
        string site)
    {
        var bare = Unparenthesize(e);
        if (declared.SpecialType == SpecialType.System_Boolean)
        {
            // A call to a [DoesNotReturn] method never hands back a value, and the negation
            // still makes the call, so it can never run: an equivalent mutant. FlatSharp's
            // generated vectors return `FSThrow.NotMutable_DeserializedVector()` from every
            // mutating IList member, and the negation survived on each one. The constant
            // replacements below skip the call and its exception, so they stay killable.
            if (actual.SpecialType == SpecialType.System_Boolean && !NegationShipped(bare) && !DeclaresVariable(e)
                && !NeverReturns(bare))
            {
                return (PrefixUnaryExpression(
                    SyntaxKind.LogicalNotExpression,
                    ParenthesizedExpression(rw.WithoutTrivia())),
                    site + "!(e)", $"!({e})");
            }
        }
        else if (IsNumeric(declared))
        {
            if (IsNumeric(actual) && !IsConstantZero(e))
            {
                var zero = TypedZero(declared.SpecialType);
                return (ParseExpression(zero), site + "0", zero);
            }
        }
        else if (declared.SpecialType == SpecialType.System_String)
        {
            if (actual.SpecialType == SpecialType.System_String && !IsEmptyOrLiteralString(bare))
            {
                return (LiteralExpression(
                    SyntaxKind.StringLiteralExpression,
                    Literal("")), site + "\"\"", "\"\"");
            }
        }
        else if (admitsNull)
        {
            if (actual.IsReferenceType && actual.TypeKind != TypeKind.Dynamic
                && _model.GetConstantValue(e) is not { HasValue: true, Value: null })
            {
                return (LiteralExpression(SyntaxKind.NullLiteralExpression), site + "null", "null");
            }
        }

        return null;
    }

    // The value reaches the return type by identity, a reference or numeric widening, or as
    // a target-typed `new()` or collection expression (the return slot types those exactly
    // as before). Anything else is a TARGET-TYPED conversion the ternary would
    // break: `$"…"` returned as FormattableString / IFormattable has the natural type string
    // inside `(Sel(id)==id ? null : $"…")`, and string does not convert (CS0029). The same
    // goes for interpolated-string handlers and user-defined conversions.
    private bool PlainConversion(ExpressionSyntax e)
    {
        var c = _model.GetConversion(e);
        return c.IsIdentity || (c.IsImplicit && (c.IsReference || c.IsNumeric || c.IsObjectCreation || c.IsCollectionExpression) && !c.IsUserDefined);
    }

    // A null Task is a crash at the caller's await, not a returned value: the family mutates
    // the awaited value of an async method, never the task itself.
    private static bool IsTask(ITypeSymbol t) =>
        t.OriginalDefinition is INamedTypeSymbol
        {
            Name: "Task",
            ContainingNamespace:
            {
                Name: "Tasks",
                ContainingNamespace: { Name: "Threading", ContainingNamespace.Name: "System" }
            },
        };

    // The type a returned expression converts to, or null for a site the family refuses:
    // void, a bare async Task, a `ref` return, and lambdas / anonymous methods that are not
    // assigned to a member. A lambda's return type is the delegate's, which is often
    // inferred from the body itself (`Select(x => x.Length)`, `var f = () => 1`), so it is
    // not a contract a caller asserts against; a field, property or member assignment
    // declares the delegate type.
    private ITypeSymbol? ReturnedType(ExpressionSyntax e)
    {
        if (_model.GetEnclosingSymbol(e.SpanStart) is not IMethodSymbol
            {
                ReturnsVoid: false, ReturnsByRef: false, ReturnsByRefReadonly: false,
            } fn)
        {
            return null;
        }

        if (fn.MethodKind is MethodKind.LambdaMethod or MethodKind.AnonymousFunction
            && !(fn.DeclaringSyntaxReferences is [var decl] && AssignedToMember(decl.GetSyntax())))
        {
            return null;
        }

        // A constant hash keeps the Equals / GetHashCode contract, so `return 0` from an
        // override is observable only by a test that asserts a hash value: an equivalent.
        // Both of LunrCore's survivors on the first corpus pass were this.
        if (fn is { Name: nameof(GetHashCode), IsOverride: true, Parameters.Length: 0 })
        {
            return null;
        }

        if (!fn.IsAsync)
        {
            return fn.ReturnType;
        }

        return fn.ReturnType is INamedTypeSymbol { Arity: 1 } task ? task.TypeArguments[0] : null;
    }

    // `Func<int> F = () => …;` (a field), `Func<int> P { get; } = () => …;` (a property
    // initializer) and `_f = () => …;` (an assignment to a field or property).
    private bool AssignedToMember(SyntaxNode fn) => fn.Parent switch
    {
        EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax } => true,
        EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax } } => true,
        AssignmentExpressionSyntax a when a.Right == fn =>
            _model.GetSymbolInfo(a.Left).Symbol is IFieldSymbol or IPropertySymbol,
        _ => false,
    };

    private bool NeverReturns(ExpressionSyntax e) =>
        e is InvocationExpressionSyntax
        && _model.GetSymbolInfo(e).Symbol is IMethodSymbol method
        && HasCodeAnalysisAttribute(method, "DoesNotReturnAttribute");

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

    // Where a shipped operator already offers this exact negation, `!(e)` would be the same
    // mutant twice: a literal (Boolean flips it), `!x` (Unary gives `x`), `a == b` / `a != b`
    // (Equality), and a numeric comparison (Comparison's `<` -> `>=` is `!(a < b)`, except on
    // a floating-point NaN: a mutant only a NaN input can tell apart is a duplicate here).
    private bool NegationShipped(ExpressionSyntax bare) => bare switch
    {
        LiteralExpressionSyntax => true,
        PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.LogicalNotExpression) => true,
        BinaryExpressionSyntax b => BinaryCandidates(b).Category is "Equality" or "Comparison",
        _ => false,
    };

    // Each type compared with its own zero: a float or double through decimal would throw on
    // MaxValue / NaN / infinity (and a throw rolls the whole file back), and round 1e-40 to 0.
    private bool IsConstantZero(ExpressionSyntax e) =>
        _model.GetConstantValue(e) is { HasValue: true, Value: { } v } && v switch
        {
            float f => f == 0f,
            double d => d == 0d,
            decimal m => m == 0m,
            sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDecimal(v) == 0m,
            _ => false,
        };

    // Already "" (a constant, or string.Empty), or a string literal — the String operator
    // already blanks a literal, so `return ""` there would be its duplicate.
    private bool IsEmptyOrLiteralString(ExpressionSyntax bare) =>
        bare is LiteralExpressionSyntax
        || _model.GetConstantValue(bare) is { HasValue: true, Value: "" }
        || _model.GetSymbolInfo(bare).Symbol is IFieldSymbol
        {
            Name: "Empty",
            ContainingType.SpecialType: SpecialType.System_String
        };

    // A zero OF the declared type, so the ternary `(Sel(id)==id ? 0L : e)` has the type the
    // original had and no conversion question arises; the sub-int types have no suffix.
    private static string TypedZero(SpecialType t) => t switch
    {
        SpecialType.System_UInt32 => "0U",
        SpecialType.System_Int64 => "0L",
        SpecialType.System_UInt64 => "0UL",
        SpecialType.System_Single => "0F",
        SpecialType.System_Double => "0D",
        SpecialType.System_Decimal => "0M",
        SpecialType.System_Byte => "(byte)0",
        SpecialType.System_SByte => "(sbyte)0",
        SpecialType.System_Int16 => "(short)0",
        SpecialType.System_UInt16 => "(ushort)0",
        _ => "0",
    };

    // The then-branch is a bare throw/return, or a block holding exactly one — the two
    // spellings of the guard-clause idiom. A multi-statement block is a real branch body,
    // not a precondition, and is deliberately excluded. Same shape #354's counter measured
    // (experiments/E38_SiteHistogram, `Jump`), so what this emits is directly comparable to
    // its 11,088 sites.
    private static string? GuardJump(StatementSyntax s) =>
        (s is BlockSyntax { Statements.Count: 1 } b ? b.Statements[0] : s) switch
        {
            ThrowStatementSyntax => "throw",
            ReturnStatementSyntax => "return",
            _ => null,
        };

    // One of the first three statements of the enclosing method / accessor / local function
    // / lambda body — "guard position". Ported from the #354 counter so the emitted split
    // matches the measured one.
    private static bool InOpeningRun(StatementSyntax s)
    {
        if (s.Parent is not BlockSyntax block
            || block.Parent is not (BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
                or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
        {
            return false;
        }

        for (int i = 0; i < Math.Min(3, block.Statements.Count); i++)
        {
            if (block.Statements[i] == s)
            {
                return true;
            }
        }

        return false;
    }

    // ======================================================================
    //  Schemata builders
    // ======================================================================

    // Expression ternary chain with a distinct coverage id per mutant:
    //   (Sel(a)==a ? m1 : Sel(b)==b ? m2 : original)
    private ExpressionSyntax Schemata(SyntaxNode loc, ExpressionSyntax original, string category,
        List<(ExpressionSyntax mut, string sym, string repl)> mutants)
        => Schemata(loc, original, mutants.Select(m => (category, m.mut, m.sym, m.repl)).ToList());

    // The same chain with a category per mutant: Logical's & -> | and Bitwise's & -> ^ share one site.
    private ExpressionSyntax Schemata(SyntaxNode loc, ExpressionSyntax original,
        List<(string category, ExpressionSyntax mut, string sym, string repl)> mutants)
    {
        // A schema repeats the site once per arm. A directive inside the site (`a || b #if NET
        // || c #endif`, an operand split across #if/#else) would repeat with it and unbalance
        // the file (CS1027), and the backstop could only revert the whole file: CsvHelper's
        // CsvWriter.cs lost all 791 mutants that way. Leave such a site alone; the operands
        // inside it are separate sites and keep their own mutants.
        if (HasInnerDirective(original))
        {
            return original;
        }

        var (type, method) = Describe(loc);
        var ids = mutants.Select(_ => _nextId()).ToList();
        for (int i = 0; i < mutants.Count; i++)
        {
            Record(ids[i], loc, type, method, mutants[i].category, mutants[i].sym, mutants[i].repl);
        }

        ExpressionSyntax chain = ParenNoTrivia(original);
        for (int i = mutants.Count - 1; i >= 0; i--)
        {
            chain = ConditionalExpression(SelEq(ids[i]), ParenNoTrivia(Deschema(mutants[i].mut)), chain)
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
    // of n mutated operators doubles n times. Shouldly's IsRtlChar, eleven `c >= a && c <= b`
    // ranges joined by `||`, wove to 1.9 MB of IL that took 0.8 s to JIT on an idle box; each
    // fresh worker paid it inside a 1 s test budget and was hard-killed (E537). Rewrites that
    // are not schemata (the guards, the TimeProvider wrap) stay. No id changes: ids are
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

    // { if (Sel(id)==id) { mutated } else { original } }
    // The outer BLOCK is load-bearing: the schema replaces a bare statement, and when
    // that statement is the then-branch of a brace-less if/else, an unbraced `if`
    // replacement re-binds the original `else` to ITSELF (dangling else) — silently
    // changing INACTIVE behaviour (Brighter's SubscriberRegistry lost its else-branch
    // and dropped every second handler registration).
    private StatementSyntax StmtSwitch(ExpressionStatementSyntax loc, ExpressionStatementSyntax original,
        ExpressionStatementSyntax mutated, string category, string symbol, string replacement)
    {
        var (type, method) = Describe(loc);
        var id = _nextId();
        Record(id, loc, type, method, category, symbol, replacement);
        return Block(IfStatement(SelEq(id), Block(mutated.WithoutTrivia()))
            .WithElse(ElseClause(Block(original.WithoutTrivia())))).WithTriviaFrom(loc);
    }

    // { if (Sel(a)==a) { m1 } else { if (Sel(b)==b) { m2 } else { original } } } — several
    // mutants of one statement (x ^= y -> x &= y, x |= y). Nested blocks, not `else if`:
    // csc lexes the text, and a token-built `else if` prints as `elseif`.
    private StatementSyntax StmtSwitch(ExpressionStatementSyntax loc, ExpressionStatementSyntax original,
        string category, List<(ExpressionStatementSyntax mutated, string symbol, string replacement)> mutants)
    {
        var (type, method) = Describe(loc);
        var ids = mutants.Select(_ => _nextId()).ToList();
        for (int i = 0; i < mutants.Count; i++)
        {
            Record(ids[i], loc, type, method, category, mutants[i].symbol, mutants[i].replacement);
        }

        StatementSyntax chain = Block(original.WithoutTrivia());
        for (int i = mutants.Count - 1; i >= 0; i--)
        {
            chain = Block(IfStatement(SelEq(ids[i]), Block(mutants[i].mutated.WithoutTrivia()))
                .WithElse(ElseClause(chain)));
        }

        return chain.WithTriviaFrom(loc);
    }

    // { if (Sel(id)!=id) { statement } }   — statement runs UNLESS this mutant is active
    // (outer block for the same dangling-else reason as StmtSwitch). Typed on
    // StatementSyntax, not ExpressionStatementSyntax: BlockRemoval removes a void CALL and
    // guard removal (#357) removes a whole `if`, and the schema is the same either way.
    private StatementSyntax StmtGuard(StatementSyntax loc, StatementSyntax original,
        string category, string symbol)
    {
        var (type, method) = Describe(loc);
        var id = _nextId();
        Record(id, loc, type, method, category, symbol, ""); // "" = statement removed
        var cond = BinaryExpression(SyntaxKind.NotEqualsExpression, SelCall(id), NumLit(id));
        return Block(IfStatement(cond, Block(original.WithoutTrivia()))).WithTriviaFrom(loc);
    }

    private void Record(
        int id,
        SyntaxNode loc,
        string type,
        string method,
        string category,
        string symbol,
        string replacement)
    {
        var span = loc.GetLocation().GetLineSpan();
        var lineText = loc.SyntaxTree.GetText().Lines[span.StartLinePosition.Line].ToString();
        _catalog.Add(new Mutant(id, type, method, category, symbol, replacement, _file,
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1, lineText, _inDataTable,
            _staticInit.Covers(loc, _model), MemberHash(loc), Idiom(loc, category, replacement),
            LazyStaticInit.Covers(loc, _model, _staticInit)));
    }

    // The report groups a fluent overload's Return survivors (#575): `return this;`, or an extension method handing
    // back its receiver (`return rule;` in FluentValidation's DefaultValidatorOptions). Each `→ null` survives where
    // no test chains a call after that overload, so a fluent API yields one near-identical survivor per overload:
    // 17 of Stateless's 76 survivors and 22 of FluentValidation's 164. The value matches Mutato.MutantIdioms.
    // Only the `→ null` replacement: a receiver of a value type or string (`this int n` returning `n`) gets `0` or `""`,
    // an ordinary mutant the report shouldn't fold under "fluent return → null" (CodeRabbit).
    private string? Idiom(SyntaxNode loc, string category, string replacement)
    {
        if (category != "Return" || replacement != "null" || loc is not ExpressionSyntax e)
        {
            return null;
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

    private static ExpressionSyntax SelEq(int id) =>
        BinaryExpression(SyntaxKind.EqualsExpression, SelCall(id), NumLit(id));
    private static ExpressionSyntax SelCall(int id) =>
        InvocationExpression(ParseExpression("global::Mutato.MutantContext.Sel"),
            ArgumentList(SingletonSeparatedList(Argument(NumLit(id)))));
    private static LiteralExpressionSyntax NumLit(int v) => LiteralExpression(
        SyntaxKind.NumericLiteralExpression,
        Literal(v));
    private static ExpressionSyntax ParenNoTrivia(ExpressionSyntax e) => ParenthesizedExpression(e.WithoutTrivia());

    // ======================================================================
    //  Operator tables
    // ======================================================================

    private (string Category, List<SyntaxKind> Ops) BinaryCandidates(BinaryExpressionSyntax node)
    {
        switch (node.Kind())
        {
            // Valid for ANY type — exactly where the IL path went wrong (signed clt for
            // a reference !=). At source it is trivially safe.
            case SyntaxKind.EqualsExpression:
                return ("Equality", new() { SyntaxKind.NotEqualsExpression });
            case SyntaxKind.NotEqualsExpression:
                return ("Equality", new() { SyntaxKind.EqualsExpression });
            case SyntaxKind.LogicalAndExpression:
                return ("Logical", new() { SyntaxKind.LogicalOrExpression });
            case SyntaxKind.LogicalOrExpression:
                return ("Logical", new() { SyntaxKind.LogicalAndExpression });
            case SyntaxKind.BitwiseAndExpression:
                return (AndOrCategory(node), new() { SyntaxKind.BitwiseOrExpression });
            case SyntaxKind.BitwiseOrExpression:
                return (AndOrCategory(node), new() { SyntaxKind.BitwiseAndExpression });
        }

        // Arithmetic & relational require NUMERIC operands. Ask the model.
        var lt = _model.GetTypeInfo(node.Left).ConvertedType;
        var rt = _model.GetTypeInfo(node.Right).ConvertedType;
        if (!(IsNumeric(lt) && IsNumeric(rt)))
        {
            return ("", new());
        }

        return node.Kind() switch
        {
            SyntaxKind.AddExpression => ("Arithmetic", new() { SyntaxKind.SubtractExpression }),
            SyntaxKind.SubtractExpression => ("Arithmetic", new() { SyntaxKind.AddExpression }),
            SyntaxKind.MultiplyExpression => ("Arithmetic", new() { SyntaxKind.DivideExpression }),
            SyntaxKind.DivideExpression => ("Arithmetic", new() { SyntaxKind.MultiplyExpression }),
            SyntaxKind.ModuloExpression => ("Arithmetic", new() { SyntaxKind.MultiplyExpression }),
            // Relational: boundary shift + negation (Stryker-principled, symmetric).
            SyntaxKind.LessThanExpression => ("Comparison", new()
                {
                    SyntaxKind.LessThanOrEqualExpression,
                    SyntaxKind.GreaterThanOrEqualExpression
                }),
            SyntaxKind.LessThanOrEqualExpression => ("Comparison", new()
                {
                    SyntaxKind.LessThanExpression,
                    SyntaxKind.GreaterThanExpression
                }),
            SyntaxKind.GreaterThanExpression => ("Comparison", new()
                {
                    SyntaxKind.GreaterThanOrEqualExpression,
                    SyntaxKind.LessThanOrEqualExpression
                }),
            SyntaxKind.GreaterThanOrEqualExpression => ("Comparison", new()
                {
                    SyntaxKind.GreaterThanExpression,
                    SyntaxKind.LessThanExpression
                }),
            _ => ("", new())
        };
    }

    // & <-> | is the same swap on every operand type, but on integers and flags enums (nullable or not) it is a bit
    // operation, which the by-operator summary reports as Bitwise; on bools, and a user type's own operator, Logical.
    private string AndOrCategory(BinaryExpressionSyntax node)
    {
        if (_model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator })
        {
            return "Logical";
        }
        var t = _model.GetTypeInfo(node.Left).ConvertedType;
        if (t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            t = nullable.TypeArguments[0];
        }
        return IsIntegral(t) || t?.TypeKind == TypeKind.Enum ? "Bitwise" : "Logical";
    }

    // Bitwise (#417) on integral operands only: bool & / | / ^ are Logical's (it already swaps
    // & <-> | there), and enums and nullables are left out like the numeric rows leave them.
    // A shift's count is an int whatever the left operand is. `|` gains no `^`: integral `|`
    // packs disjoint bit fields (`tag | (n << 2)`, `(x >> 15) | (x << 17)`), where the two
    // agree, and on Snappier 10 of its 19 covered mutants survived, nearly all of them that
    // equivalent (E50). Logical's `|` -> `&` stays the site's mutant.
    private List<SyntaxKind> BitwiseCandidates(BinaryExpressionSyntax node)
    {
        var swaps = node.Kind() switch
        {
            SyntaxKind.LeftShiftExpression => new List<SyntaxKind> { SyntaxKind.RightShiftExpression },
            SyntaxKind.RightShiftExpression => new() { SyntaxKind.LeftShiftExpression },
            SyntaxKind.UnsignedRightShiftExpression => new() { SyntaxKind.LeftShiftExpression },
            SyntaxKind.ExclusiveOrExpression => new()
            {
                SyntaxKind.BitwiseAndExpression,
                SyntaxKind.BitwiseOrExpression
            },
            SyntaxKind.BitwiseAndExpression => new() { SyntaxKind.ExclusiveOrExpression },
            _ => new(),
        };
        if (swaps.Count == 0
            || !IsIntegral(_model.GetTypeInfo(node.Left).ConvertedType)
            || !IsIntegral(_model.GetTypeInfo(node.Right).ConvertedType))
        {
            return new();
        }

        return swaps;
    }

    private List<SyntaxKind> BitwiseCompound(AssignmentExpressionSyntax asn)
    {
        var swaps = asn.Kind() switch
        {
            SyntaxKind.ExclusiveOrAssignmentExpression =>
                new List<SyntaxKind> { SyntaxKind.AndAssignmentExpression, SyntaxKind.OrAssignmentExpression },
            SyntaxKind.LeftShiftAssignmentExpression => new() { SyntaxKind.RightShiftAssignmentExpression },
            SyntaxKind.RightShiftAssignmentExpression => new() { SyntaxKind.LeftShiftAssignmentExpression },
            SyntaxKind.UnsignedRightShiftAssignmentExpression => new() { SyntaxKind.LeftShiftAssignmentExpression },
            _ => new(),
        };
        // A variable the statement declares (`h ^= Read(out var v);`) would be scoped to each
        // switch arm's block, out of reach of the statements after it (CS0103).
        if (swaps.Count == 0 || DeclaresVariable(asn)
            || !IsIntegral(_model.GetTypeInfo(asn.Left).Type)
            || !IsIntegral(_model.GetTypeInfo(asn.Right).ConvertedType))
        {
            return new();
        }

        return swaps;
    }

    // The compound swap is syntax-only, so the SWAPPED operator must actually compile for
    // the operand types. `+=` is defined on string (concat) and delegates, but the swapped
    // `-=` is not → CS0019 (mutato's default-on CE source, #96). Arithmetic swaps therefore
    // require numeric operands on both sides, mirroring BinaryCandidates' semantic gate.
    // Bitwise `&=`/`|=` swap within one type domain (bool/integral), so they need no gate —
    // exactly as BinaryCandidates keeps `&`/`|` un-gated.
    private bool CompoundOperandsValid(AssignmentExpressionSyntax asn, SyntaxKind swapKind)
    {
        if (swapKind is SyntaxKind.AndAssignmentExpression or SyntaxKind.OrAssignmentExpression)
        {
            return true;
        }
        var lt = _model.GetTypeInfo(asn.Left).ConvertedType;
        var rt = _model.GetTypeInfo(asn.Right).ConvertedType;
        return IsNumeric(lt) && IsNumeric(rt);
    }

    private static SyntaxKind? CompoundSwap(SyntaxKind k) => k switch
    {
        SyntaxKind.AddAssignmentExpression => SyntaxKind.SubtractAssignmentExpression,
        SyntaxKind.SubtractAssignmentExpression => SyntaxKind.AddAssignmentExpression,
        SyntaxKind.MultiplyAssignmentExpression => SyntaxKind.DivideAssignmentExpression,
        SyntaxKind.DivideAssignmentExpression => SyntaxKind.MultiplyAssignmentExpression,
        SyntaxKind.ModuloAssignmentExpression => SyntaxKind.MultiplyAssignmentExpression,
        SyntaxKind.AndAssignmentExpression => SyntaxKind.OrAssignmentExpression,
        SyntaxKind.OrAssignmentExpression => SyntaxKind.AndAssignmentExpression,
        _ => null
    };
    private static string CompoundText(SyntaxKind k) => k switch
    {
        SyntaxKind.AddAssignmentExpression => "+=",
        SyntaxKind.SubtractAssignmentExpression => "-=",
        SyntaxKind.MultiplyAssignmentExpression => "*=",
        SyntaxKind.DivideAssignmentExpression => "/=",
        SyntaxKind.ModuloAssignmentExpression => "%=",
        SyntaxKind.AndAssignmentExpression => "&=",
        SyntaxKind.OrAssignmentExpression => "|=",
        SyntaxKind.ExclusiveOrAssignmentExpression => "^=",
        SyntaxKind.LeftShiftAssignmentExpression => "<<=",
        SyntaxKind.RightShiftAssignmentExpression => ">>=",
        SyntaxKind.UnsignedRightShiftAssignmentExpression => ">>>=",
        _ => "?"
    };
    private static SyntaxKind? UnarySwap(SyntaxKind k) => k switch
    {
        SyntaxKind.PostIncrementExpression => SyntaxKind.PostDecrementExpression,
        SyntaxKind.PostDecrementExpression => SyntaxKind.PostIncrementExpression,
        SyntaxKind.PreIncrementExpression => SyntaxKind.PreDecrementExpression,
        SyntaxKind.PreDecrementExpression => SyntaxKind.PreIncrementExpression,
        _ => null
    };

    // ======================================================================
    //  Guards & helpers
    // ======================================================================

    // A node is mutable if its declaring type matches the filter and it is not in a
    // context where a Sel()-schema is invalid (constant context / expression tree).
    private bool ExprMutable(SyntaxNode node) =>
        _typeMatches(Describe(node).Type) && !InConstantContext(node) && !InExpressionTree(node);

    // The bool literal is the sole argument to `.ConfigureAwait(<here>)` — an equivalent mutant.
    private static bool IsConfigureAwaitArgument(SyntaxNode node) =>
        node.Parent is ArgumentSyntax
        {
            Parent: ArgumentListSyntax
            {
                Arguments.Count: 1,
                Parent: InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" }
                }
            }
        };

    // The node, unparenthesised, is the whole condition of a while / do / for loop.
    private static bool IsLoopCondition(SyntaxNode node)
    {
        var n = node;
        while (n.Parent is ParenthesizedExpressionSyntax p)
        {
            n = p;
        }

        return n.Parent switch
        {
            WhileStatementSyntax w => w.Condition == n,
            DoStatementSyntax d => d.Condition == n,
            ForStatementSyntax f => f.Condition == n,
            _ => false,
        };
    }

    // The site writes a local or parameter declared outside it that is not definitely
    // assigned on entry: `M(out x)` is what assigns x. Making that write conditional
    // (BlockRemoval) or skippable (an && / || swap) leaves the next read CS0165, or an out
    // parameter CS0177 at the method's exit. Either lands outside every schema, where the
    // backstop can only revert the file. AssignmentRemovable's rule, for writes it does
    // not see; anything region analysis cannot answer is refused. The site itself counts:
    // a forced condition can BE the write (`bool b; if (b = flag) …`).
    private bool FirstAssignsOuterVariable(SyntaxNode site)
    {
        if (!site.DescendantNodesAndSelf().Any(d => d is ArgumentSyntax
                {
                    RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword
                }
                or AssignmentExpressionSyntax))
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
    // still holds only when the call ran. (Real-world: Humanizer's
    // TokenMapWordsToNumberConverter.cs, the two `== -> !=` mutants lost to the backstop.)
    private bool ValueDecidesAssignment(SyntaxNode site, ConditionalAccessExpressionSyntax? nonNull = null)
    {
        if (!site.DescendantNodes().Any(d => d is ArgumentSyntax
                {
                    RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword
                }
                or AssignmentExpressionSyntax))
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

    // A literal whose flip changes what its expression's value says about a conditional write:
    // `(b && M(out v)) == true` -> `== false` is true when M never ran, and so is
    // `x?.M(out v) ?? false` -> `?? true` when x is null. `x?.M(out v) == true` -> `== false`
    // is not: either comparison is false on null. Only when the `?.` access IS the other
    // operand: `(x?.M(out v) == true) == true` -> `== false` is true on null. The literal
    // stands for the whole constant around it (`(bool)true`, `!false`): the flip makes all of it
    // non-constant.
    private bool OperandOfValueDecidingSite(LiteralExpressionSyntax literal)
    {
        SyntaxNode n = literal;
        while (n.Parent is ExpressionSyntax p
               && (p is ParenthesizedExpressionSyntax || _model.GetConstantValue(p).HasValue))
        {
            n = p;
        }

        return n.Parent switch
        {
            BinaryExpressionSyntax b when b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression =>
                ValueDecidesAssignment(
                    b,
                    Unparenthesize(b.Left == n ? b.Right : b.Left) as ConditionalAccessExpressionSyntax),
            BinaryExpressionSyntax b => ValueDecidesAssignment(b),
            ConditionalExpressionSyntax c => ValueDecidesAssignment(c),
            _ => false,
        };
    }

    private static bool DeclaresVariable(SyntaxNode n) =>
        n.DescendantNodesAndSelf().Any(d => d is SingleVariableDesignationSyntax or DeclarationExpressionSyntax);

    // True if the node is inside a lambda converted to an expression tree
    // (Expression<TDelegate>) — injecting a Sel() call would corrupt query translation.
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
            // node, so the lambda branch above never catches it (G-99C, #99/#108). The LINQ
            // provider must TRANSLATE that tree, so an injected Sel() schema is a runtime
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
                    return true;
                // `goto case <const>;` requires a compile-time constant target — a Sel()
                // schema in that slot is CS0150 "constant value expected". The `case` label
                // above is CaseSwitchLabelSyntax; the goto-case form is a GotoStatementSyntax
                // the ancestor-walk otherwise never matches (#96/#97, G-96b/G-97).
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

    private static string OpText(SyntaxKind k) => k switch
    {
        SyntaxKind.AddExpression => "+",
        SyntaxKind.SubtractExpression => "-",
        SyntaxKind.MultiplyExpression => "*",
        SyntaxKind.DivideExpression => "/",
        SyntaxKind.ModuloExpression => "%",
        SyntaxKind.LessThanExpression => "<",
        SyntaxKind.GreaterThanExpression => ">",
        SyntaxKind.LessThanOrEqualExpression => "<=",
        SyntaxKind.GreaterThanOrEqualExpression => ">=",
        SyntaxKind.EqualsExpression => "==",
        SyntaxKind.NotEqualsExpression => "!=",
        SyntaxKind.LogicalAndExpression => "&&",
        SyntaxKind.LogicalOrExpression => "||",
        SyntaxKind.BitwiseAndExpression => "&",
        SyntaxKind.BitwiseOrExpression => "|",
        SyntaxKind.ExclusiveOrExpression => "^",
        SyntaxKind.LeftShiftExpression => "<<",
        SyntaxKind.RightShiftExpression => ">>",
        SyntaxKind.UnsignedRightShiftExpression => ">>>",
        _ => k.ToString()
    };

    private static string Trunc(string s) => s.Length <= 16 ? s : s[..16] + "…";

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
        // (Superpower's `IntegerInt64 { get; } = input => …`, #608): it keeps the member's own name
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
}

/// <summary>
/// Second pass — weaves the loop / recursion guards into the schemata-rewritten tree,
/// giving the source front-end parity with the retired IL weave's hazard hardening.
/// Runs AFTER <see cref="SchemataRewriter"/>: it keys off the <c>MutantContext.Sel(id)</c>
/// markers the schemata leaves behind, so a guard is only injected into a scope that
/// actually contains a mutation — matching the IL weave's "only woven methods" blast
/// radius (crucial: the loop budget must never fire on an un-mutated legitimate hot loop).
///
/// - Recursion guard: <c>MutantContext.GuardStack()</c> prepended at method entry — a
///   mutant that breaks a base case throws a catchable exception instead of overflowing
///   the stack and killing the warm host.
/// - Loop guard: each <c>for/foreach/while/do</c> gets a per-call counter and a
///   <c>MutantContext.LoopStep(++counter)</c> at the top of its body — a mutant that turns
///   the loop infinite (<c>i++</c>→<c>i--</c>, flipped condition) throws at the budget
///   rather than hanging until the orchestrator timeout.
///
/// Scope-precise: a member is only guarded when the mutation is in its OWN body (nested
/// lambdas / local functions are separate scopes, guarded when visited in their own right).
/// Note (parity gaps, backstopped by the orchestrator timeout): recursion guards are not
/// woven into lambdas (self-recursion via a captured delegate is exotic — lambdas still get
/// loop guards); goto-based loops have no loop syntax to wrap and rely on the timeout.
/// </summary>
// The injected runtime (MutantContext + the guard exceptions) is compiled INTO the
// target assembly, so its top-level types would otherwise land on the target's PUBLIC
// API surface — tripping public-API-approval / reflect-over-types convention tests
// (e.g. PublicApiGenerator, ApiApprover) that many libraries run. The instrumented code
// only ever calls the runtime from within the same assembly, and cross-copy state is
// shared through corlib-typed AppDomain cells (never a direct type reference), so the
// injected copy needs no more than assembly-internal visibility. Demote every top-level
// `public` type in the injected source to `internal`; members and nested types are left
// alone (an internal container already caps their effective accessibility). This runs
// only on the injected tree — the standalone Mutato.Runtime.dll stays public.
sealed class RuntimeVisibilityRewriter : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        if (node.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
        {
            var pub = node.Modifiers.FirstOrDefault(m => m.IsKind(SyntaxKind.PublicKeyword));
            if (pub != default)
            {
                var intl = Token(SyntaxKind.InternalKeyword)
                    .WithLeadingTrivia(pub.LeadingTrivia)
                    .WithTrailingTrivia(pub.TrailingTrivia);
                node = node.WithModifiers(node.Modifiers.Replace(pub, intl));
            }
        }

        return base.VisitClassDeclaration(node);
    }
}

sealed class GuardRewriter : CSharpSyntaxRewriter
{
    private int _seq;
    private int Next() => _seq++;

    // ---- Method-like scopes: recursion guard + loop guard ----------------

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var v = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(
                    ArrowToBlock(
                    arrow,
                    ValueReturning(node.ExpressionBody!, node.Modifiers, node.ReturnType),
                    v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
    {
        var v = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(
                    ArrowToBlock(
                    arrow,
                    ValueReturning(node.ExpressionBody!, node.Modifiers, node.ReturnType),
                    v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
    {
        var v = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning: false, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node)
    {
        var v = (OperatorDeclarationSyntax)base.VisitOperatorDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning: true, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node)
    {
        var v = (ConversionOperatorDeclarationSyntax)base.VisitConversionOperatorDeclaration(node)!;
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning: true, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node)
    {
        var v = (AccessorDeclarationSyntax)base.VisitAccessorDeclaration(node)!;
        // get returns the property value; set/init/add/remove are void.
        var valueReturning = node.Keyword.IsKind(SyntaxKind.GetKeyword);
        if (v.Body is { } b)
        {
            return HasOwnMutation(node.Body!) ? v.WithBody(GuardBlock(b, addStack: true)) : v;
        }

        if (v.ExpressionBody is { } arrow && HasOwnMutation(node.ExpressionBody!) && Blockable(
                node.ExpressionBody!,
                v.SemicolonToken))
        {
            return v.WithBody(ArrowToBlock(arrow, valueReturning, v.SemicolonToken))
                .WithExpressionBody(null).WithSemicolonToken(default);
        }

        return v;
    }

    // ---- Lambda scopes: loop guard only (block-bodied) -------------------

    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
    {
        var v = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
        return v.Block is { } b && HasOwnMutation(node.Block!) ? v.WithBlock(GuardBlock(b, addStack: false)) : v;
    }

    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
    {
        var v = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
        return v.Block is { } b && HasOwnMutation(node.Block!) ? v.WithBlock(GuardBlock(b, addStack: false)) : v;
    }

    public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
    {
        var v = (AnonymousMethodExpressionSyntax)base.VisitAnonymousMethodExpression(node)!;
        return v.Block is { } b && HasOwnMutation(node.Block!) ? v.WithBlock(GuardBlock(b, addStack: false)) : v;
    }

    // ---- Builders --------------------------------------------------------

    // Guard this scope's OWN loops (LoopWrapper stops at nested scopes, which were
    // already guarded by base.Visit), then optionally prepend the recursion guard.
    private BlockSyntax GuardBlock(BlockSyntax body, bool addStack)
    {
        var guarded = (BlockSyntax)new LoopWrapper(Next).Visit(body)!;
        if (addStack)
        {
            guarded = guarded.WithStatements(guarded.Statements.Insert(0, GuardStackStmt()));
        }

        return guarded;
    }

    // A `;` with directives in its LEADING trivia is shared by alternative declarations
    // (`#if A … => x #else … => y #endif ;`). Dropping it drops the `#else`/`#endif` (CS1027),
    // so such a member keeps its arrow body: its mutants still run, without the recursion
    // guard, which is hardening rather than correctness. The same goes for a directive inside
    // the arrow clause: the conversion drops the `=>` token and resets the expression's leading
    // trivia, so an `#endif` closing an `#if` around the constraint clause (CsvHelper's CsvRow)
    // or an `#if` splitting the body (CsvValue's `=> #if NET false; #else … #endif`) was lost,
    // and the backstop reverted the whole file.
    private static bool Blockable(ArrowExpressionClauseSyntax arrow, SyntaxToken semicolon) =>
        !semicolon.LeadingTrivia.Any(t => t.IsDirective) && !arrow.DescendantTrivia().Any(t => t.IsDirective);

    // The `;` the conversion drops carries the line's trailing newline. Without it on the
    // block's `}`, a directive that follows the member (`#endif` closing an `#if NET`
    // around it) lands mid-line: CS1040, a whole-file revert (OpenTelemetry's
    // BaggagePropagator, once the Return operator put a mutant in nearly every expression body).
    private static BlockSyntax ArrowToBlock(
        ArrowExpressionClauseSyntax arrow,
        bool valueReturning,
        SyntaxToken semicolon)
    {
        // `=> throw e` is valid for any return type; it becomes a throw STATEMENT, not
        // `return throw e` (which is illegal). A leading space keeps `return`/`throw`
        // from fusing with the expression (the tree is rendered verbatim, not normalized).
        var sp = SyntaxFactory.Space;
        StatementSyntax body = arrow.Expression is ThrowExpressionSyntax te
            ? SyntaxFactory.ThrowStatement(te.Expression.WithLeadingTrivia(sp))
            : valueReturning
                ? SyntaxFactory.ReturnStatement(arrow.Expression.WithLeadingTrivia(sp))
                : SyntaxFactory.ExpressionStatement(arrow.Expression);
        return SyntaxFactory.Block(GuardStackStmt(), body)
            .WithCloseBraceToken(
                SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithTrailingTrivia(semicolon.TrailingTrivia));
    }

    // Trailing newline is REQUIRED: an injected statement inserted before one whose
    // leading trivia begins with a preprocessor directive (`#if`, `#region`) would
    // otherwise fuse `GuardStack();#if …` onto one line — invalid (CS1040/CS1028).
    private static StatementSyntax GuardStackStmt() =>
        SyntaxFactory.ParseStatement("global::Mutato.MutantContext.GuardStack();")
            .WithTrailingTrivia(SyntaxFactory.LineFeed);

    // Set by SchemataRewriter from the semantic model on a method's or local function's
    // arrow body: whether it returns a value. Preferred to the syntactic guess below, which
    // cannot see through a type alias.
    private const string ArrowReturnsKind = "mutato.arrow-returns-value";

    public static SyntaxAnnotation ArrowReturns(bool value) => new(ArrowReturnsKind, value ? "1" : "0");

    private static bool ValueReturning(
        ArrowExpressionClauseSyntax arrow,
        SyntaxTokenList modifiers,
        TypeSyntax returnType) =>
        arrow.GetAnnotations(ArrowReturnsKind).FirstOrDefault() is { } a
            ? a.Data == "1"
            : ValueReturning(modifiers, returnType);

    // Async Task/ValueTask (non-generic) carries no value; async Task<T>/ValueTask<T> does.
    // Otherwise a member is value-returning unless its return type is the void keyword.
    private static bool ValueReturning(SyntaxTokenList modifiers, TypeSyntax returnType)
    {
        if (modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            // The return type may be qualified (System.Threading.Tasks.Task<T>) or
            // alias-qualified (global::...Task<T>) — unwrap to the trailing name so
            // async Task<T>/ValueTask<T> is still recognised as value-returning.
            var name = returnType switch
            {
                QualifiedNameSyntax q => q.Right,
                AliasQualifiedNameSyntax aq => aq.Name,
                SimpleNameSyntax s => s,
                _ => null,
            };
            return name is GenericNameSyntax g && g.Identifier.Text is "Task" or "ValueTask";
        }
        return !(returnType is PredefinedTypeSyntax p && p.Keyword.IsKind(SyntaxKind.VoidKeyword));
    }

    // A mutation is "own" if a Sel() marker sits in this scope's body but NOT inside a
    // nested lambda / local function (those are separate scopes with their own guards).
    private static bool HasOwnMutation(SyntaxNode scopeBody)
    {
        foreach (var child in scopeBody.ChildNodes())
        {
            if (Descend(child))
            {
                return true;
            }
        }

        return false;

        static bool Descend(SyntaxNode n)
        {
            if (LoopWrapper.IsNestedScope(n))
            {
                return false;
            }

            if (LoopWrapper.IsSelCall(n))
            {
                return true;
            }

            foreach (var child in n.ChildNodes())
            {
                if (Descend(child))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// EXPERIMENTAL, env-gated only (<c>MUTATO_WRAP_TIMEPROVIDER=1</c> + <c>MUTATO_TESTING</c>);
/// no CLI surface. TimeProvider auto-wrap: routes any value that FLOWS INTO a
/// <c>TimeProvider</c> slot through <c>Mutato.MutationTimeGuard.Wrap</c>, installing the guard
/// WITHOUT editing the test source — for suites that cannot take the intended opt-in path
/// (the test project referencing Mutato.Testing and wiring its own hooks, which is the
/// supported model and what the Polly validation uses).
///
/// KEY: it wraps only where an IMPLICIT UPCAST to TimeProvider happens — a subtype flowing into
/// a TimeProvider-typed assignment / initializer / argument / return. It does NOT touch
/// <c>var f = new FakeTimeProvider()</c> (no upcast), so the test keeps its concretely-typed
/// handle for control calls like <c>f.Advance(...)</c>; only the value handed to the code under
/// test is guarded. Runs against the semantic model (knows the real types); the runtime it calls
/// into stays TimeProvider-free (it just receives a size via <c>MutantContext.DeclareOperationSize</c>).
/// </summary>
sealed class TimeProviderWrapper : CSharpSyntaxRewriter
{
    private readonly SemanticModel _model;
    public int Count
    {
        get; private set;
    }

    public TimeProviderWrapper(SemanticModel model) => _model = model;

    public override SyntaxNode? Visit(SyntaxNode? node)
    {
        if (node is ExpressionSyntax e && ShouldWrap(e))
        {
            var inner = (ExpressionSyntax)base.Visit(e)!; // process children first
            Count++;
            return WrapCall(inner.WithoutTrivia()).WithTriviaFrom(e);
        }
        return base.Visit(node);
    }

    private bool ShouldWrap(ExpressionSyntax e)
    {
        // Only value-producing forms that plausibly sit at an upcast site.
        switch (e.Kind())
        {
            case SyntaxKind.ObjectCreationExpression:
            case SyntaxKind.IdentifierName:
            case SyntaxKind.InvocationExpression:
            case SyntaxKind.SimpleMemberAccessExpression:
            case SyntaxKind.ConditionalExpression:
            case SyntaxKind.CoalesceExpression:
                break;
            default:
                return false;
        }
        var ti = _model.GetTypeInfo(e);
        var t = ti.Type;
        var ct = ti.ConvertedType;
        if (t is null || ct is null)
        {
            return false;
        }

        if (t.TypeKind == TypeKind.Error || ct.TypeKind == TypeKind.Error)
        {
            return false;
        }

        if (!IsTimeProvider(ct))
        {
            return false; // target slot is TimeProvider
        }

        if (SymbolEqualityComparer.Default.Equals(t, ct))
        {
            return false; // must be a REAL upcast
        }

        if (!InheritsTimeProvider(t))
        {
            return false; // value is a TimeProvider subtype
        }

        if (t.Name == "GuardedTimeProvider")
        {
            return false; // never wrap our own
        }

        if (e is InvocationExpressionSyntax inv &&
            inv.Expression.ToString().EndsWith("MutationTimeGuard.Wrap", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    // Annotation-insensitive: a nullable slot (`TimeProvider?` — ubiquitous in real
    // test helpers, e.g. Polly's `CreateSut(TimeProvider? tp = null)`) must match too,
    // and ToDisplayString() would render it as "System.TimeProvider?".
    private static bool IsTimeProvider(ITypeSymbol t) =>
        t is INamedTypeSymbol
        {
            Name: "TimeProvider", ContainingType: null,
            ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
        };
    private static bool InheritsTimeProvider(ITypeSymbol t)
    {
        for (ITypeSymbol? b = t; b is not null; b = b.BaseType)
        {
            if (IsTimeProvider(b))
            {
                return true;
            }
        }

        return false;
    }
    private static ExpressionSyntax WrapCall(ExpressionSyntax inner) =>
        InvocationExpression(ParseExpression("global::Mutato.MutationTimeGuard.Wrap"),
            ArgumentList(SingletonSeparatedList(Argument(inner))));
}

/// <summary>
/// Wraps every loop in a scope with an iteration guard: <c>{ long __c = 0; LOOP }</c> where
/// the loop body is prefixed with <c>MutantContext.LoopStep(++__c)</c>. Wrapping in a block
/// keeps it valid in any statement position (e.g. a brace-less <c>if</c> body) and scopes the
/// counter. Does not descend into nested lambdas / local functions — those are guarded as
/// their own scopes by <see cref="GuardRewriter"/>.
/// </summary>
sealed class LoopWrapper : CSharpSyntaxRewriter
{
    private readonly Func<int> _next;
    public LoopWrapper(Func<int> next) => _next = next;

    // Stop at nested scopes (guarded separately).
    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
    public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
    public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
    public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;

    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        var v = (ForStatementSyntax)base.VisitForStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        var v = (ForEachStatementSyntax)base.VisitForEachStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
    {
        var v = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        var v = (WhileStatementSyntax)base.VisitWhileStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }
    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        var v = (DoStatementSyntax)base.VisitDoStatement(node)!;
        return Wrap(node, v.Statement, nb => v.WithStatement(nb));
    }

    private StatementSyntax Wrap(
        SyntaxNode original,
        StatementSyntax body,
        Func<StatementSyntax, StatementSyntax> withBody)
    {
        var name = "__mut_loop_" + _next();
        // Trailing newlines: see GuardStackStmt — avoid fusing with a following directive.
        var step = SyntaxFactory.ParseStatement($"global::Mutato.MutantContext.LoopStep(++{name});")
            .WithTrailingTrivia(SyntaxFactory.LineFeed);

        var newBody = body is BlockSyntax blk
            ? blk.WithStatements(blk.Statements.Insert(0, step))
            // A brace-less empty body (`for (…) ;`) is fully replaced by the guard call —
            // re-emitting the bare `;` would leave a redundant empty statement that style
            // analyzers reject (e.g. Meziantou MA0037) and fail the build under WarningsAsErrors.
            : body is EmptyStatementSyntax
                ? SyntaxFactory.Block(step)
                : SyntaxFactory.Block(step, body);

        var decl = SyntaxFactory.ParseStatement($"long {name} = 0;")
            .WithTrailingTrivia(SyntaxFactory.LineFeed);

        // The guard block takes over the loop's trivia, so the loop must give it up: a
        // directive in it (the #endif closing a region just above the loop) emitted twice
        // leaves an unmatched directive, CS1028, and the backstop reverts the whole file.
        var loop = withBody(newBody).WithoutLeadingTrivia().WithoutTrailingTrivia();
        return SyntaxFactory.Block(decl, loop).WithTriviaFrom(original);
    }

    public static bool IsNestedScope(SyntaxNode n) =>
        n is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax;

    public static bool IsSelCall(SyntaxNode n) =>
        n is InvocationExpressionSyntax inv &&
        inv.Expression.ToString().EndsWith("MutantContext.Sel", StringComparison.Ordinal);
}

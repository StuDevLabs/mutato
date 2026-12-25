using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

sealed partial class SchemataRewriter
{
    // ======================================================================
    //  Static data tables — see docs/DATA-TABLE-MUTANTS.md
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

    // `string[] x = { … }`: the same table with the `new string[]` left out. The bare initializer is no expression of
    // its own, so a ternary can't hold it: both arms spell the array out.
    public override SyntaxNode? VisitInitializerExpression(InitializerExpressionSyntax node)
    {
        if (node.Parent is EqualsValueClauseSyntax && IsDataTable(node, node.Expressions, out int n)
            && ElidedArrayType(node) is { } type)
        {
            ExpressionSyntax Spelled(InitializerExpressionSyntax init) =>
                ArrayCreationExpression(
                        Token(SyntaxKind.NewKeyword).WithTrailingTrivia(Space),
                        type.WithTrailingTrivia(Space),
                        init.WithoutLeadingTrivia())
                    .WithLeadingTrivia(node.GetLeadingTrivia());

            return EmitDataTable(node, n,
                () => Spelled(node.WithExpressions(SingletonSeparatedList(node.Expressions[0]))),
                () => Spelled((InitializerExpressionSyntax)base.VisitInitializerExpression(node)!),
                Spelled(node));
        }
        return base.VisitInitializerExpression(node);
    }

    // The type a bare array initializer takes from its field or property, as `new` spells it: `string[]? x` is a
    // `new string[]`. A name for an array type (`using Words = string[];`) can't be created by that name, and a type
    // split across #if can't be repeated in a second arm, so those are spelled from the symbol.
    private ArrayTypeSyntax? ElidedArrayType(InitializerExpressionSyntax node)
    {
        var declared = node.Parent!.Parent switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax d } => d.Type,
            PropertyDeclarationSyntax p => p.Type,
            _ => null,
        };
        if (declared is NullableTypeSyntax nullable)
        {
            declared = nullable.ElementType;
        }

        return declared switch
        {
            null => null,
            ArrayTypeSyntax { ContainsDirectives: false } array => array.WithoutTrivia(),
            _ => _model.GetTypeInfo(declared).Type is IArrayTypeSymbol symbol
                ? ParseTypeName(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)) as ArrayTypeSyntax
                : null,
        };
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
    // `untouched` is the table as the "off" arm spells it, when that isn't the node itself.
    private SyntaxNode EmitDataTable(ExpressionSyntax node, int count,
        Func<ExpressionSyntax> reduce, Func<ExpressionSyntax> baseVisit, ExpressionSyntax? untouched = null)
    {
        var sym = $"data table ({count} entries) -> (1 entry)";
        return EmitCollapsed(node, baseVisit, new() { (reduce(), sym, sym) }, untouched);
    }

    // The collapse mutants of a table (a collection here, a range chain in RangeTables.cs), around
    // either the untouched table or, under --data-detail, its Data-tagged per-element mutants.
    private SyntaxNode EmitCollapsed(ExpressionSyntax node, Func<ExpressionSyntax> baseVisit,
        List<(ExpressionSyntax mut, string sym, string repl)> collapse, ExpressionSyntax? untouched = null)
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
            original = untouched ?? node;
        }

        return Schemata(node, original, "DataTable", collapse);
    }

    // A single static-data-table entry counts as immutable DATA when it is a literal, a
    // unary-signed literal, a constant expression, an object creation or tuple whose arguments and initializer
    // values are themselves data (new("string", format: "date"), new(), ("AElig", 0xC6, null)), or a dictionary/indexer entry
    // `[key] = value` whose VALUE is data (the key is table structure, not mutated content).
    // So lookup tables of small record/struct values collapse too, not just tables of
    // bare literals — a static `Dictionary<K, V>` of `new(...)` entries is data, not logic.
    private bool IsDataEntry(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax => true, // string / numeric / bool / char / null
        // string.Empty is "" spelled as a field: data wherever "" is.
        MemberAccessExpressionSyntax ma when IsStringEmpty(ma) => true,
        PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax } u when u.IsKind(
            SyntaxKind.UnaryMinusExpression) || u.IsKind(SyntaxKind.UnaryPlusExpression) => true,
        // A tuple of data (`("AElig", 0xC6, null)`) is the same record as `new Entry("AElig", 0xC6, null)`.
        TupleExpressionSyntax t => t.Arguments.All(a => IsDataEntry(a.Expression)),
        // `[key] = value` dictionary/indexer initializer (ImplicitElementAccess LHS). Property
        // initializers (`Prop = x`, an IdentifierName LHS) are deliberately NOT matched.
        // A value that names a member (a reference, an enum member, a const, a constant collection)
        // also needs data keys: a computed key (`[prefix + "a"] = Kind.A`) is logic the collapse
        // would hide. Data spelled without a name keeps accepting any key.
        AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax lhs } a =>
            (IsDataEntry(a.Right) && NamesNoMember(a.Right))
            || (IsDataValue(a.Right) && lhs.ArgumentList.Arguments.All(k => IsDataEntry(k.Expression))),
        // `{ key, value }` Add-style entry (new Dictionary<K, V> { { "a", "b" }, … }, or any
        // collection type with a multi-argument Add): data when the key is and every value is.
        InitializerExpressionSyntax c when c.IsKind(SyntaxKind.ComplexElementInitializerExpression) =>
            c.Expressions.Count > 0 && IsDataEntry(c.Expressions[0]) && c.Expressions.Skip(1).All(IsDataValue),
        // new(...) / new T(...) { ... } — every constructor argument and initializer value is data.
        BaseObjectCreationExpressionSyntax oc =>
            (oc.ArgumentList is null || oc.ArgumentList.Arguments.All(a => IsDataEntry(a.Expression)))
            && (oc.Initializer is null || oc.Initializer.Expressions.All(IsDataEntry)),
        // Anything else the compiler folds to a constant is a literal spelled as an expression: enum flags
        // OR-ed together, a shifted or negated const, an enum member. It holds no logic a test of the table could reach other than the value
        // itself; an entry that reads a static readonly field is not constant and keeps its per-entry mutants.
        _ => _model.GetConstantValue(e).HasValue,
    };

    // Literals, string.Empty, and creations, casts and tuples of those: the only names in it are types
    // (`new Entry(...)`, `(Kind)0`, `default(Kind)`) or an argument's name (`format: "date"`).
    private bool NamesNoMember(ExpressionSyntax value) => !value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Any(n => n.Parent is not NameColonSyntax
                && !(n.Parent is MemberAccessExpressionSyntax ma && IsStringEmpty(ma))
                && _model.GetSymbolInfo(n).Symbol is not (ITypeSymbol or INamespaceSymbol));

    // The VALUE of a keyed entry (`[key] = value`, or an Add-style entry after its key) is data
    // when it is data, or a plain reference to a static member or static method
    // (`{ "az", Singular }`). Such an entry holds no logic of its own; the member
    // it names keeps its own mutants. A reference is a bare name or a dotted chain of names, with
    // no call, index or `?.` in it. Locals, parameters and instance state are runtime values, not
    // data, so a table naming them keeps its per-key mutants. A constant collection of such values
    // (`["flex"] = [PropertyId.FlexGrow, PropertyId.FlexShrink, PropertyId.FlexBasis]`)
    // is data too: a collection expression or an unsized array creation whose every element is a
    // datum or a static reference (an enum member, a const). It is not itself a table entry: a
    // collection of collections stays per-element.
    private bool IsDataValue(ExpressionSyntax e) => IsDataEntry(e) || IsStaticReference(e) || IsConstantCollection(e);

    private bool IsConstantCollection(ExpressionSyntax e) => e switch
    {
        CollectionExpressionSyntax c => c.Elements.All(
            x => x is ExpressionElementSyntax ee && IsElementValue(ee.Expression)),
        ImplicitArrayCreationExpressionSyntax a => a.Initializer.Expressions.All(IsElementValue),
        // A size beside an initializer must be a constant (CS0150), so it holds no logic either.
        ArrayCreationExpressionSyntax { Initializer: { } init } => init.Expressions.All(IsElementValue),
        _ => false,
    };

    private bool IsElementValue(ExpressionSyntax e) => IsDataEntry(e) || IsStaticReference(e);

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
    //   (a) a field or auto-property initializer: static (the classic reference table — its
    //       initializer runs in the .cctor, so these are the expensive cold mutants) or instance
    //       (it runs once per instance, but its entries are the same reference data), OR
    //   (b) a collection the author DECLARED immutable by target type (ReadOnlySpan<T>,
    //       IReadOnlyList<T>, ImmutableArray<T>, FrozenSet<T>, …) — "effectively immutable"
    //       by construction, so it can't be an accumulator/buffer, wherever it lives.
    //   (c) a table factory: the collection is the whole body of a member that returns it, its only
    //       statement `return <table>;` or its expression body `=> <table>`. The member is the
    //       table spelled as a call, so its entries are as much data as a static initializer's.
    // A bare `int[]`/`List<T>` local that merely HAPPENS never to be mutated is NOT covered:
    // proving that needs whole-method flow analysis, and mutable-typed locals are a weaker
    // proxy for reference data (more likely an algorithm table whose entries are tested).
    // Gated by the same type filter as ordinary mutations (ExprMutable): a data-table
    // collapse is still a mutant in its enclosing type, so a --filter run must not emit
    // tables from unrelated types (they inflate the cold .cctor phase and pollute survivors).
    private bool IsDataContext(SyntaxNode node) =>
        _typeMatches(Describe(node).Type)
        && (InDataMemberInitializer(node) || IsReadOnlyCollectionTarget(node) || IsTableFactoryBody(node));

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

    // The literal's directly-enclosing symbol is a field or property: it sits in that member's
    // initializer, static (run in the .cctor) or instance (run by each constructor). A getter body
    // resolves to its accessor method, and lazy forms (a lambda in the initializer) to the lambda,
    // so both are correctly excluded; so is a constructor body.
    private bool InDataMemberInitializer(SyntaxNode node) =>
        _model.GetEnclosingSymbol(node.SpanStart) is IFieldSymbol or IPropertySymbol;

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
}

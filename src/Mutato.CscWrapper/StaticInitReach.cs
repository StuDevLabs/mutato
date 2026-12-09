using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
/// The functions of one compilation that only ever run inside type initialization: reachable
/// from a static field/property initializer or a static constructor, and from nowhere else,
/// transitively. Like the initializer itself, such a function runs once per process, before any
/// warm mutant is active, so a warm lane can never execute its mutants and they would come back
/// as false Survived. Their mutants are routed cold, like the <c>.cctor</c>
/// mutants the rewriter already names by syntax. The value factory of a <c>System.Lazy</c> built
/// during type initialization counts as a root too: it runs once per process, on the first
/// <c>Value</c>, so a function only it calls has the same blind spot (LazyStaticInit).
/// <para>
/// Conservative by construction, because a miss only costs a recheck while a false hit costs a
/// full-suite cold run. A function qualifies only when it is private (or a local function), not
/// virtual and not an interface implementation, carries no attributes, is not a pattern-bound
/// name (<c>GetEnumerator</c>, <c>Add</c>, …), is never named by a string literal (reflection),
/// and EVERY reference to it is a direct call from a static initializer or from another function
/// that qualifies. A method group, a <c>nameof</c>, a lambda that may outlive the call, or a
/// single caller in instance code leaves it warm. Lambdas count as part of their enclosing
/// function only when they run during it (<see cref="RunsOnTheSpot"/>): invoked where they are
/// written, or passed to an eager <c>System.Linq</c>/frozen/immutable materializer
/// (<c>ToDictionary</c>, <c>ToArray</c>, …), directly or through a chain of lazy <c>System.Linq</c>
/// operators it drains, which invokes them during the call and keeps no reference.
/// </para>
/// <para>
/// The same rule names code by where it runs (<see cref="RunsDuringTypeInit"/>): the rewriter
/// calls a site <c>.cctor</c> only when it is part of type initialization. A lambda that escapes a
/// static initializer (<c>IntegerInt64 { get; } = input => …</c>) runs at call
/// time, every time, and is scored warm like any method body.
/// </para>
/// </summary>
sealed class StaticInitReach
{
    public static readonly StaticInitReach None = new(new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));

    private readonly HashSet<IMethodSymbol> _only;

    private StaticInitReach(HashSet<IMethodSymbol> only) => _only = only;

    public int Count => _only.Count;

    /// <summary>True when the code at <paramref name="node"/> runs only during type
    /// initialization because its enclosing function is one of the set. Code that is itself part
    /// of an initializer or static constructor (<see cref="RunsDuringTypeInit"/>) is NOT reported
    /// here: the rewriter names it <c>.cctor</c>.</summary>
    public bool Covers(SyntaxNode node, SemanticModel model) =>
        _only.Count > 0 && Context(node, model) is { Function: { } f } && _only.Contains(f);

    /// <summary>True when the code at <paramref name="node"/> runs as part of a static field or
    /// property initializer or a static constructor: written there, outside any function, or in a
    /// lambda that runs on the spot (<see cref="RunsOnTheSpot"/>). A lambda or local function the
    /// initializer only builds runs whenever it is called, so its code is not included.</summary>
    public static bool RunsDuringTypeInit(SyntaxNode node, SemanticModel model) => Context(node, model).Root;

    // Names a runtime or the compiler binds by pattern rather than by an identifier we can see.
    private static readonly HashSet<string> PatternNames = new(StringComparer.Ordinal)
    {
        "Main",
        "GetEnumerator",
        "GetAsyncEnumerator",
        "MoveNext",
        "MoveNextAsync",
        "Current",
        "Add",
        "Deconstruct",
        "Dispose",
        "DisposeAsync",
        "GetAwaiter",
        "GetResult",
        "IsCompleted",
        "OnCompleted",
        "UnsafeOnCompleted",
        "Slice",
        "GetPinnableReference",
        "ToString",
        "Equals",
        "GetHashCode",
        "Finalize",
        "PrintMembers",
    };

    // Materializers that invoke a delegate argument only during their own call and keep no
    // reference to it. Lazy operators (Select, Where, …) are deliberately absent: their
    // lambdas run whenever the result is enumerated, which may be long after initialization.
    private static readonly HashSet<string> EagerMethods = new(StringComparer.Ordinal)
    {
        "ToArray",
        "ToList",
        "ToDictionary",
        "ToHashSet",
        "ToLookup",
        "ToFrozenDictionary",
        "ToFrozenSet",
        "ToImmutableArray",
        "ToImmutableList",
        "ToImmutableDictionary",
        "ToImmutableHashSet",
        "ToImmutableSortedDictionary",
        "ToImmutableSortedSet",
        "Any",
        "All",
        "Count",
        "LongCount",
        "First",
        "FirstOrDefault",
        "Last",
        "LastOrDefault",
        "Single",
        "SingleOrDefault",
        "Sum",
        "Min",
        "Max",
        "MinBy",
        "MaxBy",
        "Average",
        "Aggregate",
    };

    private static readonly HashSet<string> EagerContainers = new(StringComparer.Ordinal)
    {
        "System.Linq.Enumerable",
        "System.Collections.Frozen.FrozenDictionary",
        "System.Collections.Frozen.FrozenSet",
        "System.Collections.Immutable.ImmutableArray",
        "System.Collections.Immutable.ImmutableList",
        "System.Collections.Immutable.ImmutableDictionary",
        "System.Collections.Immutable.ImmutableHashSet",
        "System.Collections.Immutable.ImmutableSortedDictionary",
        "System.Collections.Immutable.ImmutableSortedSet",
    };

    /// <summary>Where a piece of code runs: inside type initialization (<c>Root</c>), inside a static
    /// <c>Lazy</c> factory (<c>Once</c>: once per process, but after initialization), inside a known
    /// function, or somewhere we cannot vouch for (all unset).</summary>
    private readonly record struct Ctx(bool Root, IMethodSymbol? Function, bool Once = false)
    {
        /// <summary>Runs once per process, so a function only it calls qualifies.</summary>
        public bool Seed => Root || Once;
    }

    private static readonly Ctx Unknown = new(false, null);

    private sealed class ReferencePassResult
    {
        public readonly Dictionary<IMethodSymbol, List<Ctx>> Callers = new(SymbolEqualityComparer.Default);
        public readonly HashSet<IMethodSymbol> Escaped = new(SymbolEqualityComparer.Default);
        public readonly HashSet<string> Spelled = new(StringComparer.Ordinal);
    }

    public static StaticInitReach Compute(
        CSharpCompilation comp,
        IReadOnlySet<SyntaxTree>? scopeTrees = null,
        ConcurrentDictionary<SyntaxTree, SemanticModel>? modelCache = null)
    {
        var models = modelCache ?? new ConcurrentDictionary<SyntaxTree, SemanticModel>();

        SemanticModel ModelOf(SyntaxTree t) =>
            models.GetOrAdd(t, static (tree, c) => c.GetSemanticModel(tree), comp);

        List<IMethodSymbol> CollectFromTree(SyntaxTree tree)
        {
            var found = new List<IMethodSymbol>();
            SemanticModel? model = null;
            foreach (var decl in tree.GetRoot().DescendantNodes())
            {
                switch (decl)
                {
                    case LocalFunctionStatementSyntax:
                        model ??= ModelOf(tree);
                        if (model.GetDeclaredSymbol(decl) is IMethodSymbol lf && Eligible(lf))
                        {
                            found.Add(lf);
                        }
                        break;
                    case MethodDeclarationSyntax md when MaybeEligibleMethod(md):
                        model ??= ModelOf(tree);
                        if (model.GetDeclaredSymbol(md) is IMethodSymbol m && Eligible(m))
                        {
                            found.Add(m);
                        }
                        break;
                    case PropertyDeclarationSyntax p when MaybeEligibleProperty(p):
                        model ??= ModelOf(tree);
                        if (model.GetDeclaredSymbol(p) is { } prop && EligibleProperty(prop))
                        {
                            if (prop.GetMethod is { DeclaredAccessibility: Accessibility.Private } get
                                && get.GetAttributes().IsEmpty)
                            {
                                found.Add(get);
                            }

                            if (prop.SetMethod is { DeclaredAccessibility: Accessibility.Private } set
                                && set.GetAttributes().IsEmpty)
                            {
                                found.Add(set);
                            }
                        }
                        break;
                }
            }

            return found;
        }

        void CollectInto(SyntaxTree[] trees, HashSet<IMethodSymbol> target)
        {
            if (trees.Length == 0)
            {
                return;
            }

            if (trees.Length == 1)
            {
                foreach (var c in CollectFromTree(trees[0]))
                {
                    target.Add(c);
                }

                return;
            }

            var perTree = new List<IMethodSymbol>[trees.Length];
            Parallel.For(0, trees.Length, i => perTree[i] = CollectFromTree(trees[i]));
            foreach (var list in perTree)
            {
                foreach (var c in list)
                {
                    target.Add(c);
                }
            }
        }

        // 1. Candidates: the functions that could qualify at all, judged by their declarations.
        // When scoped to a subset of trees (e.g. --files / --since), only candidates in those
        // trees can ever be queried by Covers; include partial-type sibling trees of any candidate
        // found so transitive calls through another file of the same type stay sound.
        var allTrees = comp.SyntaxTrees;
        var scoped = scopeTrees is not null && scopeTrees.Count < allTrees.Length;
        var candidates = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        CollectInto(scoped ? scopeTrees!.ToArray() : allTrees.ToArray(), candidates);
        if (candidates.Count == 0)
        {
            return None;
        }

        if (scoped)
        {
            var extraTrees = new HashSet<SyntaxTree>();
            foreach (var c in candidates)
            {
                if (OutermostType(c) is { } outer)
                {
                    foreach (var r in outer.DeclaringSyntaxReferences)
                    {
                        if (!scopeTrees!.Contains(r.SyntaxTree))
                        {
                            extraTrees.Add(r.SyntaxTree);
                        }
                    }
                }
            }

            if (extraTrees.Count > 0)
            {
                CollectInto(extraTrees.ToArray(), candidates);
            }
        }

        // 2. Every reference to a candidate: a direct call records its caller's context;
        // anything else (method group, nameof, a name a string literal also spells) disqualifies.
        var names = new HashSet<string>(StringComparer.Ordinal);
        var spelledTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in candidates)
        {
            var name = NameOf(c);
            names.Add(name);
            spelledTargets.Add(name);
            spelledTargets.Add(c.Name);
        }

        var passResults = new ReferencePassResult[allTrees.Length];

        void ScanTree(int i)
        {
            var tree = allTrees[i];
            var res = new ReferencePassResult();
            SemanticModel? model = null;
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                switch (node)
                {
                    case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression):
                        if (spelledTargets.Contains(lit.Token.ValueText))
                        {
                            res.Spelled.Add(lit.Token.ValueText);
                        }
                        continue;
                    case InterpolatedStringTextSyntax text:
                        if (spelledTargets.Contains(text.TextToken.ValueText))
                        {
                            res.Spelled.Add(text.TextToken.ValueText);
                        }
                        continue;
                    case SimpleNameSyntax name when names.Contains(name.Identifier.ValueText)
                        && !IsNonReferenceName(name):
                        model ??= ModelOf(tree);
                        Reference(name, model, candidates, res.Callers, res.Escaped);
                        continue;
                }
            }

            passResults[i] = res;
        }

        if (allTrees.Length == 1)
        {
            ScanTree(0);
        }
        else
        {
            Parallel.For(0, allTrees.Length, ScanTree);
        }

        var callers = new Dictionary<IMethodSymbol, List<Ctx>>(SymbolEqualityComparer.Default);
        var escaped = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var spelled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var res in passResults)
        {
            foreach (var (fn, ctxs) in res.Callers)
            {
                if (!callers.TryGetValue(fn, out var list))
                {
                    callers[fn] = list = new List<Ctx>(ctxs.Count);
                }

                list.AddRange(ctxs);
            }

            escaped.UnionWith(res.Escaped);
            spelled.UnionWith(res.Spelled);
        }

        foreach (var c in candidates)
        {
            if (spelled.Contains(NameOf(c)) || spelled.Contains(c.Name))
            {
                escaped.Add(c);
            }
        }

        // 3. Reachable from a static initializer by direct calls, then pruned until every
        // caller of every survivor is an initializer or another survivor.
        var only = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        bool grew;
        do
        {
            grew = false;
            foreach (var (fn, ctxs) in callers)
            {
                if (!only.Contains(fn) && !escaped.Contains(fn)
                    && ctxs.Any(c => c.Seed || (c.Function is { } f && only.Contains(f))))
                {
                    only.Add(fn);
                    grew = true;
                }
            }
        }
        while (grew);

        bool shrank;
        do
        {
            shrank = only.RemoveWhere(fn => callers[fn].Any(c => !c.Seed
                && (c.Function is not { } f || !only.Contains(f)))) > 0;
        }
        while (shrank);

        return new StaticInitReach(only);
    }

    private static INamedTypeSymbol? OutermostType(ISymbol s)
    {
        var t = s.ContainingType;
        while (t?.ContainingType is { } parent)
        {
            t = parent;
        }

        return t;
    }

    // Syntax pre-filter matching Eligible(IMethodSymbol): avoids GetDeclaredSymbol on public,
    // internal, protected, virtual/override/abstract/extern/partial, extension, explicit-interface,
    // attributed, and pattern-named methods.
    private static bool MaybeEligibleMethod(MethodDeclarationSyntax m)
    {
        if (m.ExplicitInterfaceSpecifier is not null
            || m.AttributeLists.Count > 0
            || PatternNames.Contains(m.Identifier.ValueText))
        {
            return false;
        }

        if (m.ParameterList.Parameters.Count > 0
            && m.ParameterList.Parameters[0].Modifiers.Any(SyntaxKind.ThisKeyword))
        {
            return false;
        }

        var hasPrivate = false;
        foreach (var mod in m.Modifiers)
        {
            switch (mod.Kind())
            {
                case SyntaxKind.PublicKeyword:
                case SyntaxKind.InternalKeyword:
                case SyntaxKind.ProtectedKeyword:
                case SyntaxKind.VirtualKeyword:
                case SyntaxKind.AbstractKeyword:
                case SyntaxKind.OverrideKeyword:
                case SyntaxKind.ExternKeyword:
                case SyntaxKind.PartialKeyword:
                    return false;
                case SyntaxKind.PrivateKeyword:
                    hasPrivate = true;
                    break;
            }
        }

        // Interface members default to public unless explicitly marked private.
        return hasPrivate || m.Parent is not InterfaceDeclarationSyntax;
    }

    private static bool MaybeEligibleProperty(PropertyDeclarationSyntax p)
    {
        if (p.ExplicitInterfaceSpecifier is not null
            || p.AttributeLists.Count > 0
            || PatternNames.Contains(p.Identifier.ValueText))
        {
            return false;
        }

        var hasPrivate = false;
        foreach (var mod in p.Modifiers)
        {
            switch (mod.Kind())
            {
                case SyntaxKind.PublicKeyword:
                case SyntaxKind.InternalKeyword:
                case SyntaxKind.ProtectedKeyword:
                case SyntaxKind.VirtualKeyword:
                case SyntaxKind.AbstractKeyword:
                case SyntaxKind.OverrideKeyword:
                case SyntaxKind.ExternKeyword:
                    return false;
                case SyntaxKind.PrivateKeyword:
                    hasPrivate = true;
                    break;
            }
        }

        return hasPrivate || p.Parent is not InterfaceDeclarationSyntax;
    }

    // Syntax positions that only ever name types, namespaces, or parameters, never a method or
    // property call/reference.
    private static bool IsNonReferenceName(SimpleNameSyntax name) => name.Parent switch
    {
        QualifiedNameSyntax or UsingDirectiveSyntax or BaseNamespaceDeclarationSyntax
            or NameColonSyntax or AttributeSyntax => true,
        _ => false,
    };

    private static string NameOf(IMethodSymbol m) => m.AssociatedSymbol?.Name ?? m.Name;

    private static bool Eligible(IMethodSymbol m) =>
        m.MethodKind == MethodKind.LocalFunction
        || (m.MethodKind == MethodKind.Ordinary
            && m.DeclaredAccessibility == Accessibility.Private
            && !m.IsVirtual && !m.IsAbstract && !m.IsOverride && !m.IsExtern && !m.IsExtensionMethod
            && m.PartialDefinitionPart is null && m.PartialImplementationPart is null
            && !m.IsPartialDefinition
            && m.ExplicitInterfaceImplementations.IsEmpty
            && !ImplementsInterface(m)
            && m.GetAttributes().IsEmpty
            && !PatternNames.Contains(m.Name));

    private static bool EligibleProperty(IPropertySymbol p) =>
        p.DeclaredAccessibility == Accessibility.Private
        && !p.IsIndexer && !p.IsVirtual && !p.IsAbstract && !p.IsOverride && !p.IsExtern
        && p.ExplicitInterfaceImplementations.IsEmpty
        && !ImplementsInterface(p)
        && p.GetAttributes().IsEmpty
        && !PatternNames.Contains(p.Name);

    private static bool ImplementsInterface(ISymbol member) =>
        member.ContainingType is { } t && t.AllInterfaces.Any(i => i.GetMembers(member.Name)
            .Any(im => SymbolEqualityComparer.Default.Equals(t.FindImplementationForInterfaceMember(im), member)));

    private static void Reference(SimpleNameSyntax name, SemanticModel model, HashSet<IMethodSymbol> candidates,
        Dictionary<IMethodSymbol, List<Ctx>> callers, HashSet<IMethodSymbol> escaped)
    {
        var info = model.GetSymbolInfo(name);
        if (info.Symbol is null)
        {
            // Overload ambiguity, late binding (dynamic), an unresolved name: no proof of where it
            // goes, so every candidate it might mean is disqualified. A dynamic member access
            // (`((dynamic)x).Build()`) offers no candidates at all, so then the name is all there
            // is to go on: every candidate that shares it is disqualified.
            var targets = info.CandidateSymbols.IsEmpty
                ? candidates.Where(c => NameOf(c) == name.Identifier.ValueText).ToList()
                : info.CandidateSymbols.SelectMany(Targets);
            foreach (var t in targets)
            {
                Escape(t);
            }
            return;
        }

        var expr = name.Parent switch
        {
            MemberAccessExpressionSyntax ma when ma.Name == name => (ExpressionSyntax)ma,
            MemberBindingExpressionSyntax mb => mb,
            _ => name,
        };

        switch (info.Symbol)
        {
            case IMethodSymbol m:
                var orig = m.OriginalDefinition;
                if (!candidates.Contains(orig))
                {
                    return;
                }

                if (InNameOf(expr, model) || expr.Parent is not InvocationExpressionSyntax inv || inv.Expression != expr)
                {
                    escaped.Add(orig);
                    return;
                }

                AddCaller(callers, orig, Context(expr, model));
                return;
            case IPropertySymbol p:
                p = p.OriginalDefinition;
                var getCand = p.GetMethod is { } g && candidates.Contains(g);
                var setCand = p.SetMethod is { } s && candidates.Contains(s);
                if (!getCand && !setCand)
                {
                    return;
                }

                if (InNameOf(expr, model))
                {
                    if (getCand)
                    {
                        escaped.Add(p.GetMethod!);
                    }

                    if (setCand)
                    {
                        escaped.Add(p.SetMethod!);
                    }

                    return;
                }

                var ctx = Context(expr, model);
                switch (expr.Parent)
                {
                    case AssignmentExpressionSyntax a when a.Left == expr:
                        if (!a.IsKind(SyntaxKind.SimpleAssignmentExpression) && getCand)
                        {
                            AddCaller(callers, p.GetMethod!, ctx);
                        }

                        if (setCand)
                        {
                            AddCaller(callers, p.SetMethod!, ctx);
                        }

                        break;
                    // Only ++/-- write back; -P, !P, ~P and P! just read it.
                    case PrefixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.PreIncrementExpression)
                        || u.IsKind(SyntaxKind.PreDecrementExpression):
                    case PostfixUnaryExpressionSyntax pu when pu.IsKind(SyntaxKind.PostIncrementExpression)
                        || pu.IsKind(SyntaxKind.PostDecrementExpression):
                        if (getCand)
                        {
                            AddCaller(callers, p.GetMethod!, ctx);
                        }

                        if (setCand)
                        {
                            AddCaller(callers, p.SetMethod!, ctx);
                        }

                        break;
                    default:
                        if (getCand)
                        {
                            AddCaller(callers, p.GetMethod!, ctx);
                        }

                        break;
                }

                return;
            default:
                return;
        }

        static void AddCaller(Dictionary<IMethodSymbol, List<Ctx>> map, IMethodSymbol fn, Ctx c) =>
            (map.TryGetValue(fn, out var list) ? list : map[fn] = []).Add(c);

        void Escape(IMethodSymbol? m)
        {
            if (m is not null && candidates.Contains(m))
            {
                escaped.Add(m);
            }
        }
    }

    private static IEnumerable<IMethodSymbol?> Targets(ISymbol s) => s switch
    {
        IMethodSymbol m => [m.OriginalDefinition],
        IPropertySymbol p => [p.OriginalDefinition.GetMethod, p.OriginalDefinition.SetMethod],
        _ => [],
    };

    private static bool InNameOf(SyntaxNode node, SemanticModel model) =>
        node.Ancestors().OfType<InvocationExpressionSyntax>().Any(i =>
            i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } id
            && model.GetSymbolInfo(id).Symbol is null);

    /// <summary>The innermost function the code at <paramref name="node"/> runs as part of.
    /// Lambdas are transparent only when an eager materializer consumes them on the spot.</summary>
    private static Ctx Context(SyntaxNode node, SemanticModel model)
    {
        for (var n = node; n is not null; n = n.Parent)
        {
            switch (n)
            {
                case AnonymousFunctionExpressionSyntax fn:
                    if (!RunsOnTheSpot(fn, model))
                    {
                        return LazyStaticInit.StaticLazyFactory(fn, model) ? new(false, null, Once: true) : Unknown;
                    }
                    break;
                case LocalFunctionStatementSyntax or MethodDeclarationSyntax or AccessorDeclarationSyntax:
                    return Function(model.GetDeclaredSymbol(n) as IMethodSymbol);
                case ArrowExpressionClauseSyntax arrow when arrow.Parent is PropertyDeclarationSyntax prop:
                    return Function((model.GetDeclaredSymbol(prop) as IPropertySymbol)?.GetMethod);
                case ConstructorDeclarationSyntax ctor:
                    return ctor.Modifiers.Any(SyntaxKind.StaticKeyword) ? new(true, null) : Unknown;
                case BaseFieldDeclarationSyntax field:
                    return field.Modifiers.Any(SyntaxKind.StaticKeyword) || field.Modifiers.Any(SyntaxKind.ConstKeyword)
                        ? new(true, null)
                        : Unknown;
                case PropertyDeclarationSyntax prop:
                    // Only the initializer reaches here; accessors and arrow bodies stop above.
                    return prop.Modifiers.Any(SyntaxKind.StaticKeyword) ? new(true, null) : Unknown;
                case MemberDeclarationSyntax or AttributeSyntax or ParameterSyntax or GlobalStatementSyntax:
                    return Unknown;
            }
        }
        return Unknown;
    }

    // An iterator's body runs when the result is enumerated, and an async method's continuation
    // after its first await, either of which may be long after initialization called it. Neither
    // body, nor anything it calls, can be vouched for.
    private static Ctx Function(IMethodSymbol? m) =>
        m is null || m.IsIterator || m.IsAsync ? Unknown : new(false, m);

    /// <summary>True when the lambda runs during the code that writes it, and keeps no life of its
    /// own: invoked where it is written (<c>((Func&lt;int&gt;)(() =&gt; …))()</c>,
    /// <c>new Func&lt;int&gt;(() =&gt; …)()</c>), or passed to a call that drains it
    /// (<see cref="Drained"/>). Anything else (stored, returned, passed to any other method) may run
    /// later, any number of times.</summary>
    internal static bool RunsOnTheSpot(AnonymousFunctionExpressionSyntax fn, SemanticModel model)
    {
        var e = Unwrapped(fn, model, throughDelegateCreation: true);
        if (e.Parent is InvocationExpressionSyntax self && self.Expression == e)
        {
            return true;
        }
        // The same call spelled through the delegate's Invoke method.
        if (e.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax invoke } member
            && member.Expression == e && invoke.Expression == member
            && model.GetSymbolInfo(invoke).Symbol is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke })
        {
            return true;
        }

        // The lambda must bind to a parameter DECLARED as a delegate (a selector, a predicate). A
        // generic value parameter (FirstOrDefault's defaultValue, Aggregate's seed) can be
        // instantiated with a delegate type too, and then the lambda is returned, not invoked.
        return e.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax inv } } arg
            && model.GetSymbolInfo(inv).Symbol is IMethodSymbol m
            && ParameterOf(arg, m) is { } p
            && p.OriginalDefinition.Type.TypeKind == TypeKind.Delegate
            && Drained(inv, model);
    }

    /// <summary>The parameter an argument binds to, read from the syntax: the bound operation is
    /// missing for an argument wrapped in parentheses. A reduced extension call's arguments start
    /// after its receiver, as its parameters do.</summary>
    internal static IParameterSymbol? ParameterOf(ArgumentSyntax arg, IMethodSymbol method)
    {
        if (arg.NameColon is { } named)
        {
            return method.Parameters.FirstOrDefault(p => p.Name == named.Name.Identifier.ValueText);
        }
        var i = ((ArgumentListSyntax)arg.Parent!).Arguments.IndexOf(arg);
        return i < method.Parameters.Length ? method.Parameters[i] : method.Parameters.LastOrDefault(p => p.IsParams);
    }

    /// <summary>The outermost expression that is still just the lambda: through parentheses and
    /// casts, and optionally through a delegate creation (<c>new Func&lt;int&gt;(() =&gt; …)</c>).</summary>
    internal static SyntaxNode Unwrapped(AnonymousFunctionExpressionSyntax fn, SemanticModel model,
        bool throughDelegateCreation)
    {
        SyntaxNode e = fn;
        while (true)
        {
            switch (e.Parent)
            {
                case ParenthesizedExpressionSyntax paren:
                    e = paren;
                    continue;
                case CastExpressionSyntax c when c.Expression == e:
                    e = c;
                    continue;
                case ArgumentSyntax
                {
                    Parent: ArgumentListSyntax { Arguments.Count: 1, Parent: BaseObjectCreationExpressionSyntax oc }
                } when throughDelegateCreation && model.GetTypeInfo(oc).Type?.TypeKind == TypeKind.Delegate:
                    e = oc;
                    continue;
            }
            return e;
        }
    }

    /// <summary>True when the call invokes its delegate arguments before the expression it sits in
    /// completes: an eager materializer, or a lazy <c>System.Linq.Enumerable</c> operator whose
    /// result flows, through more lazy operators, straight into one
    /// (<c>src.Select(f).Where(g).ToArray()</c>, the common <c>static readonly</c> table).</summary>
    private static bool Drained(InvocationExpressionSyntax call, SemanticModel model)
    {
        while (model.GetSymbolInfo(call).Symbol is IMethodSymbol m
               && m.ContainingType?.ToDisplayString() is { } t && EagerContainers.Contains(t))
        {
            if (EagerMethods.Contains(m.Name))
            {
                return true;
            }
            if (t != "System.Linq.Enumerable")
            {
                return false;
            }
            // The lazy result is the source of the next call: its receiver (`.ToArray()`), or the
            // `this` argument of the static spelling (`Enumerable.ToArray(…)`). A reduced call's first
            // written argument is not its source (FirstOrDefault's defaultValue).
            // Parentheses around the lazy result change nothing (`(src.Select(f)).ToArray()`), and
            // neither does a cast that keeps the same object (`((IEnumerable<int>)src.Select(f))`).
            // A user-defined conversion runs code of its own and may not hand the query on. The cast's
            // own conversion is read from its operation: GetConversion(cast) is the conversion of the
            // cast's result to its context.
            SyntaxNode result = call;
            while (true)
            {
                if (result.Parent is ParenthesizedExpressionSyntax paren)
                {
                    result = paren;
                }
                else if (result.Parent is CastExpressionSyntax cast && cast.Expression == result
                         && model.GetOperation(cast) is Microsoft.CodeAnalysis.Operations.IConversionOperation
                         {
                             Conversion: { IsUserDefined: false } conv
                         }
                         && (conv.IsIdentity || conv.IsReference))
                {
                    result = cast;
                }
                else
                {
                    break;
                }
            }
            if (result.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } ma
                && ma.Expression == result && next.Expression == ma)
            {
                call = next;
            }
            else if (result.Parent is ArgumentSyntax
                {
                    Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax outer }
                } src
                     && model.GetSymbolInfo(outer).Symbol is IMethodSymbol
                     {
                         MethodKind: MethodKind.Ordinary, IsExtensionMethod: true
                     } unreduced
                     && ParameterOf(src, unreduced) is { Ordinal: 0 })
            {
                call = outer;
            }
            else
            {
                return false;
            }
        }
        return false;
    }
}

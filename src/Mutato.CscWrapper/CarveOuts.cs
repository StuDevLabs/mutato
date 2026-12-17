using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// The carve-out registry: one list of the call contexts whose
// arguments no assertion reads and, for some, whose removal nothing can observe. Two
// operators consult it: String skips a literal passed to any carved call, and BlockRemoval
// skips a carved call outright where the registry says the CALL is unobservable too. A
// context added here applies to both; interpolated strings and non-void call removal
// plug into the same lookup.
//
// The F# front-end's registry (`diagnosticMessageFns`, `printOnlyFns` and
// `isDiagnosticHead` in Mutato.FscWrapper/RewriteCore.fs) is this list's other spelling.
// FscRewriter.Tests' ParityTests compares the two and lists where they still differ.

/// <summary>What the registry carves out of a call.</summary>
enum Carve
{
    /// <summary>Not a never-asserted context: every mutant stays.</summary>
    None,
    /// <summary>The call's string arguments are diagnostic text and get no String mutant,
    /// but removing the call is a real mutant. Exception constructors.</summary>
    Message,
    /// <summary>The call only writes diagnostic text: its string arguments are carved AND
    /// removing it is an equivalent mutant, so BlockRemoval skips it too.</summary>
    Call,
    /// <summary>A declared invariant: <c>Debug.Assert</c>, <c>Trace.Assert</c>, the
    /// <c>Fail</c>s, the BCL <c>ThrowIf*</c> argument guards, any method whose
    /// <c>[Conditional]</c> symbols are all DEBUG or TRACE,
    /// <c>CancellationToken.ThrowIfCancellationRequested</c>, a checkpoint a well-behaved
    /// loop or async method declares rather than behaviour a suite pins, and disposal
    /// (<c>Dispose()</c>, the pattern's <c>Dispose(bool)</c>, <c>DisposeAsync()</c>), the same kind of
    /// hygiene: a leaked handle or an un-flipped disposed flag is rarely something a suite can
    /// see, so a removed call or a flipped <c>Dispose(true)</c> punishes code for following the
    /// pattern. Nothing inside the call is
    /// mutated, and its removal is skipped like a <c>Call</c>'s. An invariant states what the
    /// code already relies on; a suite need not test that it holds. Removal can only be killed
    /// by a test that feeds invalid input on purpose, and on a green baseline no test trips an
    /// assert at all, so its survivors are noise. A flipped condition fires on valid input, so
    /// it is killed by any test that reaches the line: a coverage-shaped kill that pads the
    /// score.</summary>
    Invariant,
}

static class CarveOuts
{
    // ILogger message-emitting methods, matched by NAME on a member-access receiver (`.` or
    // `?.`), the rule the String carve-out has used since it shipped: `LoggerExtensions` methods and
    // a user's own `Log*` helpers share no containing type to key on. Removing the
    // call is only carved when the receiver IS an ILogger, though: a user's own `audit.Log(x)`
    // is a side effect a test can read back, and loses nothing but its message mutants.
    internal static readonly HashSet<string> LogMethods = new(StringComparer.Ordinal)
    {
        "Log",
        "LogTrace",
        "LogDebug",
        "LogInformation",
        "LogWarning",
        "LogError",
        "LogCritical",
    };

    // BCL diagnostic types, keyed by the RESOLVED method's containing type so a user type
    // that shares the name (`MyApp.Trace.WriteLine`) is still mutated, each mapping a member
    // name to its verdict.
    internal static readonly Dictionary<string, Func<string, Carve>> DiagnosticTypes = new(StringComparer.Ordinal)
    {
        ["System.Diagnostics.Debug"] = m => m is "Assert" or "Fail" ? Carve.Invariant
            : m.StartsWith("Write", StringComparison.Ordinal) ? Carve.Call : Carve.None,
        ["System.Diagnostics.Trace"] = m => m is "Assert" or "Fail" ? Carve.Invariant : Carve.Call,
        ["System.GC"] = m => m == "SuppressFinalize" ? Carve.Call : Carve.None,
        ["System.ArgumentException"] = ThrowIf,
        ["System.ArgumentNullException"] = ThrowIf,
        ["System.ArgumentOutOfRangeException"] = ThrowIf,
        ["System.ObjectDisposedException"] = ThrowIf,
        ["System.Threading.CancellationToken"] = m => m == "ThrowIfCancellationRequested"
            ? Carve.Invariant
            : Carve.None,
    };

    private static Carve ThrowIf(string m) =>
        m.StartsWith("ThrowIf", StringComparison.Ordinal) ? Carve.Invariant : Carve.None;

    /// <summary>The registry's verdict on a call: an invocation, or an object creation
    /// (only exception constructors are carved there).</summary>
    public static Carve Of(SyntaxNode call, SemanticModel model)
    {
        switch (call)
        {
            // new *Exception("msg", …) / new *Exception(nameof(x), "msg") — any string arg.
            case ObjectCreationExpressionSyntax oce:
                return TypeNameEndsWith(oce.Type, "Exception") ? Carve.Message : Carve.None;
            case InvocationExpressionSyntax inv:
                var info = model.GetSymbolInfo(inv);
                var m = (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) as IMethodSymbol;
                var verdict = m is { ContainingType: { } type } && DiagnosticTypes.TryGetValue(
                    type.ToDisplayString(),
                    out var members)
                    ? members(m.Name)
                    : Carve.None;
                if (verdict != Carve.None)
                {
                    return verdict;
                }

                // Before the Log* name rule, so a `[Conditional("DEBUG")]` helper named `Log` is
                // still an invariant rather than a Message whose removal stays a mutant.
                if (IsDebugOrTraceOnly(m) || IsDisposal(m))
                {
                    return Carve.Invariant;
                }

                if (IsLoggerMessage(m))
                {
                    return Carve.Call;
                }

                var name = inv.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                    _ => null,
                };
                return name is not null && LogMethods.Contains(name)
                    ? IsLogger(LoggerOperandType(inv, m, model)) ? Carve.Call : Carve.Message
                    : Carve.None;
            default:
                return Carve.None;
        }
    }

    // A method conditional on DEBUG or TRACE alone: a library's own debug checks, which
    // are to it what `Debug.Assert` and `Trace.Assert` are to the BCL. Any other symbol
    // (`[Conditional("LOGGING")]`) is the library's own switch, and its calls are mutated like
    // any others. Several attributes compile the call in when ANY symbol is defined, so one
    // other symbol among them is enough to keep the mutants. An override is conditional when
    // the method it overrides is: C# forbids the attribute on the override itself.
    private static bool IsDebugOrTraceOnly(IMethodSymbol? m)
    {
        var conditional = false;
        for (var cur = (m?.ReducedFrom ?? m)?.OriginalDefinition; cur is not null; cur = cur.OverriddenMethod)
        {
            foreach (var a in cur.GetAttributes())
            {
                if (a.AttributeClass?.ToDisplayString() != "System.Diagnostics.ConditionalAttribute")
                {
                    continue;
                }

                if (a.ConstructorArguments is not [{ Value: "DEBUG" or "TRACE" }])
                {
                    return false;
                }

                conditional = true;
            }
        }

        return conditional;
    }

    // A `[LoggerMessage]` method: the logging source generator writes its body, which only logs. Keyed
    // on the attribute of the resolved method, as the method can have any name and be declared static,
    // as an extension or on an instance.
    private static bool IsLoggerMessage(IMethodSymbol? m) =>
        (m?.ReducedFrom ?? m)?.OriginalDefinition.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == "Microsoft.Extensions.Logging.LoggerMessageAttribute") == true;

    // A call to the disposal pattern: `Dispose()` or the protected `Dispose(bool)` on a type that
    // is or implements IDisposable (`base.Dispose(disposing)` included), or `DisposeAsync()` on an
    // IAsyncDisposable. Keyed on the resolved method, so a `Dispose` on a type that isn't
    // disposable, or an extension method of that name, is still mutated.
    private static bool IsDisposal(IMethodSymbol? m) =>
        m is { IsStatic: false, MethodKind: MethodKind.Ordinary, ContainingType: { } type }
        && m.Name switch
        {
            "Dispose" => m.Parameters is [] or [{ Type.SpecialType: SpecialType.System_Boolean }]
                && IsOrImplements(type, "System.IDisposable"),
            "DisposeAsync" => m.Parameters is [] && IsOrImplements(type, "System.IAsyncDisposable"),
            _ => false,
        };

    private static bool IsOrImplements(INamedTypeSymbol type, string iface) =>
        type.ToDisplayString() == iface || type.AllInterfaces.Any(i => i.ToDisplayString() == iface);

    /// <summary>Is removing this call statement an equivalent mutant (or, for an invariant, one
    /// not worth scoring)? A <c>Call</c> context qualifies only when its receiver and arguments
    /// do no work of their own: removing <c>_log.LogInformation("{N}", Next())</c> also skips
    /// <c>Next()</c>, which a test can see. An invariant always does: <c>Debug.Assert(IsValid())</c>
    /// is the common shape, and a condition with real effects already differs in Release.</summary>
    public static bool RemovalIsUnobservable(InvocationExpressionSyntax inv, SemanticModel model) =>
        Of(inv, model) switch
        {
            Carve.Invariant => true,
            Carve.Call => IsSideEffectFree(inv.Expression)
                && inv.ArgumentList.Arguments.All(a => IsSideEffectFree(a.Expression)),
            _ => false,
        };

    // Does evaluating this expression leave everything as it was? Syntactic and
    // deliberately narrow: names, literals, member and element reads (`?.` and `?[]` included), operators and
    // interpolations of those. Property getters, indexers and user-defined operators are
    // taken to be free, as they are by convention. Any call (bar `nameof`), assignment,
    // increment, `new` or `await` keeps the removal mutant.
    private static bool IsSideEffectFree(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax or SimpleNameSyntax or ThisExpressionSyntax or BaseExpressionSyntax
            or PredefinedTypeSyntax or AliasQualifiedNameSyntax or TypeOfExpressionSyntax or DefaultExpressionSyntax => true,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } => true,
        MemberAccessExpressionSyntax ma => IsSideEffectFree(ma.Expression),
        ConditionalAccessExpressionSyntax ca => IsSideEffectFree(ca.Expression) && IsSideEffectFree(ca.WhenNotNull),
        MemberBindingExpressionSyntax => true,
        ElementBindingExpressionSyntax eb => eb.ArgumentList.Arguments.All(a => IsSideEffectFree(a.Expression)),
        ElementAccessExpressionSyntax ea => IsSideEffectFree(ea.Expression)
            && ea.ArgumentList.Arguments.All(a => IsSideEffectFree(a.Expression)),
        ParenthesizedExpressionSyntax p => IsSideEffectFree(p.Expression),
        CastExpressionSyntax c => IsSideEffectFree(c.Expression),
        BinaryExpressionSyntax b => IsSideEffectFree(b.Left) && IsSideEffectFree(b.Right),
        PrefixUnaryExpressionSyntax u => !u.IsKind(SyntaxKind.PreIncrementExpression)
            && !u.IsKind(SyntaxKind.PreDecrementExpression) && IsSideEffectFree(u.Operand),
        PostfixUnaryExpressionSyntax u => u.IsKind(SyntaxKind.SuppressNullableWarningExpression) && IsSideEffectFree(
                u.Operand),
        ConditionalExpressionSyntax c => IsSideEffectFree(c.Condition)
            && IsSideEffectFree(c.WhenTrue) && IsSideEffectFree(c.WhenFalse),
        InterpolatedStringExpressionSyntax i => i
            .Contents
            .OfType<InterpolationSyntax>()
            .All(x => IsSideEffectFree(x.Expression)),
        _ => false,
    };

    /// <summary>Is this node an argument to a call the registry carves? A direct-argument
    /// match covers every real-world case: message literals are passed inline, not built up.</summary>
    public static bool IsCarvedArgument(SyntaxNode node, SemanticModel model) =>
        node.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: { } call } }
        && Of(call, model) != Carve.None;

    // The type of the object a Log* call logs TO, however the call is spelled: the receiver
    // of `log.LogX(…)`, the operand of `log?.LogX(…)`, or the first argument of the static
    // form `LoggerExtensions.LogX(log, …)`.
    private static ITypeSymbol? LoggerOperandType(InvocationExpressionSyntax inv, IMethodSymbol? m, SemanticModel model)
    {
        if (m is { IsExtensionMethod: true, MethodKind: MethodKind.Ordinary })
        {
            return inv.ArgumentList.Arguments.FirstOrDefault() is { } first
                ? model.GetTypeInfo(first.Expression).Type
                : null;
        }

        return inv.Expression switch
        {
            MemberAccessExpressionSyntax ma => model.GetTypeInfo(ma.Expression).Type,
            MemberBindingExpressionSyntax => inv.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } ca
                ? model.GetTypeInfo(ca.Expression).Type
                : null,
            _ => null,
        };
    }

    // ILogger itself, ILogger<T>, or any type implementing it.
    private static bool IsLogger(ITypeSymbol? type) =>
        type is not null && (IsILogger(type) || type.AllInterfaces.Any(IsILogger));

    private static bool IsILogger(ITypeSymbol t) =>
        t is { Name: "ILogger", ContainingNamespace: { } ns } && ns.ToDisplayString() == "Microsoft.Extensions.Logging";

    private static bool TypeNameEndsWith(TypeSyntax type, string suffix) =>
        (type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => type.ToString(),
        }).EndsWith(suffix, StringComparison.Ordinal);
}

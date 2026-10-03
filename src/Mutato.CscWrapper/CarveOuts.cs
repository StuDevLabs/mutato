using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// The carve-out registry (#409, roadmap F1 + F2): one list of the call contexts whose
// arguments no assertion reads and, for some, whose removal nothing can observe. Two
// operators consult it: String skips a literal passed to any carved call, and BlockRemoval
// skips a carved call outright where the registry says the CALL is unobservable too. A
// context added here applies to both; interpolated strings (#4) and non-void call removal
// (#11) plug into the same lookup.
//
// The F# front-end's M5 registry (`diagnosticMessageFns`, `printOnlyFns` and
// `isDiagnosticHead` in Mutato.FscWrapper/RewriteCore.fs) is this list's other spelling.
// The front-ends share no assembly, so the two are kept in step by hand: change one, change
// the other. Where they still differ is listed in that file's M5 comment.

/// <summary>What the registry carves out of a call.</summary>
enum Carve
{
    /// <summary>Not a never-asserted context: every mutant stays.</summary>
    None,
    /// <summary>The call's string arguments are diagnostic text and get no String mutant,
    /// but removing the call is a real mutant. Exception constructors, and the asserts F2
    /// keeps: <c>Debug.Assert</c> and <c>Trace.Assert</c> are observable under test (the
    /// worker's trace listener throws), so a surviving removal is a genuine gap.</summary>
    Message,
    /// <summary>The call only writes diagnostic text: its string arguments are carved AND
    /// removing it is an equivalent mutant, so BlockRemoval skips it too.</summary>
    Call,
}

static class CarveOuts
{
    // ILogger message-emitting methods, matched by NAME on a member-access receiver (`.` or
    // `?.`), the rule the String carve-out has used since it shipped: `LoggerExtensions` methods and
    // `[LoggerMessage]`-generated partials share no containing type to key on. Removing the
    // call is only carved when the receiver IS an ILogger, though: a user's own `audit.Log(x)`
    // is a side effect a test can read back, and loses nothing but its message mutants.
    private static readonly HashSet<string> LogMethods = new(StringComparer.Ordinal)
    {
        "Log", "LogTrace", "LogDebug", "LogInformation", "LogWarning", "LogError", "LogCritical",
    };

    // BCL diagnostic types, keyed by the RESOLVED method's containing type so a user type
    // that shares the name (`MyApp.Trace.WriteLine`) is still mutated, each mapping a member
    // name to its verdict. Assert and Fail are F2's keep-list: their removal stays.
    private static readonly Dictionary<string, Func<string, Carve>> DiagnosticTypes = new(StringComparer.Ordinal)
    {
        ["System.Diagnostics.Debug"] = m => m is "Assert" or "Fail" ? Carve.Message
            : m.StartsWith("Write", StringComparison.Ordinal) ? Carve.Call : Carve.None,
        ["System.Diagnostics.Trace"] = m => m is "Assert" or "Fail" ? Carve.Message : Carve.Call,
        ["System.GC"] = m => m == "SuppressFinalize" ? Carve.Call : Carve.None,
    };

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
                var name = inv.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                    _ => null,
                };
                if (name is not null && LogMethods.Contains(name))
                {
                    return IsLogger(LoggerOperandType(inv, m, model)) ? Carve.Call : Carve.Message;
                }

                return m is { ContainingType: { } type } && DiagnosticTypes.TryGetValue(type.ToDisplayString(), out var members)
                    ? members(m.Name)
                    : Carve.None;
            default:
                return Carve.None;
        }
    }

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
            return inv.ArgumentList.Arguments.FirstOrDefault() is { } first ? model.GetTypeInfo(first.Expression).Type : null;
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

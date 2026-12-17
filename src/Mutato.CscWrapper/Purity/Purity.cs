using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

// Which expressions are pure: evaluating them changes no state that outlives them. Side-effect
// free, not deterministic (`DateTime.UtcNow` is pure), and allowed to throw. Decided on the bound
// operation, never by name. A method call is pure only when the resolved method is listed in the
// table (PureMethods.Imported.txt, PureMethods.Added.txt) or its author marked it [Pure]; user code
// is never inferred, because a wrong "pure" hides real mutants without a sign.
static class Purity
{
    private static readonly HashSet<string> Table = Load();

    /// <summary>The documentation-comment IDs of every listed method, imported and added.</summary>
    internal static IReadOnlySet<string> Listed => Table;

    /// <summary>Is evaluating <paramref name="op"/> free of any effect a test could see?</summary>
    public static bool IsPure(IOperation? op) => op is not null && IsOwnEffectFree(op)
        && op.ChildOperations.All(IsPure);

    /// <summary>Does <paramref name="op"/> itself do no work, whatever its operands do? A pure
    /// method's call is, though an argument may not be; so are operators and reads.</summary>
    public static bool IsOwnEffectFree(IOperation op) => op switch
    {
        ILiteralOperation or ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation
            or IFieldReferenceOperation or INameOfOperation or ITypeOfOperation or IDefaultValueOperation
            or ISizeOfOperation or IArgumentOperation or IArrayElementReferenceOperation
            or IImplicitIndexerReferenceOperation or IInlineArrayAccessOperation or IArrayCreationOperation
            or IArrayInitializerOperation or ICollectionExpressionOperation or ISpreadOperation or ITupleOperation
            or IAnonymousObjectCreationOperation or IConditionalAccessOperation or IConditionalAccessInstanceOperation
            or ICoalesceOperation or IInterpolatedStringOperation or IInterpolationOperation
            or IInterpolatedStringTextOperation or IInterpolatedStringHandlerCreationOperation
            or IInterpolatedStringAdditionOperation or IInterpolatedStringHandlerArgumentPlaceholderOperation
            or IUtf8StringOperation or IIsTypeOperation or IThrowOperation or IMethodReferenceOperation
            or IDelegateCreationOperation or IAnonymousFunctionOperation or IBlockOperation or IReturnOperation
            or IVariableDeclarationGroupOperation or IVariableDeclarationOperation or IVariableDeclaratorOperation
            or IVariableInitializerOperation or IObjectOrCollectionInitializerOperation
            or IMemberInitializerOperation or ISwitchExpressionOperation or ISwitchExpressionArmOperation
            or IIsPatternOperation or IConstantPatternOperation or ITypePatternOperation
            or IRelationalPatternOperation or INegatedPatternOperation or IBinaryPatternOperation
            or IDiscardPatternOperation or IWithOperation or IParenthesizedOperation => true,
        IDeclarationPatternOperation d => d.DeclaredSymbol is null,
        IPropertyReferenceOperation p => !IsBlockingResult(p.Property),
        IConditionalOperation c => !c.IsRef && c.WhenFalse is not null,
        IBinaryOperation b => b.OperatorMethod is null || IsPureMethod(b.OperatorMethod),
        IUnaryOperation u => u.OperatorMethod is null || IsPureMethod(u.OperatorMethod),
        IConversionOperation c => c.OperatorMethod is null || IsPureMethod(c.OperatorMethod),
        IRangeOperation r => r.Method is null || IsPureMethod(r.Method),
        IObjectCreationOperation o => o.Constructor is { } ctor && IsPureMethod(ctor) && !WritesThrough(o.Arguments),
        // `$"…"` passed to a handler parameter: the handler is a new object, and each part is
        // appended to it, whatever the handler's own Append is declared as.
        IInterpolatedStringAppendOperation => true,
        IInvocationOperation i => !WritesThrough(i.Arguments)
            && (IsAppendToHandler(i) || IsInitializerAdd(i) || IsPureMethod(i.TargetMethod)),
        // Filling an object this expression created: `new Options { Name = n }`, `x with { A = 1 }`.
        ISimpleAssignmentOperation a => a.Target is IMemberReferenceOperation
        {
            Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver }
        },
        _ => false,
    };

    /// <summary>Is the method pure by the table, or by its author's own <c>[Pure]</c>?</summary>
    public static bool IsPureMethod(IMethodSymbol method)
    {
        if (method.MethodKind is MethodKind.DelegateInvoke or MethodKind.FunctionPointerSignature)
        {
            return false;
        }

        var m = (method.ReducedFrom ?? method).OriginalDefinition;
        return m.GetDocumentationCommentId() is { } id && Table.Contains(id)
            || m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is
                "System.Diagnostics.Contracts.PureAttribute" or "JetBrains.Annotations.PureAttribute");
    }

    // `int.TryParse(s, out n)` writes n, which outlives the call.
    private static bool WritesThrough(System.Collections.Immutable.ImmutableArray<IArgumentOperation> arguments) =>
        arguments.Any(a => a.Parameter?.RefKind is RefKind.Ref or RefKind.Out);

    // `task.Result` blocks, and the rewriter guards a blocking read against a mutant that never
    // completes the task; reading it is not something to leave unrewritten.
    private static bool IsBlockingResult(IPropertySymbol p) =>
        p.Name == "Result" && p.ContainingType is { Name: "Task" or "ValueTask", Arity: 1, ContainingNamespace: { } ns }
        && ns.ToDisplayString() == "System.Threading.Tasks";

    private static bool IsAppendToHandler(IInvocationOperation i) =>
        i.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.InterpolatedStringHandler };

    // A collection initializer's `Add` on the collection being created: `new List<int> { a, b }`.
    private static bool IsInitializerAdd(IInvocationOperation i) =>
        i.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver };

    private static HashSet<string> Load()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var asm = typeof(Purity).Assembly;
        foreach (var name in new[] { "PureMethods.Imported.txt", "PureMethods.Added.txt" })
        {
            using var stream = asm.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"csc-mutato is missing its {name} resource");
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 0 && line[0] != '#')
                {
                    set.Add(line.Trim());
                }
            }
        }

        return set;
    }
}

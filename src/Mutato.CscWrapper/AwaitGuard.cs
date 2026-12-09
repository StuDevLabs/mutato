using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

// The await guard. Every wait on a task in target code goes through
// MutantContext.Guard, which hands the task straight back unless a mutant is active and a
// deadline armed, and otherwise completes with MutationTimeoutException when the deadline
// fires, so a mutant that leaves a task forever incomplete unwinds in-process instead of
// riding the overstay watchdog into a hard kill and respawn. Not a mutation: it adds no
// mutant and assigns no id, so the mutant set is the same with it on or off.
//
//   await x                      -> await Guard(x)                    (Task, Task<T>, ValueTask, ValueTask<T>)
//   await x.ConfigureAwait(b)    -> await Guard(x).ConfigureAwait(b)
//   t.GetAwaiter().GetResult()   -> GuardSync(t).GetAwaiter().GetResult() (Task, Task<T>)
//   t.Wait()                     -> GuardSync(t).Wait()
//   t.Result                     -> GuardSync(t).Result
//
// GuardSync blocks on the task itself and hands it back, so the caller's wait keeps the task's
// own exception shapes and a queued task can still run inline (MutantContext.GuardSync).
//
// Not reached: custom awaitables, `await foreach` and `await using` (the compiler makes
// those awaits), sync waits on a ValueTask (blocking on an incomplete one is not allowed
// for every source, so a guard would change what it does), a receiver inside a `?.` chain
// (`h?.Pending.Result`: `.Pending` is no expression on its own), and waits in test code.
// Known gap: `await t.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)` is guarded, but
// SuppressThrowing swallows the guard's fault along with any other, so at the deadline that
// await just returns and the code after it runs on. The
// GuardFired count still marks the run a timeout if no test then fails.
//
// On by default; --no-await-guard (InstrumentationRequest.AwaitGuard, in the instrument-cache
// stamp) turns it off.
sealed partial class SchemataRewriter
{
    private readonly bool _awaitGuard;

    public override SyntaxNode? VisitAwaitExpression(AwaitExpressionSyntax node)
    {
        var rw = (AwaitExpressionSyntax)base.VisitAwaitExpression(node)!;
        if (!_awaitGuard)
        {
            return rw;
        }

        if (Guardable(node.Expression, valueTask: true))
        {
            return rw.WithExpression(GuardCall(rw.Expression));
        }

        // `await (t.ConfigureAwait(false))` is the same wait: look through the parentheses, and
        // keep them in the rewrite.
        if (Unparenthesized(node.Expression) is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } ma,
            }
            && Unparenthesized(rw.Expression) is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } rma,
            } rinv
            && ma.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            && !InConditionalAccessChain(ma.Expression)
            && Guardable(ma.Expression, valueTask: true))
        {
            var guarded = rinv.WithExpression(rma.WithExpression(GuardCall(rma.Expression)));
            return rw.WithExpression(rw.Expression.ReplaceNode(rinv, guarded));
        }

        return rw;
    }

    // t.Wait() and t.GetAwaiter().GetResult() on a Task: the receiver goes through Guard, so a
    // thread blocked on a task the mutant never completes wakes when the deadline fires.
    private InvocationExpressionSyntax GuardSyncWait(InvocationExpressionSyntax node, InvocationExpressionSyntax rw)
    {
        if (!_awaitGuard || node.ArgumentList.Arguments.Count != 0
            || node.Expression is not MemberAccessExpressionSyntax ma
            || !ma.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            || rw.Expression is not MemberAccessExpressionSyntax rma
            || !ExprMutable(node))
        {
            return rw;
        }

        var name = ma.Name.Identifier.ValueText;
        if (name == "Wait" && rma.Name.Identifier.ValueText == "Wait" && !InConditionalAccessChain(ma.Expression)
            && Guardable(ma.Expression, valueTask: false))
        {
            return rw.WithExpression(rma.WithExpression(GuardCall(rma.Expression, "GuardSync")));
        }

        if (name == "GetResult"
            && ma.Expression is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetAwaiter" } ima,
                ArgumentList.Arguments.Count: 0,
            }
            && rma.Expression is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetAwaiter" } rima,
            } rinner
            && ima.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            && !InConditionalAccessChain(ima.Expression)
            && Guardable(ima.Expression, valueTask: false))
        {
            return rw.WithExpression(
                rma.WithExpression(rinner.WithExpression(rima.WithExpression(GuardCall(rima.Expression, "GuardSync")))));
        }

        return rw;
    }

    // t.Result on a Task<T>.
    private SyntaxNode? GuardResult(MemberAccessExpressionSyntax node, SyntaxNode? rewritten)
    {
        if (!_awaitGuard || !node.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            || node.Name.Identifier.ValueText != "Result"
            || rewritten is not MemberAccessExpressionSyntax rw
            || InNameof(node) || IsRefOperand(node) || !ExprMutable(node) || InConditionalAccessChain(node.Expression)
            || _model.GetSymbolInfo(node).Symbol is not IPropertySymbol
            || !Guardable(node.Expression, valueTask: false))
        {
            return rewritten;
        }

        return rw.WithExpression(GuardCall(rw.Expression, "GuardSync"));
    }

    private bool Guardable(ExpressionSyntax e, bool valueTask)
    {
        // A type name (`Task.CompletedTask`'s `Task`) has the type's type too; it is not a task.
        if (_model.GetTypeInfo(e).Type is not INamedTypeSymbol type || _model.GetSymbolInfo(e).Symbol is ITypeSymbol)
        {
            return false;
        }

        switch (type.OriginalDefinition.ToDisplayString())
        {
            case "System.Threading.Tasks.Task":
            case "System.Threading.Tasks.Task<TResult>":
                return true;
            case "System.Threading.Tasks.ValueTask":
            case "System.Threading.Tasks.ValueTask<TResult>":
                // MutantContext declares its ValueTask overloads under the same symbols.
                return valueTask && e.SyntaxTree.Options.PreprocessorSymbolNames.Any(s =>
                    s is "NETCOREAPP2_1_OR_GREATER" or "NETSTANDARD2_1_OR_GREATER");
            default:
                return false;
        }
    }

    private static ExpressionSyntax Unparenthesized(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p)
        {
            e = p.Expression;
        }

        return e;
    }

    private static readonly ExpressionSyntax GuardExpr = ParseExpression("global::Mutato.MutantContext.Guard");
    private static readonly ExpressionSyntax GuardSyncExpr = ParseExpression("global::Mutato.MutantContext.GuardSync");

    private static ExpressionSyntax GuardCall(ExpressionSyntax e, string guard = "Guard") =>
        InvocationExpression(
                guard == "Guard" ? GuardExpr : GuardSyncExpr,
                ArgumentList(SingletonSeparatedList(Argument(e.WithoutTrivia()))))
            .WithTriviaFrom(e);
}

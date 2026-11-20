using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

// E537 prototype: the await guard. Every wait on a task in target code goes through
// MutantContext.Guard, which hands the task straight back unless a mutant is active and a
// deadline armed, and otherwise completes with MutationTimeoutException when the deadline
// fires, so a mutant that leaves a task forever incomplete unwinds in-process instead of
// riding the overstay watchdog into a hard kill and respawn. Not a mutation: it adds no
// mutant and assigns no id, so the mutant set is the same with it on or off.
//
//   await x                      -> await Guard(x)                    (Task, Task<T>, ValueTask, ValueTask<T>)
//   await x.ConfigureAwait(b)    -> await Guard(x).ConfigureAwait(b)
//   t.GetAwaiter().GetResult()   -> Guard(t).GetAwaiter().GetResult() (Task, Task<T>)
//   t.Wait()                     -> Guard(t).Wait()
//   t.Result                     -> Guard(t).Result
//
// Not reached: custom awaitables, `await foreach` and `await using` (the compiler makes
// those awaits), sync waits on a ValueTask (blocking on an incomplete one is not allowed
// for every source, so a guard would change what it does), and waits in test code.
//
// On by default in the prototype; MUTATO_AWAIT_GUARD=0 turns it off. The variable is not
// in the instrument-cache stamp, so flip it only with a fresh obj/mutato.
sealed partial class SchemataRewriter
{
    private static readonly bool AwaitGuardOn = Environment.GetEnvironmentVariable("MUTATO_AWAIT_GUARD") != "0";

    public override SyntaxNode? VisitAwaitExpression(AwaitExpressionSyntax node)
    {
        var rw = (AwaitExpressionSyntax)base.VisitAwaitExpression(node)!;
        if (!AwaitGuardOn)
        {
            return rw;
        }

        if (Guardable(node.Expression, valueTask: true))
        {
            return rw.WithExpression(GuardCall(rw.Expression));
        }

        if (node.Expression is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } ma,
            }
            && rw.Expression is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } rma,
            } rinv
            && ma.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            && Guardable(ma.Expression, valueTask: true))
        {
            return rw.WithExpression(rinv.WithExpression(rma.WithExpression(GuardCall(rma.Expression))));
        }

        return rw;
    }

    // t.Wait() and t.GetAwaiter().GetResult() on a Task: the receiver goes through Guard, so a
    // thread blocked on a task the mutant never completes wakes when the deadline fires.
    private InvocationExpressionSyntax GuardSyncWait(InvocationExpressionSyntax node, InvocationExpressionSyntax rw)
    {
        if (!AwaitGuardOn || node.ArgumentList.Arguments.Count != 0
            || node.Expression is not MemberAccessExpressionSyntax ma
            || !ma.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            || rw.Expression is not MemberAccessExpressionSyntax rma
            || !ExprMutable(node))
        {
            return rw;
        }

        var name = ma.Name.Identifier.ValueText;
        if (name == "Wait" && rma.Name.Identifier.ValueText == "Wait" && Guardable(ma.Expression, valueTask: false))
        {
            return rw.WithExpression(rma.WithExpression(GuardCall(rma.Expression)));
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
            && Guardable(ima.Expression, valueTask: false))
        {
            return rw.WithExpression(
                rma.WithExpression(rinner.WithExpression(rima.WithExpression(GuardCall(rima.Expression)))));
        }

        return rw;
    }

    // t.Result on a Task<T>.
    private SyntaxNode? GuardResult(MemberAccessExpressionSyntax node, SyntaxNode? rewritten)
    {
        if (!AwaitGuardOn || !node.IsKind(SyntaxKind.SimpleMemberAccessExpression)
            || node.Name.Identifier.ValueText != "Result"
            || rewritten is not MemberAccessExpressionSyntax rw
            || InNameof(node) || IsRefOperand(node) || !ExprMutable(node)
            || _model.GetSymbolInfo(node).Symbol is not IPropertySymbol
            || !Guardable(node.Expression, valueTask: false))
        {
            return rewritten;
        }

        return rw.WithExpression(GuardCall(rw.Expression));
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

    private static ExpressionSyntax GuardCall(ExpressionSyntax e) =>
        InvocationExpression(
                ParseExpression("global::Mutato.MutantContext.Guard"),
                ArgumentList(SingletonSeparatedList(Argument(e.WithoutTrivia()))))
            .WithTriviaFrom(e);
}

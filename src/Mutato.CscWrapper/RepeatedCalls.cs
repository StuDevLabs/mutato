using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
/// Tables written one call at a time: <c>Map("URL", typeof(Uri), false); Map("GEO", typeof(Location), false); …</c>.
/// Unlike a collection of literals (DataTables.cs), each call is behaviour, so its mutants all run and all score. But a
/// table no test checks yields a few survivors for every row, and they are one thing to read, so the reports fold them
/// into one entry. The value matches Mutato.MutantIdioms.
/// </summary>
sealed partial class SchemataRewriter
{
    private readonly HashSet<BlockSyntax> _scannedForRepeats = new();
    private readonly Dictionary<StatementSyntax, string> _repeatedCalls = new();

    private string? RepeatedCallIdiom(SyntaxNode loc)
    {
        if (loc.FirstAncestorOrSelf<StatementSyntax>() is not ExpressionStatementSyntax
            {
                Parent: BlockSyntax block
            } call)
        {
            return null;
        }
        if (_scannedForRepeats.Add(block))
        {
            TagRepeats(block);
        }
        return _repeatedCalls.GetValueOrDefault(call);
    }

    // Each run of calls next to each other, of one method on one receiver, as long as a data table is.
    private void TagRepeats(BlockSyntax block)
    {
        var statements = block.Statements;
        for (var start = 0; start < statements.Count;)
        {
            var callee = RowCallee(statements[start]);
            var end = start + 1;
            while (callee is not null && end < statements.Count && RowCallee(statements[end]) == callee)
            {
                end++;
            }
            if (callee is not null && end - start > DataTableMinElements)
            {
                // The line tells two tables of one file apart.
                var line = statements[start].GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                for (var i = start; i < end; i++)
                {
                    _repeatedCalls[statements[i]] = $"repeated-call:{line}:{callee}";
                }
            }
            start = end;
        }
    }

    // What a statement calls, when it is a row: a call by name with arguments, all of them fixed values.
    private string? RowCallee(StatementSyntax statement) =>
        statement is ExpressionStatementSyntax
        {
            Expression: InvocationExpressionSyntax { ArgumentList.Arguments: { Count: > 0 } arguments } call
        }
        && CalleeName(call.Expression) is { } name
        && arguments.All(a => a.RefKindKeyword.IsKind(SyntaxKind.None) && IsRowValue(a.Expression))
            ? name
            : null;

    private static string? CalleeName(ExpressionSyntax called) => called switch
    {
        // Map<Uri>("URL") and Map<Location>("GEO") are rows of one table.
        GenericNameSyntax g => g.Identifier.Text,
        IdentifierNameSyntax n => n.Identifier.Text,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => ma.Name.Identifier.Text,
        MemberAccessExpressionSyntax ma when IsNameChain(ma.Expression) =>
            ma.Expression.WithoutTrivia() + "." + ma.Name.Identifier.Text,
        _ => null,
    };

    private bool IsRowValue(ExpressionSyntax e) =>
        IsDataValue(e) || e is TypeOfExpressionSyntax || _model.GetConstantValue(e).HasValue
        // A method handed over, not called: `Map("STATUS", ResolveStatus)`.
        || (IsNameChain(e) && _model.GetSymbolInfo(e) is var info
            && (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is IMethodSymbol);
}

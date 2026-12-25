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
                // Where the table starts tells two tables of one file apart, on one line too.
                var position = statements[start].SpanStart;
                for (var i = start; i < end; i++)
                {
                    _repeatedCalls[statements[i]] = $"repeated-call:{position}:{callee}";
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
        SimpleNameSyntax n => n.Identifier.Text,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => ma.Name.Identifier.Text,
        MemberAccessExpressionSyntax ma when ReceiverName(ma.Expression) is { } receiver =>
            receiver + "." + ma.Name.Identifier.Text,
        _ => null,
    };

    // As written: Cache<Uri> and Cache<Location> are two receivers, and a parameter can hide a field, so `Names` and
    // `this.Names` may be too.
    private static string? ReceiverName(ExpressionSyntax receiver) => receiver switch
    {
        ThisExpressionSyntax => "this",
        IdentifierNameSyntax n => n.Identifier.Text,
        MemberAccessExpressionSyntax { Name: IdentifierNameSyntax } ma when ReceiverName(ma.Expression) is { } owner =>
            owner + "." + ma.Name.Identifier.Text,
        _ => null,
    };

    private bool IsRowValue(ExpressionSyntax e) =>
        (IsDataValue(e) && !ReadsMutableStatic(e)) || e is TypeOfExpressionSyntax || _model.GetConstantValue(e).HasValue
        // A method handed over, not called: `Map("STATUS", ResolveStatus)`.
        || (IsNameChain(e) && _model.GetSymbolInfo(e) is var info
            && (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is IMethodSymbol);

    // A static the calls may change between rows is no fixed value.
    private bool ReadsMutableStatic(ExpressionSyntax e) =>
        e.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(n => _model.GetSymbolInfo(n).Symbol is
            IFieldSymbol { IsStatic: true, IsReadOnly: false, IsConst: false }
            or IPropertySymbol { IsStatic: true, SetMethod: not null });
}

namespace IqEscape;

public readonly record struct Row(int A, int B);

// Pins the G-99C escape (#99, #108): LINQ query syntax over an IQueryable has no lambda
// SYNTAX node, so InExpressionTree (keyed on LambdaExpressionSyntax) never fires and a
// binary/equality mutation injects a Sel() schema into a provider-translated expression
// tree -> runtime NotSupportedException, invisible to the compile backstop.
public static class Queries
{
    // Query syntax over an IQueryable: the `where` condition compiles to an
    // Expression<Func<Row,bool>> the provider must TRANSLATE. An injected Sel() schema
    // here is a runtime NotSupportedException the backstop cannot see -> the Equality
    // operator must be SUPPRESSED (the guard under test).
    public static IReadOnlyList<Row> QueryableEqual(IQueryable<Row> rows) =>
        (from x in rows where x.A == x.B select x).ToList();

    // Control: the SAME query syntax over an in-memory source compiles to real delegates
    // and mutates correctly. The guard must NOT touch it — proving it is IQueryable-keyed,
    // not "any query clause".
    public static IReadOnlyList<Row> EnumerableEqual(IEnumerable<Row> rows) =>
        (from x in rows where x.A == x.B select x).ToList();
}

using System.Collections;
using System.Linq.Expressions;

namespace IqEscape.Tests;

// A deliberately strict IQueryable provider modelled on a real LINQ provider (EF Core,
// LINQ-to-SQL, …): it TRANSLATES a small known vocabulary (member access, constants,
// binary/comparison operators) and REJECTS any CLR method call inside a predicate or
// selector with NotSupportedException. It never client-evaluates arbitrary calls, so an
// injected Mutato.MutantContext.Sel(...) surfaces as a runtime NotSupportedException —
// exactly the G-99C / #99 escape. Supports Where + identity Select over one element type,
// which is all the fixture exercises.
public sealed class StrictQueryable<T> : IQueryable<T>, IQueryProvider
{
    private readonly IReadOnlyList<T> _source;

    public StrictQueryable(IReadOnlyList<T> source) : this(source, null) { }

    private StrictQueryable(IReadOnlyList<T> source, Expression? expression)
    {
        _source = source;
        Expression = expression ?? Expression.Constant(this);
    }

    public Type ElementType => typeof(T);
    public Expression Expression { get; }
    public IQueryProvider Provider => this;

    public IEnumerator<T> GetEnumerator() => Interpret(Expression).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // The provider "chains" — every Queryable.Where/Select over this element type stays
    // the same T here (the fixture never projects to a new type).
    public IQueryable<TElement> CreateQuery<TElement>(Expression expression) =>
        (IQueryable<TElement>)(object)new StrictQueryable<T>(_source, expression);

    public IQueryable CreateQuery(Expression expression) => new StrictQueryable<T>(_source, expression);

    public TResult Execute<TResult>(Expression expression) => (TResult)(object)Interpret(expression);
    public object Execute(Expression expression) => Interpret(expression);

    private IEnumerable<T> Interpret(Expression e)
    {
        switch (e)
        {
            case ConstantExpression { Value: StrictQueryable<T> }:
                return _source;

            case MethodCallExpression m when m.Method.DeclaringType == typeof(Queryable):
                var src = Interpret(m.Arguments[0]);
                switch (m.Method.Name)
                {
                    case "Where":
                        var predicate = ExtractLambda(m.Arguments[1]);
                        Translate(predicate.Body);   // throws on any untranslatable CLR call
                        return src.Where((Func<T, bool>)predicate.Compile());
                    case "Select":
                        var selector = ExtractLambda(m.Arguments[1]);
                        Translate(selector.Body);
                        return src.Select((Func<T, T>)selector.Compile());
                    default:
                        throw new NotSupportedException($"unsupported query operator '{m.Method.Name}'");
                }

            default:
                throw new NotSupportedException($"cannot translate expression '{e.NodeType}'");
        }
    }

    private static LambdaExpression ExtractLambda(Expression arg) => arg switch
    {
        UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression l } => l,
        LambdaExpression l => l,
        ConstantExpression { Value: LambdaExpression l } => l,
        _ => throw new NotSupportedException($"expected a lambda argument, got '{arg.NodeType}'"),
    };

    private static void Translate(Expression body) => new TranslationGuard().Visit(body);

    // Rejects any method call in a translated predicate/selector — an injected Sel() call
    // (or any CLR method the provider can't map) is a NotSupportedException, never client
    // evaluation.
    private sealed class TranslationGuard : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node) =>
            throw new NotSupportedException(
                $"the query provider cannot translate the CLR method '{node.Method.DeclaringType?.Name}.{node.Method.Name}'");
    }
}

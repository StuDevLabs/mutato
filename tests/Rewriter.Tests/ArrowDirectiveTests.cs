namespace Rewriter.Tests;

/// <summary>
/// An expression-bodied member with a preprocessor directive inside it, between the signature
/// and the end of the expression. The recursion guard turns <c>=> e;</c> into
/// <c>{ GuardStack(); return e; }</c>, which drops the <c>=></c> token and resets the
/// expression's leading trivia; a directive held there went with them, and the file no longer
/// compiled (CS1027 <c>#endif directive expected</c>, or a cascade). The backstop then reverted
/// the whole file: CsvHelper lost all 791 mutants of <c>CsvWriter.cs</c>, and
/// <c>CsvRow.cs</c> and <c>CsvValue.cs</c> with it.
/// </summary>
public class ArrowDirectiveTests
{
    // CsvRow.cs: the constraint clause sits in #if NET … #endif, so `#endif` is the leading
    // trivia of the `=>` token.
    private const string ConstraintInDirective = """
        using System;

        namespace Probe;

        public static class Rows
        {
            public static int Width<T>(T value, int extra)
        #if NET
                where T : IComparable<T>
        #endif
                => value.GetHashCode() + extra;
        }
        """;

    // CsvValue.cs: the body itself is split by #if NET / #else / #endif, so `#if NET` is the
    // leading trivia of the expression.
    private const string BodyInDirective = """
        using System;

        namespace Probe;

        public static class Kinds
        {
            public static bool IsEnum<T>(int n) =>
        #if NET
                n > 3;
        #else
                typeof(T).IsEnum;
        #endif

            public static int After(int n) => n + 1;
        }
        """;

    // CsvWriter.cs: an operand of a || chain sits in #if NET … #else … #endif, so `#if NET` is
    // the leading trivia of a `||` token and `#endif` that of the `;`.
    private const string OperandInDirective = """
        using System;

        namespace Probe;

        public static class Types
        {
            public static bool IsDateOrTime<T>() =>
                typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateTimeOffset)
        #if NET
                || typeof(T) == typeof(TimeSpan) || typeof(T) == typeof(Guid)
        #else
                || typeof(T) == typeof(string)
        #endif
                ;

            public static int After(int n) => n + 1;
        }
        """;

    [Test]
    public async Task A_directive_between_operands_survives_the_rewrite()
    {
        var r = Snippets.Rewrite(OperandInDirective);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.MethodName == "After")).IsGreaterThan(0).Because(r.Dump());
    }

    [Test]
    public async Task A_directive_before_the_arrow_survives_the_rewrite()
    {
        var r = Snippets.Rewrite(ConstraintInDirective);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.MethodName == "Width")).IsGreaterThan(0).Because(r.Dump());
    }

    [Test]
    public async Task A_directive_inside_the_expression_body_survives_the_rewrite()
    {
        var r = Snippets.Rewrite(BodyInDirective);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.MethodName == "IsEnum")).IsGreaterThan(0).Because(r.Dump());
        await Assert.That(r.Catalog.Count(m => m.MethodName == "After")).IsGreaterThan(0).Because(r.Dump());
    }
}

namespace Rewriter.Tests;

/// <summary>
/// The rewriter tags a Return mutant of a fluent overload, one that hands back what it was called on, with the
/// <c>fluent-return</c> idiom, so the reports can fold a file's survivors into one row (#575). Stateless's
/// <c>StateConfiguration</c> (<c>return this;</c>) and FluentValidation's <c>DefaultValidatorOptions</c>
/// (<c>return rule;</c> from an extension method) yield one near-identical survivor per overload. Any other
/// returned value, including a parameter that is not the receiver, stays untagged.
/// </summary>
public class FluentReturnIdiomTests
{
    private const string Fluent = """
        #nullable disable
        namespace Probe;

        public class Builder
        {
            private int _n;
            public Builder Add(int n) { _n += n; return this; }
            public Builder Twice() => (this);
            public Builder Fresh() => new Builder();
            public Builder Pass(Builder other) { return other; }
        }

        public interface IRule { }

        public static class RuleExtensions
        {
            public static IRule WithMessage(this IRule rule, string message) { return rule; }
            public static IRule Then(this IRule rule, IRule next) => next;
            public static IRule Plain(IRule rule) => rule;
            public static int Same(this int n) => n;
            public static string Echo(this string s) => s;
        }
        """;

    private static string? Idiom(Rewritten r, string method) =>
        r.In(method).Single(m => m.Category == "Return").Idiom;

    [Test]
    public async Task Return_this_and_an_extension_receiver_are_fluent_returns()
    {
        var r = Snippets.Rewrite(Fluent);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Idiom(r, "Add")).IsEqualTo("fluent-return").Because(r.Dump());
        await Assert.That(Idiom(r, "Twice")).IsEqualTo("fluent-return").Because(r.Dump());
        await Assert.That(Idiom(r, "WithMessage")).IsEqualTo("fluent-return").Because(r.Dump());
    }

    [Test]
    public async Task Any_other_returned_value_is_not_a_fluent_return()
    {
        var r = Snippets.Rewrite(Fluent);

        await Assert.That(Idiom(r, "Fresh")).IsNull().Because(r.Dump());
        await Assert.That(Idiom(r, "Pass")).IsNull().Because(r.Dump());
        // The second parameter of an extension method, and the first of a plain static method, aren't receivers.
        await Assert.That(Idiom(r, "Then")).IsNull().Because(r.Dump());
        await Assert.That(Idiom(r, "Plain")).IsNull().Because(r.Dump());
        // A receiver of a value type or string is replaced by 0 or "", not null: not the "→ null" idiom.
        await Assert.That(r.In("Same").Concat(r.In("Echo")).Where(m => m.Category == "Return")).IsNotEmpty()
            .Because(r.Dump());
        await Assert.That(r.In("Same").Concat(r.In("Echo")).Where(m => m.Idiom is not null)).IsEmpty()
            .Because(r.Dump());
        await Assert.That(r.Catalog.Where(m => m.Category != "Return" && m.Idiom is not null)).IsEmpty();
    }
}

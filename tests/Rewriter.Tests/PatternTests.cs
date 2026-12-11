using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// The pattern rows: pattern operators (category <c>Pattern</c>, default-on) flip
/// <c>is</c> ↔ <c>is not</c> and <c>and</c> ↔ <c>or</c>; <c>--pattern-constants</c>
/// (category <c>PatternConstant</c>, gated, the C# half of the F# row) blanks a string or char
/// constant inside a pattern.
///
/// A switch is the site for its arms' mutants and each mutant carries a copy of it, so a
/// copy that does not bind (a subsumed arm, a duplicate case label, a switch statement that
/// stops being exhaustive) would revert the whole file. Those are refused at the seam, and
/// every refusal here is compiled with the backstop off, not argued.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class PatternTests
{
    private static Rewritten Both(string source) =>
        Snippets.Rewrite(source, gated: [GatedOperator.PatternConstants]);

    private static string[] Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category is "Pattern" or "PatternConstant")
            .Select(m => $"{m.Category} | {m.Symbol} | {m.Replacement}").Order().ToArray();

    private static int Id(Rewritten r, string method, string symbol, string replacement) =>
        r.In(method).Single(m => m.Symbol == symbol && m.Replacement == replacement).Id;

    private const string Tests = """
        namespace Probe;

        public enum Kind { A, B, C }

        public sealed record Point(int X, int Y);

        public static class Api
        {
            public static int Type(object o) { if (o is string) return 1; return 0; }
            public static int Constant(int n) { if (n is 3) return 1; return 0; }
            public static int Relational(int n) { if (n is > 0) return 1; return 0; }
            public static int Null(object? o) { if (o is null) return 1; return 0; }
            public static int NotNull(object? o) { if (o is not null) return 1; return 0; }
            public static int Range(int n) { if (n is > 0 and < 10) return 1; return 0; }
            public static int Either(object o) { if (o is int or long) return 1; return 0; }
            public static int Tag(string s) { if (s is "ul" or "ol") return 1; return 0; }
            public static int Letter(char c) { if (c is 'x') return 1; return 0; }
            public static int Kinds(Kind k) { if (k is Kind.A or Kind.B) return 1; return 0; }
        }
        """;

    [Test]
    public async Task Pattern_constants_are_closed_by_default_and_pattern_operators_are_on()
    {
        var closed = Snippets.Rewrite(Tests);
        await Assert.That(closed.Catalog.Where(m => m.Category == "PatternConstant")).IsEmpty()
            .Because(closed.Dump());
        await Assert.That(closed.Catalog.Where(m => m.Category == "Pattern")).IsNotEmpty();

        var open = Snippets.Rewrite(Tests, gated: [GatedOperator.PatternConstants]);
        await Assert.That(open.Catalog.Where(m => m.Category == "PatternConstant")).IsNotEmpty();
    }

    [Test]
    public async Task Is_expressions_are_flipped_and_their_constants_blanked()
    {
        var r = Both(Tests);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Type")).IsEquivalentTo(new[] { "Pattern | is -> is not | not string" });
        await Assert.That(Rows(r, "Constant")).IsEquivalentTo(new[] { "Pattern | is -> is not | not 3" });
        await Assert.That(Rows(r, "Relational")).IsEquivalentTo(new[] { "Pattern | is -> is not | not > 0" });
        await Assert.That(Rows(r, "Null")).IsEquivalentTo(new[] { "Pattern | is -> is not | not null" });
        await Assert.That(Rows(r, "NotNull")).IsEquivalentTo(new[] { "Pattern | is not -> is | null" });
        await Assert.That(Rows(r, "Range")).IsEquivalentTo(new[]
        {
            "Pattern | and -> or | > 0 or < 10",
            "Pattern | is -> is not | not (> 0 and < 10)",
        }).Because(r.Dump());
        // `int and long` can never match (CS8518): refused, so the or -> and flip is absent.
        // A type alternative is not a constant: nothing to blank.
        await Assert.That(Rows(r, "Either")).IsEquivalentTo(new[]
        {
            "Pattern | is -> is not | not (int or long)",
        }).Because(r.Dump());
        await Assert.That(Rows(r, "Tag")).IsEquivalentTo(new[]
        {
            "Pattern | is -> is not | not (\"ul\" or \"ol\")",
            "PatternConstant | or-alternative constant -> \"\" | \"\"",
            "PatternConstant | or-alternative constant -> \"\" | \"\"",
        }).Because(r.Dump());
        await Assert.That(Rows(r, "Letter")).IsEquivalentTo(new[]
        {
            "Pattern | is -> is not | not 'x'",
            "PatternConstant | constant -> '\\0' | '\\0'",
        }).Because(r.Dump());
        // A named constant is not a literal (F#'s law), and `or` -> `and` between two
        // constants is the never-matching mutant, refused.
        await Assert.That(Rows(r, "Kinds")).IsEquivalentTo(new[]
        {
            "Pattern | is -> is not | not (Kind.A or Kind.B)",
        }).Because(r.Dump());
    }

    [Test]
    public async Task Each_mutant_does_what_its_row_says()
    {
        var r = Both(Tests);
        var asm = r.LoadMutated();

        int Call(string m, object? arg) => (int)Snippets.Call(asm, "Probe.Api", m, arg)!;

        await Assert.That(Call("Tag", "ol")).IsEqualTo(1);
        var blanks = r.In("Tag").Where(m => m.Category == "PatternConstant").OrderBy(m => m.StartColumn).ToList();
        await Assert.That(Activation.With(blanks[0].Id, () => Call("Tag", "ul"))).IsEqualTo(0);
        await Assert.That(Activation.With(blanks[0].Id, () => Call("Tag", "ol"))).IsEqualTo(1);
        await Assert.That(Activation.With(blanks[1].Id, () => Call("Tag", "ol"))).IsEqualTo(0);

        var flip = Id(r, "Range", "and -> or", "> 0 or < 10");
        await Assert.That(Call("Range", 20)).IsEqualTo(0);
        await Assert.That(Activation.With(flip, () => Call("Range", 20))).IsEqualTo(1);

        var notNull = Id(r, "NotNull", "is not -> is", "null");
        await Assert.That(Activation.With(notNull, () => Call("NotNull", null))).IsEqualTo(1);
    }

    // `and` binds tighter than `or`, so a flip whose text would re-associate is
    // parenthesised. Without the parentheses `> 0 or < 10 and not 5` is
    // `> 0 or (< 10 and not 5)`, true at 5.
    private const string Precedence = """
        namespace Probe;

        public static class Api
        {
            public static int Chain(int n) { if (n is > 0 and < 10 and not 5) return 1; return 0; }
            public static int Ors(object o) { if (o is int or long or string) return 1; return 0; }
        }
        """;

    [Test]
    public async Task A_flip_that_would_reassociate_is_parenthesised()
    {
        var r = Snippets.Rewrite(Precedence);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Chain")).IsEquivalentTo(new[]
        {
            "Pattern | and -> or | (> 0 or < 10)",
            "Pattern | and -> or | > 0 and < 10 or not 5",
            "Pattern | is -> is not | not (> 0 and < 10 and not 5)",
        }).Because(r.Dump());

        var asm = r.LoadMutated();
        var inner = Id(r, "Chain", "and -> or", "(> 0 or < 10)");
        await Assert.That(Activation.With(inner, () => (int)Snippets.Call(asm, "Probe.Api", "Chain", 5)!)).IsEqualTo(0);
        await Assert.That(Activation.With(inner, () => (int)Snippets.Call(asm, "Probe.Api", "Chain", 50)!)).IsEqualTo(
            1);
    }

    // Shapes Stryker mutates (docs/REALWORLD-HTML2MARKDOWN.md):
    // string constants inside property patterns, in switch arms that declare a variable.
    private const string Switches = """
        namespace Probe;

        public sealed class El
        {
            public El(string name) { LocalName = name; }
            public string LocalName { get; }
        }

        public static class Api
        {
            public static string Inline(object node) => node switch
            {
                string text => text,
                El { LocalName: "em" or "i" } element => "_" + element.LocalName,
                El { LocalName: "br" } => "\n",
                El element => element.LocalName,
                _ => "",
            };

            public static int Nested(El e) => e.LocalName is "ul" or "ol" ? 1 : 0;

            public static int Labels(string s)
            {
                switch (s)
                {
                    case "a":
                        return 1;
                    case "b" or "c":
                        return 2;
                    default:
                        return 0;
                }
            }
        }
        """;

    [Test]
    public async Task Switch_arms_and_case_labels_are_mutated_through_a_copy_of_the_switch()
    {
        var r = Both(Switches);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Inline")).IsEquivalentTo(new[]
        {
            "PatternConstant | constant -> \"\" | \"\"",
            "PatternConstant | or-alternative constant -> \"\" | \"\"",
            "PatternConstant | or-alternative constant -> \"\" | \"\"",
        }).Because(r.Dump());
        await Assert.That(Rows(r, "Labels")).IsEquivalentTo(new[]
        {
            "PatternConstant | constant -> \"\" | \"\"",
            "PatternConstant | or-alternative constant -> \"\" | \"\"",
            "PatternConstant | or-alternative constant -> \"\" | \"\"",
        }).Because(r.Dump());

        var asm = r.LoadMutated();

        string Inline(string name) => (string)Snippets.Call(
                asm,
                "Probe.Api",
                "Inline",
                new object[] { new Probe(asm, name).Value })!;

        await Assert.That(Inline("i")).IsEqualTo("_i");
        var i = r.In("Inline").Where(m => m.Symbol.StartsWith("or-alternative")).OrderBy(m => m.StartColumn).Last().Id;
        await Assert.That(Activation.With(i, () => Inline("i"))).IsEqualTo("i");
        await Assert.That(Activation.With(i, () => Inline("em"))).IsEqualTo("_em");

        int Labels(string s) => (int)Snippets.Call(asm, "Probe.Api", "Labels", s)!;

        var a = r.In("Labels").Single(m => m.Symbol == "constant -> \"\"").Id;
        await Assert.That(Labels("a")).IsEqualTo(1);
        await Assert.That(Activation.With(a, () => Labels("a"))).IsEqualTo(0);
        await Assert.That(Activation.With(a, () => Labels("c"))).IsEqualTo(2);
    }

    private sealed class Probe(System.Reflection.Assembly asm, string name)
    {
        public object Value
        {
            get;
        } = Activator.CreateInstance(asm.GetType("Probe.El", true)!, name)!;
    }

    private const string Combinators = """
        namespace Probe;

        public sealed record P(int X, int Y);

        public static class Api
        {
            public static int Quadrant(P p) => p switch
            {
                { X: > 0 } and { Y: > 0 } => 1,
                _ => 0,
            };

            public static int Section(P p)
            {
                switch (p)
                {
                    case { X: > 0 } or { Y: > 0 }:
                        return 1;
                    default:
                        return 0;
                }
            }
        }
        """;

    [Test]
    public async Task Combinators_flip_in_switch_arms_and_case_patterns()
    {
        var r = Snippets.Rewrite(Combinators);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Quadrant")).IsEquivalentTo(new[]
            {
                "Pattern | and -> or | { X: > 0 } or { Y: > 0 }"
            })
            .Because(r.Dump());
        await Assert.That(Rows(r, "Section")).IsEquivalentTo(new[]
            {
                "Pattern | or -> and | { X: > 0 } and { Y: > 0 }"
            })
            .Because(r.Dump());
    }

    // ---------------------------------------------------------------- refusals

    private const string Designations = """
        namespace Probe;

        public static class Api
        {
            public static int Declared(object o) { if (o is string s) return s.Length; return 0; }
            public static int Property(object o) { if (o is string { Length: > 2 } s) return s.Length; return 0; }
            public static int Empty(object o) { if (o is not { } x) return 0; return x.GetHashCode(); }
            public static int List(int[] xs) { if (xs is [var head, ..]) return head; return 0; }
            public static int Out(Dictionary<string, string> d) => d.TryGetValue("k", out var v) is true ? v.Length : 0;

            // The arm's own `and` declares: `string s or { Length: > 0 }` is CS8780.
            public static int Arm(object o) => o switch
            {
                string s and { Length: > 0 } => s.Length,
                _ => 0,
            };
        }
        """;

    [Test]
    public async Task A_pattern_that_declares_a_variable_is_refused()
    {
        var r = Both(Designations);
        await Snippets.AssertMutatedCompiles(r);
        foreach (var method in new[] { "Declared", "Property", "Empty", "List", "Out", "Arm" })
        {
            await Assert.That(Rows(r, method)).IsEmpty().Because(method + "\n" + r.Dump());
        }
    }

    private const string Subsumption = """
        namespace Probe;

        public static class Api
        {
            // and -> or matches every int, so `_` is subsumed: CS8510.
            public static int Arm(int n) => n switch
            {
                > 0 and < 10 => 1,
                _ => 0,
            };

            // and -> or subsumes `case 20`: CS8120.
            public static int Case(int n)
            {
                switch (n)
                {
                    case > 0 and < 10:
                        return 1;
                    case 20:
                        return 2;
                    default:
                        return 0;
                }
            }

            // "a" -> "" duplicates the "" arm: CS8510.
            public static int Blank(string s) => s switch
            {
                "a" => 1,
                "" => 2,
                _ => 0,
            };

            // "a" -> "" duplicates `case "":` — CS0152.
            public static int Label(string s)
            {
                switch (s)
                {
                    case "a":
                        return 1;
                    case "":
                        return 2;
                    default:
                        return 0;
                }
            }

            // Exhaustive over char with no default, so the method's end is unreachable.
            // 'a' -> '\0' leaves 'a' unmatched and the end reachable: CS0161.
            public static int Exhaustive(char c)
            {
                switch (c)
                {
                    case < 'a' or 'a':
                        return 0;
                    case > 'a':
                        return 1;
                }
            }
        }
        """;

    [Test]
    public async Task A_switch_copy_that_would_not_bind_is_refused()
    {
        var r = Both(Subsumption);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Arm")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "Case")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "Blank")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "Label")).IsEmpty().Because(r.Dump());
        // The or -> and flip (`< 'a' and 'a'`, never matches) and the blank both break
        // exhaustiveness; dropping `< 'a'` does too.
        await Assert.That(Rows(r, "Exhaustive")).IsEmpty().Because(r.Dump());
    }

    private const string Contexts = """
        namespace Probe;

        public static class Api
        {
            // The Return family already offers `!(o is null)` here.
            public static bool Returned(object? o) => o is null;
            public static bool Block(object? o) { return (o is null); }

            public static int Directive(int n)
            {
                switch (n)
                {
        #if DEBUG
                    case 1:
                        return 1;
        #endif
                    case 2 or 3:
                        return 2;
                    default:
                        return 0;
                }
            }

            public static int Table(string s) => s switch
            {
                "a" => 1, "b" => 2, "c" => 3, "d" => 4, "e" => 5,
                "f" => 6, "g" => 7, "h" => 8, "i" => 9,
                _ => 0,
            };
        }
        """;

    [Test]
    public async Task Returned_values_directives_and_tables_are_refused()
    {
        var r = Both(Contexts);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Returned")).IsEmpty().Because(r.Dump());
        await Assert.That(r.In("Returned").Where(m => m.Category == "Return")).IsNotEmpty();
        await Assert.That(Rows(r, "Block")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "Directive")).IsEmpty().Because(r.Dump());
        // Nine constants: a dispatch table, declined as F# declines it.
        await Assert.That(Rows(r, "Table")).IsEmpty().Because(r.Dump());
    }
}

[NotInParallel(Activation.NotInParallelGroup)]
public class PatternReviewTests
{
    private static string[] Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category is "Pattern" or "PatternConstant")
            .Select(m => $"{m.Category} | {m.Symbol} | {m.Replacement}").Order().ToArray();

    private const string NeverMatch = """
        namespace Probe;

        public static class Api
        {
            public static int TypeTest(int n) { if (n is int) return 1; return 0; }
            public static int Relational(int n) { if (n is >= int.MinValue) return 1; return 0; }
        }
        """;

    [Test]
    public async Task A_flip_that_can_never_match_is_refused()
    {
        var r = Snippets.Rewrite(NeverMatch);
        await Snippets.AssertMutatedCompiles(r);
        // `>= int.MinValue` always matches an int, so its complement never does (CS8518).
        await Assert.That(Rows(r, "Relational")).IsEmpty().Because(r.Dump());
        // The older type test: `n is int` flips to `n is not int`, the same CS8518.
        await Assert.That(Rows(r, "TypeTest")).IsEmpty().Because(r.Dump());
    }

    // A switch expression is target-typed: `Pick(s switch { … => 1, _ => 2 })` converts its
    // arms to short. A ternary of two copies has the natural type int instead, so the
    // schema alone, with no mutant active, would pick Pick(long).
    private const string TargetTyped = """
        namespace Probe;

        public static class Api
        {
            public static string Pick(short x) => "short";
            public static string Pick(long x) => "long";
            public static string Call(string s) => Pick(s switch { "a" => 1, _ => 2 });
            public static int Natural(string s) => s switch { "a" => 1, _ => 2 };
        }
        """;

    [Test]
    public async Task A_target_typed_switch_is_refused()
    {
        var r = Snippets.Rewrite(TargetTyped, gated: [GatedOperator.PatternConstants]);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Call")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "Natural")).IsNotEmpty().Because(r.Dump());
        await Assert.That(Snippets.Call(r.LoadMutated(), "Probe.Api", "Call", "a")).IsEqualTo("short");
    }

    // Return refuses `!(e)` where the value assigns an out parameter (CS0177), so it offers
    // no negation here and the flip must not be suppressed on its behalf.
    private const string OutReturn = """
        namespace Probe;

        public static class Api
        {
            public static bool Read(string s, out int value) => int.TryParse(s, out value) is true;
        }
        """;

    [Test]
    public async Task A_returned_test_that_writes_an_out_parameter_keeps_its_flip()
    {
        var r = Snippets.Rewrite(OutReturn);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.In("Read").Where(m => m.Category == "Return")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "Read")).IsEquivalentTo(new[] { "Pattern | is -> is not | not true" })
            .Because(r.Dump());
    }

    // `kind is Kind.A` parses as the older binary `is`, but a name that binds to no type
    // binds as a constant: the test is `kind == Kind.A`, not `kind is Kind`. Its flip
    // negates the constant, so a value that misses it now matches.
    private const string NamedConstants = """
        namespace Probe;

        public enum Kind { A, B }

        public static class Api
        {
            private const int Limit = 3;

            public static int Score(Kind kind) => kind is Kind.A ? 2 : 1;
            public static int ScoreMaybe(Kind? kind) => kind is Kind.A ? 2 : 1;
            public static int ScoreObject(object o) => o is Kind.A ? 2 : 1;
            public static int AtLimit(int n) => n is Limit ? 2 : 1;
        }
        """;

    [Test]
    public async Task A_binary_is_against_a_named_constant_flips_the_constant_not_its_type()
    {
        var r = Snippets.Rewrite(NamedConstants);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Score")).IsEquivalentTo(new[] { "Pattern | is -> is not | not Kind.A" })
            .Because(r.Dump());
        await Assert.That(Rows(r, "ScoreMaybe")).IsEquivalentTo(new[] { "Pattern | is -> is not | not Kind.A" })
            .Because(r.Dump());
        await Assert.That(Rows(r, "ScoreObject")).IsEquivalentTo(new[] { "Pattern | is -> is not | not Kind.A" })
            .Because(r.Dump());
        await Assert.That(Rows(r, "AtLimit")).IsEquivalentTo(new[] { "Pattern | is -> is not | not Limit" })
            .Because(r.Dump());

        var asm = r.LoadMutated();
        var kindB = Enum.ToObject(asm.GetType("Probe.Kind")!, 1);

        int Call(string m, object? arg) => (int)Snippets.Call(asm, "Probe.Api", m, arg)!;

        int Flipped(string m, object? arg) =>
            Activation.With(r.In(m).Single(x => x.Category == "Pattern").Id, () => Call(m, arg));

        foreach (var m in new[] { "Score", "ScoreMaybe", "ScoreObject" })
        {
            await Assert.That(Call(m, kindB)).IsEqualTo(1).Because(m);
            await Assert.That(Flipped(m, kindB)).IsEqualTo(2).Because(m);
        }

        await Assert.That(Flipped("ScoreMaybe", null)).IsEqualTo(2);
        await Assert.That(Call("AtLimit", 5)).IsEqualTo(1);
        await Assert.That(Flipped("AtLimit", 5)).IsEqualTo(2);
    }

    private const string TypeTestCompatibility = """
        namespace Probe;

        public sealed class Alpha { }
        public sealed class Beta { }

        public static class Api
        {
            public static int IncompatibleValue(int n) { if (n is string) return 1; return 0; }
            public static int IncompatibleSealed(Alpha a) { if (a is Beta) return 1; return 0; }
            public static int DynamicPattern(object o) { if (o is dynamic) return 1; return 0; }
            public static int NullableMatch(int? n) { if (n is int) return 1; return 0; }
            public static int NullableMismatch(int? n) { if (n is string) return 1; return 0; }
            public static int SameReferenceType(string? s) { if (s is string) return 1; return 0; }
            public static int MaxBound(int n) { if (n is <= int.MaxValue) return 1; return 0; }
            public static int FloatMinBound(double d) { if (d is >= double.MinValue) return 1; return 0; }
        }
        """;

    [Test]
    public async Task Type_test_and_relational_flips_respect_pattern_compatibility_and_bounds()
    {
        var r = Snippets.Rewrite(TypeTestCompatibility);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "IncompatibleValue")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "IncompatibleSealed")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "DynamicPattern")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "NullableMismatch")).IsEmpty().Because(r.Dump());
        await Assert.That(Rows(r, "MaxBound")).IsEmpty().Because(r.Dump());

        await Assert.That(Rows(r, "NullableMatch")).IsEquivalentTo(new[] { "Pattern | is -> is not | not int" })
            .Because(r.Dump());
        await Assert.That(Rows(r, "SameReferenceType")).IsEquivalentTo(new[] { "Pattern | is -> is not | not string" })
            .Because(r.Dump());
        await Assert.That(Rows(r, "FloatMinBound"))
            .IsEquivalentTo(new[] { "Pattern | is -> is not | not >= double.MinValue" })
            .Because(r.Dump());
    }
}

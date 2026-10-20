namespace Rewriter.Tests;

/// <summary>
/// The return-value family (#412, roadmap tranche 1 row 1) — the operator that replaces a
/// returned value with the one a caller who never checks it could not tell apart: a bool
/// negated, a number zeroed, a string emptied, a nullable reference nulled. Default-on since
/// it was measured (docs/wayfinder/RETURN-VALUE.md). Three things are pinned here:
///
/// 1. <b>Every class lands at every return shape</b> — a block <c>return</c>, an expression
///    body, and the awaited value of <c>async Task&lt;T&gt;</c> / <c>ValueTask&lt;T&gt;</c> —
///    so coding style does not decide whether a method's answer is checked.
/// 2. <b>The returned expression is still evaluated.</b> The roadmap's V claim is that the
///    mutant "kills only when the caller asserts the return"; a mutant that also skipped the
///    call producing the value would be killed by any test that sees its side effect, which
///    is a different (and already-offered) question.
/// 3. <b>Every refusal compiles.</b> The shapes that cannot take a replacement (a ref return,
///    a non-nullable reference, a lambda whose return type comes from its own body) and the
///    shapes where the replacement is already there (<c>return 0</c>) or another operator
///    already emits it (<c>return true</c>, <c>return a == b</c>) are compiled, not argued.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ReturnValueTests
{
    private const string Returns = """
        namespace Probe;

        public sealed class Widget
        {
            private readonly List<int> _items = new();
            public string Label = "w";

            // expression-bodied property and a block-bodied get accessor
            public bool HasItems => _items.Any();
            public int Total { get { return _items.Sum(); } }

            // indexer
            public int this[int i] => _items[i] + 1;

            public void Add(int n) => _items.Add(n);
        }

        public static class Bools
        {
            public static bool Block(int n) { return n % 2 == 0 && n > 0; }
            public static bool Arrow(string s) => s.Contains('x');
            public static async Task<bool> AsyncTask(string s) { await Task.Yield(); return s.Contains('x'); }
            public static async ValueTask<bool> AsyncValueTask(string s) { await Task.Yield(); return s.Contains('y'); }
        }

        public static class Numbers
        {
            public static int Block(int n) { return n * 2; }
            public static long Arrow(int n) => n + 1L;
            public static async Task<double> AsyncTask(double d) { await Task.Yield(); return d / 2; }
            public static async ValueTask<decimal> AsyncValueTask(decimal m) { await Task.Yield(); return m * 3; }
        }

        public static class Strings
        {
            public static string Block(string s) { return s.Trim(); }
            public static string Arrow(int n) => n.ToString();
            public static async Task<string> AsyncTask(string s) { await Task.Yield(); return s.ToUpperInvariant(); }
            public static async ValueTask<string> AsyncValueTask(string s) { await Task.Yield(); return s.ToLowerInvariant(); }
        }

        public static class References
        {
            public static Widget? Block(int n) { return new Widget(); }
            public static object? Arrow(int n) => new Widget();
            public static async Task<Widget?> AsyncTask() { await Task.Yield(); return new Widget(); }
            public static async ValueTask<int[]?> AsyncValueTask() { await Task.Yield(); return new[] { 1 }; }

            // a type parameter constrained to a class, annotated nullable
            public static T? Pick<T>(T a) where T : class => a;
        }

        public static class Members
        {
            public static int Local(int n)
            {
                return Twice(n) + 1;
                int Twice(int k) => k * 2;
            }

            // a lambda whose return type is its TARGET's — Where's predicate is Func<T, bool>
            public static int[] Evens(int[] xs) => xs.Where(x => x % 2 == 0 || x > 100).ToArray();

            // an explicitly typed delegate slot
            public static int Apply(int n)
            {
                Func<int, int> f = x => x * 3;
                return f(n);
            }
        }
        """;

    private static IEnumerable<string> Rows(Rewritten r, string type) =>
        r.Catalog.Where(m => m.Category == "Return" && m.DeclaringType == "Probe." + type)
            .Select(m => $"{m.MethodName}: {m.Symbol} => {m.Replacement}");

    [Test]
    public async Task A_bool_return_is_negated_at_every_return_shape()
    {
        var r = Snippets.Rewrite(Returns);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Bools")).IsEquivalentTo(new[]
        {
            "Block: return e -> return !(e) => !(n % 2 == 0 && n > 0)",
            "Arrow: return e -> return !(e) => !(s.Contains('x'))",
            "AsyncTask: return e -> return !(e) => !(s.Contains('x'))",
            "AsyncValueTask: return e -> return !(e) => !(s.Contains('y'))",
        }).Because(r.Dump());
    }

    [Test]
    public async Task A_numeric_return_is_zeroed_at_every_return_shape()
    {
        var r = Snippets.Rewrite(Returns);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Numbers")).IsEquivalentTo(new[]
        {
            "Block: return e -> return 0 => 0",
            "Arrow: return e -> return 0 => 0",
            "AsyncTask: return e -> return 0 => 0",
            "AsyncValueTask: return e -> return 0 => 0",
        }).Because(r.Dump());
    }

    [Test]
    public async Task A_string_return_is_emptied_at_every_return_shape()
    {
        var r = Snippets.Rewrite(Returns);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Strings")).IsEquivalentTo(new[]
        {
            "Block: return e -> return \"\" => \"\"",
            "Arrow: return e -> return \"\" => \"\"",
            "AsyncTask: return e -> return \"\" => \"\"",
            "AsyncValueTask: return e -> return \"\" => \"\"",
        }).Because(r.Dump());
    }

    [Test]
    public async Task A_nullable_reference_return_is_nulled_at_every_return_shape()
    {
        var r = Snippets.Rewrite(Returns);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "References")).IsEquivalentTo(new[]
        {
            "Block: return e -> return null => null",
            "Arrow: return e -> return null => null",
            "AsyncTask: return e -> return null => null",
            "AsyncValueTask: return e -> return null => null",
            "Pick: return e -> return null => null",
        }).Because(r.Dump());
    }

    [Test]
    public async Task Properties_accessors_indexers_local_functions_and_target_typed_lambdas_are_return_sites()
    {
        var r = Snippets.Rewrite(Returns);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Widget")).IsEquivalentTo(new[]
        {
            "get_HasItems: return e -> return !(e) => !(_items.Any())",
            "get_Total: return e -> return 0 => 0",
            "get_Item: return e -> return 0 => 0",
        }).Because(r.Dump());

        // The local function's `k * 2` and the lambdas' bodies report under the member that
        // declares them, the same outward walk every other operator's Describe does.
        await Assert.That(Rows(r, "Members")).IsEquivalentTo(new[]
        {
            "Local: return e -> return 0 => 0",
            "Local: return e -> return 0 => 0",
            "Evens: return e -> return !(e) => !(x % 2 == 0 || x > 100)",
            "Apply: return e -> return 0 => 0",
            "Apply: return e -> return 0 => 0",
        }).Because(r.Dump());
    }

    // Shapes the operator must NOT touch, each compiled. Every method here
    // returns a value; none of them may emit a Return row.
    private const string Refused = """
        using System.Linq.Expressions;

        namespace Probe;

        public sealed class Widget { }

        public static class AlreadyDefault
        {
            private const int Zero = 0;
            public static int Int() { return 0; }
            public static long Long() => 0L;
            public static uint Unsigned() => 0u;
            public static double Double() { return 0.0; }
            public static int Named() => Zero;
            public static int Defaulted() => default;
            public static string Empty() { return ""; }
            public static string EmptyField() => string.Empty;
            public static Widget? Null() { return null; }
            public static object? DefaultRef() => default;
            public static Widget? NullCast() => (Widget?)null;
            public static bool DefaultBool() => default;
        }

        // Another shipped operator already emits exactly this mutant at the root of the
        // returned expression, so a second row would be a duplicate, not a new question.
        public static class AlreadyOffered
        {
            public static bool True() { return true; }               // Boolean: true -> false
            public static bool Not(bool b) => !b;                     // Unary: !b -> b
            public static bool Eq(int a, int b) => a == b;            // Equality: == -> !=
            public static bool NotEq(string a, string b) => a != b;   // Equality: != -> ==
            public static bool Less(int a, int b) => (a < b);         // Comparison: < -> >=
            public static string Text() { return "abc"; }            // String: "abc" -> ""
        }

        public static class NotACoveredType
        {
            private static readonly int[] Store = { 1, 2 };
            public static ref int Ref() => ref Store[0];
            public static ref readonly int RefReadonly() { return ref Store[1]; }
            public static IEnumerable<int> Iterator(int n) { yield return n * 2; }
            public static Widget NonNullable() => new Widget();
            public static int[] NonNullableArray() { return new[] { 1 }; }
            public static T Identity<T>(T x) => x;
            public static T? Unconstrained<T>(T x) => x;
            public static int? NullableValue(int n) => n + 1;
            public static char Char(string s) => s[0];
            public static DateTime When(DateTime d) => d.AddDays(1);
            public static dynamic Dyn(int n) => n + 1;
            public static async Task Void() { await Task.Yield(); return; }
            public static byte Narrowed() => 5;
            public static int Throws() => throw new InvalidOperationException();
            // a declaration inside the value would be declared twice by the schema
            public static bool Declares(object o) => o is string s && s.Length > 2;

            // target-typed: no type of their own to hand to Evaluated (OpenTelemetry.Api's
            // BaggagePropagator, E44, reverted whole by `return new(buffer.Slice(0, n));`)
            public static string FromSpan(ReadOnlySpan<char> s) { return new(s); }
            public static Widget? Made() => new();
            public static int[]? Collection() => [1, 2];
            public static string Either(bool c, char[] a) => c ? new(a) : new('x', 2);
            public static Widget? Pick(int n) => n switch { 0 => null, _ => new() };
        }

        // Any constant is a valid hash, so `return 0` is an equivalent mutant.
        public sealed class Hashed : IEqualityComparer<string>
        {
            public int Id;
            public override int GetHashCode() => Id * 397;
            public override bool Equals(object? o) => Id == (o as Hashed)?.Id;
            public bool Equals(string? a, string? b) => a == b;
            public int GetHashCode(string s) { return StringComparer.Ordinal.GetHashCode(s); }
            // a hash helper by any other name (OpenTelemetry.Api's TracerKey.GetTagsHashCode)
            private static int GetTagsHashCode(int[] tags) { var h = 17; foreach (var t in tags) h = h * 31 + t; return h; }
        }

        // A fluent API hands back the object its caller already holds, so `null` is seen only
        // by a test that chains — which library suites almost never do (75 of Cake.Core's 108
        // survivors, E44). Refused for the null class; nothing else applies to a reference.
        // Nullable-oblivious, as Cake.Core is: in an enabled context these return types are
        // non-nullable and would be refused for that reason instead.
        #nullable disable
        public class Builder
        {
            public List<string> Steps = new();
            public Builder Then(string s) { Steps.Add(s); return this; }
        }

        public static class BuilderExtensions
        {
            public static Builder Does(this Builder b, string s) { b.Steps.Add(s); return b; }
            public static Builder DoesTwice(this Builder b, string s) => b.Does(s).Does(s);
            public static T With<T>(this T b, string s) where T : Builder { b.Steps.Add(s); return b; }
        }

        // A Task returned without `async` is the task itself, not its value: nulling it is a
        // crash at the caller's await, not a changed answer.
        public static class Tasks
        {
            public static Task<int> FromResult(int n) => Task.FromResult(n + 1);
            public static Task Completed() { return Task.CompletedTask; }
        }
        #nullable restore

        public static class Placeholder
        {
        }

        public static class Lambdas
        {
            // return type inferred from the body: Select's TResult, a `var` local's natural
            // type, and an explicit generic call — none of them are mutated
            public static int[] Doubled(int[] xs) => xs.Select(x => x * 2).ToArray();
            public static int[] Natural(int n)
            {
                var f = () => n + 1;
                _ = f();
                return new[] { 1 };
            }
            public static int[] Generic(int n)
            {
                _ = Run(() => n * 2);
                _ = Run(delegate { return n * 3; });
                return new[] { 1 };
            }
            private static T Run<T>(Func<T> f) => f();

            // an expression tree must never carry a Sel() call
            public static Expression<Func<int, int>> Tree() => x => x * 2;
        }
        """;

    [Test]
    public async Task Refused_shapes_emit_nothing_and_compile()
    {
        var r = Snippets.Rewrite(Refused);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Category == "Return").Select(m => $"{m.DeclaringType}.{m.MethodName}: {m.Symbol}"))
            .IsEmpty().Because(r.Dump());
    }

    [Test]
    public async Task A_returned_expression_spanning_a_preprocessor_directive_is_refused()
    {
        // Shouldly's Numerics.IsNumericType (E44): a directive is leading trivia of the NEXT
        // token, so `#if` lands inside the returned expression and its `#endif` on the `;`
        // outside it. Copying the expression into the schema copies an unbalanced `#if`, and
        // the backstop reverted the whole file — 115 innocent mutants with it. Only an ACTIVE
        // branch is inside the expression: an inactive one is disabled text on the `;`, the
        // value is clean, and it is mutated like any other.
        const string Directive = """
            namespace Probe;

            public static class Api
            {
                public static bool IsNumber(object? o)
                {
                    return o is int or long
            #if !NEVER_DEFINED
                        or Half
            #endif
                        ;
                }

                public static int Size(int n)
                {
                    return n
            #if NEVER_DEFINED
                        + 1
            #endif
                        ;
                }
            }
            """;

        var r = Snippets.Rewrite(Directive);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Api")).IsEquivalentTo(new[] { "Size: return e -> return 0 => 0" }).Because(r.Dump());
    }

    [Test]
    public async Task Nullable_oblivious_reference_returns_are_nulled()
    {
        // Outside a nullable context every reference type permits null, so the annotation
        // test must not demand a `?` the source could not have written.
        const string Oblivious = """
            #nullable disable
            namespace Probe;

            public sealed class Widget { }

            public static class Api
            {
                public static Widget Make() => new Widget();
                public static string Text(int n) => n.ToString();

                // an extension method that transforms, not a fluent one: the receiver's type
                // shares a generic definition with the return type, but it is not the same type
                public static IEnumerable<string> Names(this IEnumerable<int> xs) => xs.Select(x => x.ToString());
            }
            """;

        var r = Snippets.Rewrite(Oblivious);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Api")).IsEquivalentTo(new[]
        {
            "Make: return e -> return null => null",
            "Text: return e -> return \"\" => \"\"",
            "Names: return e -> return null => null",
        }).Because(r.Dump());
    }

    [Test]
    public async Task An_activated_mutant_changes_the_returned_value_and_keeps_the_side_effects()
    {
        const string Live = """
            namespace Probe;

            public static class Api
            {
                public static int Calls;
                private static int Count(int n) { Calls++; return n + 7; }

                public static bool IsBig(int n) => n > 10 && n < 100;
                public static int Next(int n) => Count(n);
                public static string Name(int n) { return "n" + n.ToString(); }
                public static object? Box(int n) => (object)n;
            }
            """;

        var r = Snippets.Rewrite(Live);
        await Snippets.AssertMutatedCompiles(r);
        var asm = r.LoadMutated();
        int Id(string method) => r.In(method).Single(m => m.Category == "Return").Id;

        // inactive: the original behaviour, byte for byte
        await Assert.That((bool)Snippets.Call(asm, "Probe.Api", "IsBig", 50)!).IsTrue();
        await Assert.That(Snippets.Call(asm, "Probe.Api", "Next", 1)).IsEqualTo(8);

        await Assert.That((bool)Activation.With(Id("IsBig"), () => Snippets.Call(asm, "Probe.Api", "IsBig", 50))!).IsFalse();
        await Assert.That(Activation.With(Id("Name"), () => Snippets.Call(asm, "Probe.Api", "Name", 3))).IsEqualTo("");
        await Assert.That(Activation.With(Id("Box"), () => Snippets.Call(asm, "Probe.Api", "Box", 3))).IsNull();

        // the numeric mutant returns zero AND still made the call that produced the value
        var calls = asm.GetType("Probe.Api")!.GetField("Calls")!;
        calls.SetValue(null, 0);
        await Assert.That(Activation.With(Id("Next"), () => Snippets.Call(asm, "Probe.Api", "Next", 1))).IsEqualTo(0);
        await Assert.That(calls.GetValue(null)).IsEqualTo(1);
    }
}

using System.Reflection;
using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// A String mutant inside a constant concatenation (<c>"a" + "b"</c>). csc folds the original to
/// one string, which costs nothing at run time, so the schema has to keep every path a folded
/// constant: one arm per mutant round the whole concatenation, not a ternary per literal, which
/// makes the <c>+</c> allocate on every call with no mutant active. What is pinned here:
///
/// 1. <b>The mutant set is the literals' own</b>: one String row per literal, as before.
/// 2. <b>Each mutant sees its own replacement only</b>, the original none.
/// 3. <b>No mutant active, nothing allocates</b>: the call returns the same interned constant.
/// 4. <b>The shapes that cannot fold keep a schema per literal</b>: a concatenation with a
///    non-constant operand, one with a directive inside, one with a conditional inside, and
///    one too long to copy per arm.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ConstantConcatTests
{
    private const string Source = """
        namespace Probe;

        public static class Api
        {
            public static string Two() => "Value must be positive. " + "Pass a number above zero.";

            public static string Three() => "a" + ("b" + "c");

            public static string WithEmpty() => "a" + "";

            public static string WithConst() => Prefix + "b";

            private const string Prefix = "p-";

            public static string Interpolated() => $"{Prefix}x" + "y";

            public static string Mixed(string s) => "a" + "b" + s;

            public static bool Compared(string s) => s == "a" + "b";

            public static string Argument(int value) => Validate(value, "Value must be positive. " + "Pass a number above zero.");

            private static string Validate(int value, string message) => value > 0 ? message : "";

            public static string Directive() => "a"
        #if NET
                + "b"
        #endif
                ;
        }
        """;

    private static string Call(Assembly asm, string method, params object?[] args) =>
        (string)Snippets.Call(asm, "Probe.Api", method, args)!;

    private static List<CatalogMutant> Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "String").OrderBy(m => m.Id).ToList();

    [Test]
    public async Task Offers_one_String_mutant_per_literal_of_the_concatenation()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Two").Select(m => m.Symbol).ToArray())
            .IsEquivalentTo(["\"Value must be po…\" -> \"\"", "\"Pass a number ab…\" -> \"\""])
            .Because(r.Dump());
        await Assert.That(Rows(r, "Three").Count).IsEqualTo(3).Because(r.Dump());
        await Assert.That(Rows(r, "WithEmpty").Select(m => m.Replacement).ToArray())
            .IsEquivalentTo(["\"\"", "\"Mutato mutato mutato!\""])
            .Because(r.Dump());
        await Assert.That(Rows(r, "WithConst").Count).IsEqualTo(1).Because(r.Dump());
    }

    [Test]
    public async Task Each_mutant_replaces_only_its_own_literal()
    {
        var r = Snippets.Rewrite(Source);
        var asm = r.LoadMutated();

        async Task Expect(string method, object?[] args, params string[] values)
        {
            var rows = Rows(r, method);
            await Assert.That(Call(asm, method, args)).IsEqualTo(values[0]);
            for (var i = 0; i < rows.Count; i++)
            {
                await Assert.That(Activation.With(rows[i].Id, () => Call(asm, method, args)))
                    .IsEqualTo(values[i + 1]).Because($"{method} under {rows[i].Symbol}");
            }
        }

        await Expect("Two", [],
            "Value must be positive. Pass a number above zero.",
            "Pass a number above zero.",
            "Value must be positive. ");
        await Expect("Three", [], "abc", "bc", "ac", "ab");
        await Expect("WithEmpty", [], "a", "", "aMutato mutato mutato!");
        await Expect("WithConst", [], "p-b", "p-");
        await Expect("Interpolated", [], "p-xy", "p-x");
        await Expect("Mixed", ["!"], "ab!", "b!", "a!");
        await Expect("Directive", [], "ab", "b", "a");

        var compared = Rows(r, "Compared");
        await Assert.That((bool)Snippets.Call(asm, "Probe.Api", "Compared", "ab")!).IsTrue();
        await Assert.That(
                Activation.With(compared[0].Id, () => (bool)Snippets.Call(asm, "Probe.Api", "Compared", "b")!))
            .IsTrue();
        await Assert.That(
                Activation.With(compared[1].Id, () => (bool)Snippets.Call(asm, "Probe.Api", "Compared", "a")!))
            .IsTrue();
    }

    [Test]
    public async Task With_no_mutant_active_the_concatenation_is_one_constant_and_allocates_nothing()
    {
        var r = Snippets.Rewrite(Source);
        var api = r.LoadMutated().GetType("Probe.Api", throwOnError: true)!;
        var two = api.GetMethod("Two")!.CreateDelegate<Func<string>>();
        var argument = api.GetMethod("Argument")!.CreateDelegate<Func<int, string>>();

        for (var i = 0; i < 100; i++)
        {
            _ = two();
            _ = argument(i + 1);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            _ = two();
            _ = argument(i + 1);
        }

        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsEqualTo(0L);
        await Assert.That(ReferenceEquals(two(), two())).IsTrue();
        await Assert.That(ReferenceEquals(argument(1), argument(2))).IsTrue();
    }

    [Test]
    public async Task A_concatenation_too_long_to_copy_per_arm_keeps_a_schema_per_literal()
    {
        var piece = new string('x', 40_000);
        var r = Snippets.Rewrite($$"""
            namespace Probe;

            public static class Api
            {
                public static string Long() => "{{piece}}" + "y";
            }
            """);
        await Snippets.AssertMutatedCompiles(r);
        var asm = r.LoadMutated();
        var rows = Rows(r, "Long");

        await Assert.That(rows.Count).IsEqualTo(2).Because(r.Dump());
        await Assert.That(Call(asm, "Long")).IsEqualTo(piece + "y");
        await Assert.That(Activation.With(rows[0].Id, () => Call(asm, "Long"))).IsEqualTo("y");
        await Assert.That(Activation.With(rows[1].Id, () => Call(asm, "Long"))).IsEqualTo(piece);
        await Assert.That(r.Mutated.SyntaxTrees.Sum(t => t.ToString().Split(piece).Length - 1)).IsEqualTo(1);
    }

    [Test]
    public async Task Many_short_literals_too_long_to_copy_per_arm_keep_a_schema_per_literal()
    {
        var operands = string.Join(" + ", Enumerable.Repeat("\"\"", 1000));
        var r = Snippets.Rewrite($$"""
            namespace Probe;

            public static class Api
            {
                public static string Many() => {{operands}};
            }
            """);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(Rows(r, "Many").Count).IsEqualTo(1000);
        await Assert.That(r.Mutated.SyntaxTrees.Sum(t => t.Length)).IsLessThan(1_000_000);
    }

    [Test]
    public async Task An_expression_too_deep_for_a_small_stack_keeps_its_mutants()
    {
        // The default stack is 8 MB on Linux and 1.5 MB on macOS and Windows, so the thread asks for a small one.
        var operands = string.Join(" + ", Enumerable.Repeat("\"\"", 1000));
        Rewritten? r = null;
        Exception? thrown = null;
        var small = new Thread(() =>
        {
            try
            {
                r = Snippets.Rewrite($$"""
                    namespace Probe;

                    public static class Api
                    {
                        public static string Many() => {{operands}};
                    }
                    """);
            }
            catch (Exception e)
            {
                thrown = e;
            }
        }, maxStackSize: 512 * 1024);
        small.Start();
        small.Join();

        await Assert.That(thrown).IsNull();
        await Assert.That(Rows(r!, "Many").Count).IsEqualTo(1000).Because(string.Join("\n", r!.Log));
        await Snippets.AssertMutatedCompiles(r);
    }

    [Test]
    public async Task A_deep_expression_in_one_of_several_files_keeps_its_mutants()
    {
        // The second file's ids are shifted past the first's, which walks the deep tree again.
        var operands = string.Join(" + ", Enumerable.Repeat("\"\"", 1000));
        var r = Snippets.Rewrite(new Dictionary<string, string>
        {
            ["First.cs"] = "public static class First { public static int Add(int a, int b) => a + b; }",
            ["Second.cs"] = $"public static class Second {{ public static string Many() => {operands}; }}",
        });

        await Assert.That(Rows(r, "Many").Count).IsEqualTo(1000).Because(string.Join("\n", r.Log));
        await Snippets.AssertMutatedCompiles(r);
    }

    // A conditional folds too (`true ? "b" : "c"`), but one schema round the whole
    // concatenation would test every mutant's flag, the unchosen branch's among them, and
    // put the condition's operators in a constant, where `1 / (1 - 1)` is a compile error.
    [Test]
    public async Task A_concatenation_with_a_conditional_keeps_a_schema_per_site()
    {
        var r = Snippets.Rewrite("""
            namespace Probe;

            public static class Api
            {
                public static string Chosen() => "a" + (true ? "b" : "c");

                public static string Divided() => "a" + (1 / (1 + 1) == 0 ? "b" : "c");
            }
            """);
        await Snippets.AssertMutatedCompiles(r);
        var asm = r.LoadMutated();

        var unchosen = Rows(r, "Chosen").Single(m => m.Symbol.StartsWith("\"c\""));
        var reached = Activation.With(unchosen.Id, () =>
        {
            Mutato.MutantContext.BeginReach(perTest: false);
            _ = Call(asm, "Chosen");
            return Mutato.MutantContext.ActiveReached;
        });
        await Assert.That(reached).IsFalse().Because(r.Dump());

        var minus = r.In("Divided").Single(m => m.Symbol.Replace(" ", "") == "+->-");
        await Assert.That(() => Activation.With(minus.Id, () => Call(asm, "Divided")))
            .Throws<TargetInvocationException>().Because(r.Dump());
    }

    [Test]
    public async Task Constant_contexts_get_no_mutants()
    {
        var r = Snippets.Rewrite("""
            namespace Probe;

            public static class Api
            {
                public const string Joined = "a" + "b";

                [System.Obsolete("a" + "b")]
                public static string Old() => "";

                public static int Arm(string s) => s switch { "a" + "b" => 1, _ => 0 };

                public static string Defaulted(string s = "a" + "b") => s;
            }
            """);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog.Where(m => m.Symbol.Contains("\"a\"") || m.Symbol.Contains("\"b\"")).ToArray())
            .IsEmpty().Because(r.Dump());
    }
}

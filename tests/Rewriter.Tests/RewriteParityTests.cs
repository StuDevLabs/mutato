using System.Reflection;
using System.Text;

namespace Rewriter.Tests;

// In-process ports of the pure-rewrite E2E fixtures (the former Engine.Tests
// RewriteParityTests + tests/fixtures/*): same corpus code, same invariants, driven
// through the real RewriteCore/SchemataRewriter over in-memory compilations instead of
// a 4-subprocess mutato run per scenario. Snippets.AssertMutatedCompiles replaces the
// MUTATO_NO_BACKSTOP=1 stance — the rewriter must not OFFER an uncompilable mutant,
// and here that failure is a named diagnostic list instead of a reverted fixture.

/// <summary>
/// Statement schemata shape (the Brighter dangling-else incident): brace-less
/// if/else, for, while and using bodies must still CARRY their statement-family
/// mutants (a rewriter that dodged the construct would pass parity while silently
/// losing operators), and instrumentation must not change inactive behaviour.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class BracelessIfElseTests
{
    private const string Source = """
        namespace BracelessIfElse;

        // Everything here is deliberately brace-less; the missing braces ARE the corpus.
        public sealed class Registry
        {
            private readonly Dictionary<string, List<string>> _map = new();

            // The exact incident shape: brace-less if/else whose THEN branch is a void-call
            // statement and whose ELSE adds the first entry. With the dangling-else bug,
            // `else` binds to the schema and every NEW key is dropped.
            public void Register(string key, string handler)
            {
                if (_map.TryGetValue(key, out var list))
                    list.Add(handler);
                else
                    _map.Add(key, new List<string> { handler });
            }

            public IReadOnlyList<string> Handlers(string key) =>
                _map.TryGetValue(key, out var l) ? l : [];
        }

        public sealed class Session(List<string> log) : IDisposable
        {
            public void Touch() => log.Add("touch");
            public void Dispose() => log.Add("dispose");
        }

        public static class Braceless
        {
            // Brace-less if / else if / else, void-call statement in every branch.
            public static string Bucket(int x, List<string> log)
            {
                if (x < 0)
                    log.Add("neg");
                else if (x == 0)
                    log.Add("zero");
                else
                    log.Add("pos");
                return log[^1];
            }

            // Brace-less if/else whose THEN is a compound assignment.
            public static int Balance(int x)
            {
                var acc = 100;
                if (x > 0)
                    acc += x;
                else
                    acc -= 1;
                return acc;
            }

            // Brace-less for body: compound assignment.
            public static int SumTo(int n)
            {
                var total = 0;
                for (var i = 1; i <= n; i++)
                    total += i;
                return total;
            }

            // Brace-less while body: ++ statement.
            public static int Advance(int n)
            {
                var i = 0;
                while (i < n)
                    i++;
                return i;
            }

            // Brace-less using body: void-call statement.
            public static List<string> UseOnce()
            {
                var log = new List<string>();
                using (var s = new Session(log))
                    s.Touch();
                return log;
            }
        }
        """;

    // One observable transcript across every corpus method — the dangling-else bug
    // shows up here as a baseline (ActiveId == 0) divergence, exactly like the 48
    // Brighter tests did, without a test suite in the loop.
    private static string Probe(Assembly asm)
    {
        var sb = new StringBuilder();
        var reg = asm.GetType("BracelessIfElse.Registry", throwOnError: true)!;
        var o = Activator.CreateInstance(reg)!;
        var register = reg.GetMethod("Register")!;
        register.Invoke(o, ["k", "h1"]);
        register.Invoke(o, ["k", "h2"]); // existing key: the then-branch
        register.Invoke(o, ["j", "h3"]); // new key: the else the bug silently dropped
        var handlers = reg.GetMethod("Handlers")!;
        sb.Append("k=").AppendJoin(',', (IReadOnlyList<string>)handlers.Invoke(o, ["k"])!);
        sb.Append(";j=").AppendJoin(',', (IReadOnlyList<string>)handlers.Invoke(o, ["j"])!);
        foreach (var x in new[] { -3, 0, 4 })
        {
            sb.Append($";Bucket({x})=").Append(
                Snippets.Call(asm, "BracelessIfElse.Braceless", "Bucket", x, new List<string>()));
        }

        sb.Append(";Balance(5)=").Append(Snippets.Call(asm, "BracelessIfElse.Braceless", "Balance", 5));
        sb.Append(";Balance(-5)=").Append(Snippets.Call(asm, "BracelessIfElse.Braceless", "Balance", -5));
        sb.Append(";SumTo(4)=").Append(Snippets.Call(asm, "BracelessIfElse.Braceless", "SumTo", 4));
        sb.Append(";Advance(3)=").Append(Snippets.Call(asm, "BracelessIfElse.Braceless", "Advance", 3));
        sb.Append(";UseOnce=").AppendJoin(
            ',',
            (List<string>)Snippets.Call(asm, "BracelessIfElse.Braceless", "UseOnce")!);
        return sb.ToString();
    }

    [Test]
    public async Task Statement_schemata_engage_on_braceless_bodies_and_stay_inert_at_baseline()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        // Register (then + else), Bucket (3 branches), UseOnce (using body) = 6 void-call removals.
        await Assert.That(r.Catalog.Count(m => m.Category == "BlockRemoval") >= 6).IsTrue().Because(
            "expected >= 6 BlockRemoval mutants in brace-less statement positions, got:\n" + r.Dump());
        // Balance (+=, -=), SumTo (+=) compound assignments; Advance's i++ statement.
        await Assert.That(r.Catalog.Count(m => m.Category == "Assignment") >= 3).IsTrue().Because(
            "expected >= 3 Assignment mutants, got:\n" + r.Dump());
        await Assert.That(r.Catalog).Contains(m => m.Category == "Update");

        // Invariant A at unit scale: instrumented, no active mutant == pristine.
        await Assert.That(Probe(r.LoadMutated())).IsEqualTo(Probe(r.LoadPristine())).Because(
            "instrumentation changed inactive behaviour (the dangling-else incident class)");
    }
}

/// <summary>
/// Out-var scope: `M(out var x);` as a statement must get NO removal mutant — the
/// StmtGuard block would shrink x's scope (CS0103 far from the schema; pre-fix, the
/// unattributable error reverted the whole file). The file must KEEP its other mutants.
/// </summary>
public class OutVarCallTests
{
    private const string Source = """
        namespace OutVarCall;

        public static class Outs
        {
            private static void Seed(out int v) => v = 41;

            public static int Bump()
            {
                Seed(out var x);
                return x + 1;
            }

            public static int Twice()
            {
                Seed(out var y);
                y += 1;
                return y * 2;
            }
        }
        """;

    [Test]
    public async Task No_removal_mutant_for_out_var_statements_and_file_keeps_its_mutants()
    {
        var r = Snippets.Rewrite(Source);
        // The compile check is the old CS0103 net: a removal that shrank x's scope
        // fails right here, with the diagnostic named.
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog).DoesNotContain(m => m.Category == "BlockRemoval");
        await Assert.That(r.Catalog).Contains(m => m.Category == "Arithmetic" && m.Replacement == "x - 1");
        await Assert.That(r.Catalog).Contains(m => m.Category == "Assignment" && m.Replacement == "y -= 1;");
        await Assert.That(r.Catalog).Contains(m => m.Category == "Arithmetic" && m.Replacement == "y / 2");
    }
}

/// <summary>
/// Static-data-table collapse (A3) and its "effectively immutable by target type"
/// extension: each large all-literal DATA collection collapses to ONE DataTable HOM;
/// mutable-typed and sub-threshold tables keep mutating element-by-element.
/// </summary>
public class DataTableTests
{
    private const string Source = """
        namespace DataTable;

        using System;
        using System.Collections.Generic;

        public static class Tables
        {
            // (1) static readonly reference table (collection initializer) -> ONE DataTable HOM.
            private static readonly HashSet<string> Stop = new()
            {
                "a", "able", "about", "across", "after", "all", "almost", "also", "am", "among",
            };
            public static bool IsStop(string w) => Stop.Contains(w);

            // (2) IReadOnlyList<int> LOCAL literal table — author-declared immutable -> collapses.
            public static int SumFirstTwo()
            {
                IReadOnlyList<int> t = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
                return t[0] + t[1];
            }

            // (3) ReadOnlySpan<char> LOCAL via collection expression — read-only ref struct -> collapses.
            public static int VowelCount(string s)
            {
                ReadOnlySpan<char> vowels = ['a', 'e', 'i', 'o', 'u', 'A', 'E', 'I', 'O', 'U'];
                int n = 0;
                foreach (var c in s)
                {
                    if (vowels.IndexOf(c) >= 0)
                    {
                        n++;
                    }
                }
                return n;
            }

            // (4) BARE mutable-typed local (var -> string[]) — NOT collapsed; each entry still
            //     gets its own String mutant.
            public static string Pick(int i)
            {
                var table = new[] { "aa", "bb", "cc", "dd", "ee", "ff", "gg", "hh", "ii", "jj" };
                return table[i];
            }

            // (5) sub-threshold static table — NOT collapsed (below DataTableMinElements).
            private static readonly string[] Small = { "x", "y", "z" };
            public static bool IsSmall(string w) => Array.IndexOf(Small, w) >= 0;

            // (6) static readonly DICTIONARY/indexer lookup table whose values are small
            //     records built from string literals — DATA, not logic: ONE DataTable HOM,
            //     and none of the key/value literals may become an individual String mutant.
            public sealed record Schema(string Type, string? Format = null);
            private static readonly Dictionary<string, Schema> TypeSchemas = new()
            {
                ["bool"] = new("boolean"),
                ["int"] = new("integer"),
                ["long"] = new("integer"),
                ["float"] = new("number"),
                ["double"] = new("number"),
                ["string"] = new("string"),
                ["datetime"] = new("string", "date-time"),
                ["guid"] = new("string", "uuid"),
                ["uri"] = new("string", "uri"),
            };
            public static string SchemaType(string key) => TypeSchemas[key].Type;
        }
        """;

    [Test]
    public async Task Static_and_readonly_typed_tables_collapse_to_one_hom_others_stay_per_element()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        // Four DATA contexts collapse to one HOM each: the static HashSet reference table,
        // the IReadOnlyList<int> local, the ReadOnlySpan<char> local, and the dictionary
        // `{ [k] = new(...) }` lookup table (A3 dictionary form).
        await Assert.That(r.Catalog.Count(m => m.Category == "DataTable")).IsEqualTo(4).Because(r.Dump());
        // The bare mutable string[] local (10) and the sub-threshold Small table (3) must
        // NOT collapse — every entry keeps its own String mutant. The dictionary's ~12
        // value literals must add NONE — exactly 13 total pins the collapse.
        await Assert
            .That(r.Catalog.Count(m => m.Category == "String" && m.Replacement == "\"\""))
            .IsEqualTo(13)
            .Because(r.Dump());
    }
}

/// <summary>
/// LINQ sibling-swap arity rules (Brighter InternalBus, CS1501) and the result-type
/// trap (Count -> LongCount through a var local -> distant CS0266/CS1503).
/// </summary>
public class LinqEdgesTests
{
    private const string Source = """
        namespace LinqEdges;

        public static class Edges
        {
            // Predicate-less Any(): All() requires a predicate, so NO 'Any -> All' swap.
            public static bool HasItems(int[] xs) => xs.Any();

            // Predicated Any/All swap IS valid and must still be offered.
            public static bool HasPositive(int[] xs) => xs.Any(x => x > 0);

            // Count() must get NO swap at all: LongCount changes the result type.
            public static int HowMany(int[] xs) => xs.Count();

            // The distant-breakage shape: a var local fed by Count(), consumed as an int
            // argument two statements later.
            public static string Describe(int[] xs)
            {
                var n = xs.Count();
                var label = "n=";
                return Render(label, n);
            }

            private static string Render(string label, int n) => label + n;

            // First(pred) <-> Last(pred) keeps matching arity and must still be offered.
            public static int FirstBig(int[] xs) => xs.First(x => x > 10);
        }
        """;

    [Test]
    public async Task Sibling_swaps_respect_arity_and_result_type()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        var linq = r.Catalog.Where(m => m.Category == "Linq").ToList();
        // Predicate-less Any() has no All() sibling (would be CS1501).
        await Assert.That(linq).DoesNotContain(m => m.Replacement.Contains("xs.All()"));
        // Count() offers no swap at all (LongCount changes the result type).
        await Assert.That(r.Catalog).DoesNotContain(m => m.Replacement.Contains("LongCount"));
        // Predicated swaps must still be offered.
        await Assert.That(linq).Contains(m => m.Replacement.Contains("xs.All(x => x > 0)"));
        await Assert.That(linq).Contains(m => m.Replacement.Contains("xs.Last(x => x > 10)"));
        // And the file kept its non-LINQ mutants (no whole-file loss).
        await Assert.That(r.Catalog).Contains(m => m.Category == "String");
        await Assert.That(r.Catalog).Contains(m => m.Category == "Comparison");
    }
}

/// <summary>
/// Bare type filters vs generic display names: "Ns.Box" must match "Ns.Box&lt;T&gt;"
/// (pre-fix, every mutant in a generic type was silently dropped) while still
/// EXCLUDING non-matching siblings (not degrading to match-all).
/// </summary>
public class GenericTypeFilterTests
{
    private const string Box = """
        namespace GenericTypeFilter;

        public struct Box<T>
        {
            public int Count;

            public bool AtLeast(int n) => Count >= n;   // Comparison mutant
            public int Grow() => Count + 1;             // Arithmetic mutant
        }
        """;

    private const string Plain = """
        namespace GenericTypeFilter;

        public static class Plain
        {
            public static int Double(int x) => x * 2;   // must not appear under a Box filter
        }
        """;

    [Test]
    public async Task Bare_type_filter_scopes_a_generic_type_and_excludes_siblings()
    {
        var r = Snippets.Rewrite(
            new Dictionary<string, string> { ["Box.cs"] = Box, ["Plain.cs"] = Plain },
            typeFilter: RewriteCore.TypeFilter("GenericTypeFilter.Box"));
        await Snippets.AssertMutatedCompiles(r);

        // The generic type is reachable (was 0 rows before the fix)…
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "AtLeast" && m.Category == "Comparison");
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "Grow" && m.Category == "Arithmetic");
        // …and the filter still scopes: the non-generic sibling is excluded (a match-all
        // regression — stripping generics off both sides too aggressively — would leak it).
        await Assert.That(r.Catalog).DoesNotContain(m => m.File.EndsWith("Plain.cs"));
    }
}

/// <summary>
/// Compound-assignment swap type-gate (#96/#106): the swap is only emitted where the
/// SWAPPED operator compiles — numeric `n += 1` still swaps, string concat and a type
/// with `operator +` but no `operator -` are suppressed (both would be CS0019).
/// </summary>
public class CompoundSwapGateTests
{
    private const string Source = """
        namespace CompoundSwapGate;

        public readonly struct Accumulator
        {
            public int Total { get; }
            public Accumulator(int total) => Total = total;

            // operator + only, deliberately no operator - : `acc -= n` does not compile.
            public static Accumulator operator +(Accumulator a, int n) => new(a.Total + n);
        }

        public static class Ops
        {
            public static int Numeric(int seed)
            {
                var n = seed;
                n += 1;             // numeric -> swap `n -= 1;` is valid -> offered
                return n;
            }

            public static string Concat(string seed)
            {
                var s = seed;
                s += "x";           // string concat -> swap `s -= "x"` is CS0019 -> suppressed
                return s;
            }

            public static int Custom(int seed)
            {
                var acc = new Accumulator(seed);
                acc += 5;           // no operator - -> swap `acc -= 5` is CS0019 -> suppressed
                return acc.Total;
            }
        }
        """;

    [Test]
    public async Task Compound_swap_is_type_gated_to_operands_where_the_swapped_operator_compiles()
    {
        var r = Snippets.Rewrite(Source);
        // The old revert-verification: a gate regression re-emits a CS0019 mutant and
        // fails right here with the diagnostic named.
        await Snippets.AssertMutatedCompiles(r);

        // The numeric swap still fires — the gate must not over-fire…
        await Assert.That(r.Catalog).Contains(m => m.Category == "Assignment" && m.Replacement == "n -= 1;");
        // …and it is the ONLY compound swap: exactly one Assignment pins both suppressions.
        await Assert.That(r.Catalog.Count(m => m.Category == "Assignment")).IsEqualTo(1).Because(r.Dump());
        // The file keeps its valid non-swap mutants: the `"x"` literal is still mutated.
        await Assert.That(r.Catalog).Contains(m => m.Category == "String" && m.Replacement == "\"\"");
    }
}

/// <summary>
/// Literal-in-constant-slot gate for `goto case &lt;const&gt;;` (#96/#97, G-96b/G-97):
/// an IsActive() runtime switch in a constant-required slot is CS0150. The ordinary-slot
/// literal must still mutate (the gate must not over-fire).
/// </summary>
public class GotoCaseConstSlotTests
{
    private const string Source = """
        namespace GotoCaseConstSlot;

        public static class Router
        {
            public static int Classify(int code)
            {
                var bump = 100;         // ordinary slot -> Literal mutants (101 / 99) still offered
                switch (code)
                {
                    case 0:
                        goto case 5;    // const-required slot -> IsActive() is CS0150 -> MUST be suppressed
                    case 5:
                        return bump;
                    default:
                        return -1;
                }
            }
        }
        """;

    [Test]
    public async Task Numeric_literal_in_a_goto_case_target_is_not_mutated_but_ordinary_literals_are()
    {
        var r = Snippets.Rewrite(Source, numericLiterals: true);
        await Snippets.AssertMutatedCompiles(r);

        // The ordinary-slot `bump = 100` literal still yields both Literal mutants.
        await Assert.That(r.Catalog).Contains(m => m.Category == "Literal" && m.Replacement == "101");
        await Assert.That(r.Catalog).Contains(m => m.Category == "Literal" && m.Replacement == "99");
        // The `goto case 5;` target is NOT mutated: its only Literal replacements would
        // be "6" / "4" (5±1), the CS0150 leak.
        await Assert.That(r.Catalog).DoesNotContain(m => m.Category == "Literal" && m.Replacement is "6" or "4");
    }
}

/// <summary>
/// The CE probe (docs/wayfinder/CE-NOISE-AUDIT.md, #99/#109): one source file per
/// classic compile-error class, swept under every config with the backstop OFF.
/// AssertMutatedCompiles IS the "zero CE" assertion; the catalog assertions pin that
/// the probe is LIVE and that the shipped gates (G-96a, G-96b) stay closed.
/// </summary>
public class CeProbeSentinelTests
{
    private static readonly Dictionary<string, string> Probe = new()
    {
        ["Compound.cs"] = """
            namespace CeProbe;

            public static class Compound
            {
                public static string BuildString(string seed)
                {
                    var s = seed;
                    s += "x";        // mutant: s -= "x"  => CS0019 (string has no operator -)
                    s += "y";        // mutant: s -= "y"  => CS0019
                    return s;
                }

                public static int Accumulate(int seed)
                {
                    var n = seed;
                    n += 3;          // mutant: n -= 3  => valid (numeric)
                    n *= 2;          // mutant: n /= 2  => valid (numeric)
                    return n;
                }

                public static System.DateTime Advance(System.DateTime start, System.TimeSpan step)
                {
                    var t = start;
                    t += step;       // mutant: t -= step => valid (DateTime - TimeSpan exists)
                    return t;
                }
            }
            """,
        ["ConstContext.cs"] = """
            namespace CeProbe;

            public static class ConstContext
            {
                public const int ConstField = 5;      // literal in a const initializer

                public static string Switch(int k)
                {
                    switch (k)
                    {
                        case 5:            // literal in a case label
                            return "five";
                        case 10:
                            goto case 5;   // literal in a goto case
                        default:
                            return "other";
                    }
                }

                public static string SwitchStr(string k) => k switch
                {
                    "a" => "A",            // string literal in a switch-expression arm pattern
                    "b" => "B",
                    _ => "?",
                };

                public static int WithDefault(int p = 7) => p;   // literal as default parameter

                [System.Obsolete("msg since 3")]                 // literal in an attribute argument
                public static int Attributed() => 42;
            }
            """,
        ["Neighbors.cs"] = """
            namespace CeProbe;

            public static class Neighbors
            {
                public static int Scale(int x, int y)
                {
                    var total = 0;
                    for (var i = 0; i < x; i++)   // < , ++ , +
                    {
                        total = total + y * 2;    // + , * , literal 2
                    }

                    return total > 0 ? total : -total;   // > , conditional
                }

                public static bool Both(bool a, bool b) => a && b;   // && -> ||

                public static bool Flag() => true;                   // true -> false
            }
            """,
        ["NoOperator.cs"] = """
            namespace CeProbe;

            public readonly struct Money
            {
                public Money(decimal amount) => Amount = amount;
                public decimal Amount { get; }
            }

            public static class NoOperator
            {
                // struct constructor -> null (CS0037): no null-injection operator exists.
                public static Money MakeMoney(decimal a) => new Money(a);

                // is-pattern -> is-not on a declaration pattern (CS0165): no is/is-not operator.
                public static int PatternMatch(object o)
                {
                    if (o is string s)
                    {
                        return s.Length;
                    }

                    return -1;
                }

                // async Task<T> return-type retype (CS4016): no return-retype operator.
                public static async System.Threading.Tasks.Task<int> Compute()
                {
                    await System.Threading.Tasks.Task.Yield();
                    return 5;
                }
            }
            """,
        ["TypeGating.cs"] = """
            namespace CeProbe;

            public static class TypeGating
            {
                public static bool NullCheck(string? name) => name == null;      // expect: only == -> !=

                public static bool RefEquals(object a, object b) => a == b;      // expect: only == -> !=

                public static bool StrEquals(string a, string b) => a != b;     // expect: only != -> ==

                public static bool NumCompare(int a, int b) => a < b;           // control: < -> <=, >=

                public static string Concat(string a, string b) => a + b;      // '+' on string: expect no '-' mutant
            }
            """,
    };

    [Test]
    [Arguments("default")]
    [Arguments("numeric-literals")]
    [Arguments("data-detail")]
    public async Task No_operator_emits_a_compile_error_mutant_under_any_config(string config)
    {
        var r = Snippets.Rewrite(Probe,
            numericLiterals: config == "numeric-literals",
            dataDetail: config == "data-detail");
        // Backstop-off "zero CE" — per config, with the offending diagnostics named on failure.
        await Snippets.AssertMutatedCompiles(r);

        // The operator set actually fired: an empty sweep would also be "zero CE".
        await Assert.That(r.Catalog).IsNotEmpty();

        // G-96a — compound-assignment swap is type-gated: the numeric swap still fires,
        // no swap is offered on a string operand.
        await Assert.That(r.Catalog).Contains(m => m.Category == "Assignment" && m.Replacement == "n -= 3;");
        await Assert.That(r.Catalog).DoesNotContain(m => m.Category == "Assignment" && m.Replacement.Contains('"'));

        // ROR/AOR type-gating: string/reference ==/!= operands yield ONLY equality
        // negation, never a relational/arithmetic mutant; the numeric control keeps its
        // Comparison mutants.
        await Assert.That(r.Catalog).DoesNotContain(m =>
            m.MethodName is "NullCheck" or "RefEquals" or "StrEquals" && m.Category is "Comparison" or "Arithmetic");
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "NumCompare" && m.Category == "Comparison");

        // No-operator classes are avoided at EMISSION: NoOperator.cs only ever carries
        // numeric Literal mutants and the Return family's `return 0` (#412) in its ordinary
        // int return slots, in any config. In particular the struct-returning MakeMoney gets
        // no `return null` (CS0037), and async Compute's mutant is its awaited int, never
        // the Task (CS4016).
        await Assert.That(r.Catalog).DoesNotContain(m => m.File.EndsWith("NoOperator.cs")
            && !(m.Category == "Literal" || (m.Category == "Return" && m.Replacement == "0")));
        await Assert.That(r.Catalog).DoesNotContain(
            m => m.File.EndsWith("NoOperator.cs") && m.MethodName == "MakeMoney");

        if (config == "numeric-literals")
        {
            // G-96b / const-slot guard: numeric-literal mutation fires in the ordinary
            // return slot (`Attributed() => 42`) but in NO constant-required slot in
            // ConstContext.cs — const field, case/goto-case labels, default parameter.
            await Assert.That(r.Catalog).Contains(
                m => m.File.EndsWith("ConstContext.cs") && m.Category == "Literal" && m.MethodName == "Attributed");
            await Assert.That(r.Catalog).DoesNotContain(
                m => m.File.EndsWith("ConstContext.cs") && m.Category == "Literal" && m.MethodName != "Attributed");
        }
    }
}

/// <summary>
/// The G-99C escape (#99/#108): LINQ query syntax over an IQueryable has no lambda
/// SYNTAX node, so an IsActive() schema would land inside a provider-translated expression
/// tree — a runtime NotSupportedException the compile backstop cannot see. The guard
/// must suppress ONLY the IQueryable clause; the byte-identical IEnumerable clause
/// keeps its mutant.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class IQueryableEscapeTests
{
    private const string Source = """
        namespace IqEscape;

        public readonly record struct Row(int A, int B);

        public static class Queries
        {
            // Query syntax over an IQueryable: the `where` condition compiles to an
            // Expression<Func<Row,bool>> the provider must TRANSLATE -> the Equality
            // operator must be SUPPRESSED here.
            public static IReadOnlyList<Row> QueryableEqual(IQueryable<Row> rows) =>
                (from x in rows where x.A == x.B select x).ToList();

            // Control: the SAME query over an in-memory source compiles to real delegates
            // and mutates correctly — the guard is IQueryable-keyed, not "any query clause".
            public static IReadOnlyList<Row> EnumerableEqual(IEnumerable<Row> rows) =>
                (from x in rows where x.A == x.B select x).ToList();
        }
        """;

    [Test]
    public async Task Query_syntax_over_iqueryable_is_not_mutated_but_over_ienumerable_it_is()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        // Exactly one `==`->`!=` mutant, and it is the IEnumerable clause.
        var eq = r.Catalog.Where(m => m.Category == "Equality" && m.Replacement == "x.A != x.B").ToList();
        await Assert.That(eq).HasSingleItem().Because(r.Dump());
        await Assert.That(eq[0].MethodName).IsEqualTo("EnumerableEqual");
        await Assert.That(r.Catalog).DoesNotContain(m => m.MethodName == "QueryableEqual");

        // And the untouched IQueryable path still RUNS identically (no schema smuggled
        // into the expression tree): drive both methods on both assemblies.
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        string Run(Assembly asm)
        {
            var rowType = asm.GetType("IqEscape.Row", throwOnError: true)!;
            var rows = Array.CreateInstance(rowType, 3);
            for (var i = 0; i < 3; i++)
            {
                rows.SetValue(Activator.CreateInstance(rowType, i, i % 2), i);
            }

            var queryable = typeof(Queryable).GetMethod(
                "AsQueryable",
                1,
                [typeof(IEnumerable<>).MakeGenericType(Type.MakeGenericMethodParameter(0))])!
                .MakeGenericMethod(rowType).Invoke(null, [rows]);
            var q = (System.Collections.IEnumerable)Snippets.Call(
                asm,
                "IqEscape.Queries",
                "QueryableEqual",
                queryable)!;
            var e = (System.Collections.IEnumerable)Snippets.Call(asm, "IqEscape.Queries", "EnumerableEqual", rows)!;
            return "q=" + string.Join(",", q.Cast<object>()) + ";e=" + string.Join(",", e.Cast<object>());
        }

        await Assert.That(Run(mutated)).IsEqualTo(Run(pristine));
    }
}

/// <summary>
/// Per-file rewrite isolation (#101/G-101): a throw inside one file's rewrite must be
/// contained to that file (WARN + leave unmutated) — siblings stay fully mutated and
/// the catalog survives. Plus the named C#-14 edge shapes flowing through untouched.
/// </summary>
public class RewriteFaultIsolationTests
{
    private static readonly Dictionary<string, string> Sources = new()
    {
        ["Edges.cs"] = """
            using System.Text.RegularExpressions;

            namespace InputEdge;

            public static class Edges
            {
                // Interpolated string in a literal-shaped slot: an engine that hard-casts to
                // LiteralExpressionSyntax throws InvalidCastException. mutato never casts.
                public static Regex Matcher(string suffix) => new Regex($"^a{suffix}$");
            }
            """,
        ["Ordinary.cs"] = """
            namespace InputEdge;

            public static class Ordinary
            {
                public static int Add(int a, int b) => a + b;          // Arithmetic
                public static bool IsPositive(int n) => n > 0;         // Comparison
            }
            """,
    };

    [Test]
    public async Task A_rewrite_fault_in_one_file_is_isolated_and_siblings_stay_mutated()
    {
        var r = Snippets.Rewrite(Sources, faultFile: "Edges.cs");
        await Snippets.AssertMutatedCompiles(r);

        // The faulted file contributes NO mutants (skipped, not partially / orphan-emitted)…
        await Assert.That(r.Catalog).DoesNotContain(m => m.File.EndsWith("Edges.cs"));
        // …while its sibling is fully mutated — the fault didn't take its neighbours.
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "Add" && m.Category == "Arithmetic");
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "IsPositive" && m.Category == "Comparison");
        // …and the skip surfaces as a WARN naming the file, never a silent drop.
        await Assert.That(r.Log.Any(l => l.Contains("rewrite skipped Edges.cs"))).IsTrue().Because(
            string.Join("\n", r.Log));
    }

    [Test]
    public async Task Named_csharp14_edges_flow_through_the_rewrite_without_a_fault()
    {
        var r = Snippets.Rewrite(Sources);
        await Snippets.AssertMutatedCompiles(r);

        await Assert.That(r.Catalog).Contains(m => m.File.EndsWith("Ordinary.cs"));
        await Assert.That(r.Log.Any(l => l.Contains("rewrite skipped"))).IsFalse().Because(
            string.Join("\n", r.Log));
    }
}

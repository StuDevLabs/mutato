namespace Rewriter.Tests;

/// <summary>
/// Static-init-only routing (StaticInitReach). A function reached only from a static
/// initializer or static constructor runs once per process, before any warm mutant is active,
/// so its mutants must go cold like the <c>.cctor</c> mutants do; for example a
/// private helper called only from two <c>static readonly</c> initializers survives warm.
/// <para>
/// The must-not-route half matters as much: a false hit costs a full-suite cold run per mutant,
/// while a miss is still caught by recheck. So anything with a caller we cannot vouch for stays
/// warm.
/// </para>
/// </summary>
public class StaticInitRoutingTests
{
    private static async Task<Rewritten> Rewrite(string source)
    {
        var r = Snippets.Rewrite(source);
        await Snippets.AssertMutatedCompiles(r);
        return r;
    }

    private static async Task AssertRouted(Rewritten r, string method, bool cold)
    {
        var rows = r.In(method).ToList();
        await Assert.That(rows).IsNotEmpty().Because($"{method} should carry mutants:\n{r.Dump()}");
        await Assert.That(rows.All(m => m.StaticInit == cold)).IsTrue()
            .Because($"{method}'s mutants should be {(cold ? "cold (static-init)" : "warm")}:\n{r.Dump()}");
    }

    [Test]
    public async Task A_helper_called_only_from_a_static_readonly_initializer_is_cold()
    {
        var r = await Rewrite("""
            namespace Probe;
            public sealed class Renderer
            {
                private static readonly Dictionary<string, int> Defaults = BuildDefaults(false);
                private static readonly Dictionary<string, int> WithTables = BuildDefaults(true);

                private static Dictionary<string, int> BuildDefaults(bool tables)
                {
                    var d = new Dictionary<string, int> { ["p"] = 1 };
                    if (tables)
                    {
                        d["table"] = 2;
                    }
                    return d;
                }

                public int Lookup(string tag) => Defaults.TryGetValue(tag, out var v) ? v + 1 : WithTables.Count;
            }
            """);

        await AssertRouted(r, "BuildDefaults", cold: true);
        await AssertRouted(r, "Lookup", cold: false);
    }

    [Test]
    public async Task A_helper_reached_transitively_through_another_static_init_only_helper_is_cold()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Table
            {
                private static readonly int[] Squares;
                static Table() { Squares = Build(4); }

                private static int[] Build(int n)
                {
                    var a = new int[n];
                    for (var i = 0; i < n; i++) a[i] = Square(i);
                    return a;
                }

                private static int Square(int i) => i * i + 0 * Depth(i);

                // Recursive: its own self-call must not disqualify it.
                private static int Depth(int i) => i <= 0 ? 0 : 1 + Depth(i - 1);

                public static int Get(int i) => Squares[i];
            }
            """);

        await AssertRouted(r, "Build", cold: true);
        await AssertRouted(r, "Square", cold: true);
        await AssertRouted(r, "Depth", cold: true);
        await AssertRouted(r, "Get", cold: false);
    }

    [Test]
    public async Task A_static_local_function_of_a_static_init_only_helper_is_cold()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Codes
            {
                private static readonly int Total = Sum(3);

                private static int Sum(int n)
                {
                    var t = 0;
                    for (var i = 0; i < n; i++) t += Weight(i);
                    return t;

                    static int Weight(int i) => i * 2 + 1;
                }

                public static int Get() => Total;
            }
            """);

        await AssertRouted(r, "Sum", cold: true);
        // The local function's mutants are catalogued under its enclosing method; every one is
        // cold. Pin that the local function body itself carried some.
        await Assert.That(r.In("Sum").Any(m => m.LineText.Contains("i * 2 + 1"))).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_private_static_property_getter_read_only_by_an_initializer_is_cold()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Limits
            {
                private static readonly int Max = Base + 1;
                private static int Base { get { return 40 + 1; } }
                public static int Get() => Max;
            }
            """);

        await Assert.That(r.Catalog.Where(m => m.LineText.Contains("40 + 1")).All(m => m.StaticInit)).IsTrue()
            .Because(r.Dump());
        await Assert.That(r.Catalog.Any(m => m.LineText.Contains("40 + 1"))).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_helper_also_called_from_an_instance_method_stays_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public sealed class Renderer
            {
                private static readonly int Defaults = Build(1);
                private static int Build(int n) => n + 1;
                public int Again(int n) => Build(n) * 2;
                public int Get() => Defaults;
            }
            """);

        await AssertRouted(r, "Build", cold: false);
    }

    [Test]
    public async Task A_helper_passed_out_as_a_method_group_stays_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Registry
            {
                private static readonly int Seed = Build(1);
                public static readonly Func<int, int> Factory = Build;
                private static int Build(int n) => n + 1;
                public static int Get() => Seed;
            }
            """);

        await AssertRouted(r, "Build", cold: false);
    }

    [Test]
    public async Task A_helper_shared_with_a_public_static_method_stays_warm_and_so_does_its_callee()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Shared
            {
                private static readonly int Cached = Normalize(5);
                private static int Normalize(int n) => Clamp(n) - 1;
                private static int Clamp(int n) => n > 10 ? 10 : n;
                public static int Fresh(int n) => Normalize(n);
                public static int Get() => Cached;
            }
            """);

        await AssertRouted(r, "Normalize", cold: false);
        await AssertRouted(r, "Clamp", cold: false);
    }

    [Test]
    public async Task A_lambda_in_a_static_init_only_helper_that_may_run_later_stays_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Lazy
            {
                private static readonly Func<int, int> Step = Make();
                private static Func<int, int> Make()
                {
                    var k = 2 + 1;
                    return x => x * k;
                }
                public static int Get(int x) => Step(x);
            }
            """);

        var rows = r.In("Make").ToList();
        await Assert
            .That(rows.Where(m => m.LineText.Contains("2 + 1")).All(m => m.StaticInit))
            .IsTrue()
            .Because(r.Dump());
        await Assert
            .That(rows.Where(m => m.LineText.Contains("x * k")).All(m => !m.StaticInit))
            .IsTrue()
            .Because(r.Dump());
        await Assert.That(rows.Any(m => m.LineText.Contains("x * k"))).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_lambda_an_eager_materializer_consumes_inside_the_helper_is_cold()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Index
            {
                private static readonly Dictionary<string, int> ByName = Build(["a", "bb"]);
                private static Dictionary<string, int> Build(string[] names) =>
                    names.ToDictionary(n => n + "!", n => n.Length - 1);
                public static int Get(string k) => ByName[k];
            }
            """);

        await AssertRouted(r, "Build", cold: true);
    }

    [Test]
    public async Task Reflection_and_nameof_and_virtual_and_non_private_helpers_stay_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public class Odd
            {
                private static readonly int A = ByName(1) + Named(1) + Internal(1);
                private static readonly string N = nameof(Named);
                private static int ByName(int n) => n + 1;      // named in a string below
                private static int Named(int n) => n + 2;       // nameof
                internal static int Internal(int n) => n + 3;   // visible beyond the type
                public static object? Find() => typeof(Odd).GetMethod("ByName");
                public static int Get() => A;
            }
            """);

        await AssertRouted(r, "ByName", cold: false);
        await AssertRouted(r, "Named", cold: false);
        await AssertRouted(r, "Internal", cold: false);
    }

    [Test]
    public async Task Unreferenced_and_instance_initializer_helpers_stay_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public class Inst
            {
                private readonly int _x = Build(1);
                private static int Build(int n) => n + 1;
                private static int Dead(int n) => n + 4;
                public int Get() => _x;
            }
            """);

        await AssertRouted(r, "Build", cold: false);
        await AssertRouted(r, "Dead", cold: false);
    }

    [Test]
    public async Task Code_inside_the_initializer_itself_keeps_its_cctor_name_and_no_static_init_flag()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Direct
            {
                private static readonly int X = 2 + 3;
                public static int Get() => X;
            }
            """);

        await AssertRouted(r, ".cctor", cold: false);
    }

    [Test]
    public async Task A_setter_only_read_through_a_unary_operator_in_an_initializer_stays_warm()
    {
        // `-Level` reads Level; it never calls the setter, so the setter is not reached from
        // initialization and its mutants must not be routed cold.
        var r = await Rewrite("""
            namespace Probe;
            public static class Unary
            {
                private static readonly int Neg = -Level;
                private static int _level = 3;
                private static int Level
                {
                    get { return _level + 1; }
                    set { _level = value - 1; }
                }
                public static int Get() => Neg;
            }
            """);

        await Assert.That(r.Catalog.Any(m => m.LineText.Contains("_level + 1"))).IsTrue().Because(r.Dump());
        await Assert
            .That(r.Catalog.Where(m => m.LineText.Contains("_level + 1")).All(m => m.StaticInit))
            .IsTrue()
            .Because(r.Dump());
        await Assert.That(r.Catalog.Any(m => m.LineText.Contains("value - 1"))).IsTrue().Because(r.Dump());
        await Assert
            .That(r.Catalog.Where(m => m.LineText.Contains("value - 1")).All(m => !m.StaticInit))
            .IsTrue()
            .Because(r.Dump());
    }

    [Test]
    public async Task A_helper_also_reached_through_dynamic_dispatch_stays_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public sealed class Dyn
            {
                private static readonly int Seed = new Dyn().Build(1);
                private int Build(int n) => n + 1;
                public int Late() => ((dynamic)this).Build(2);
                public static int Get() => Seed;
            }
            """);

        await AssertRouted(r, "Build", cold: false);
    }

    [Test]
    public async Task An_iterator_or_async_helper_and_its_callees_stay_warm()
    {
        // Initialization only creates the iterator or starts the task: the iterator body runs on
        // each later enumeration, and the continuation after the await runs whenever it resumes.
        var r = await Rewrite("""
            namespace Probe;
            public static class Deferred
            {
                private static readonly IEnumerable<int> Values = Build(3);
                private static readonly Task<int> Loaded = LoadAsync(2);

                private static IEnumerable<int> Build(int n)
                {
                    for (var i = 0; i < n; i++) yield return Next(i);
                }

                private static int Next(int i) => i + 1;

                private static async Task<int> LoadAsync(int n)
                {
                    await Task.Yield();
                    return After(n);
                }

                private static int After(int n) => n * 2;

                public static int Sum() => Values.Sum() + Loaded.Result;
            }
            """);

        await AssertRouted(r, "Build", cold: false);
        await AssertRouted(r, "Next", cold: false);
        await AssertRouted(r, "After", cold: false);
    }

    [Test]
    public async Task A_lambda_an_eager_method_returns_as_a_value_stays_warm()
    {
        // FirstOrDefault's defaultValue and Aggregate's seed are values, not callbacks: a lambda
        // passed there is handed back to the caller and runs whenever the caller invokes it.
        var r = await Rewrite("""
            namespace Probe;
            public static class Returned
            {
                private static readonly Func<int> Fallback = Pick();
                private static readonly Func<int> Seeded = Fold();

                private static Func<int> Pick() =>
                    Array.Empty<Func<int>>().FirstOrDefault(() => 1 + 2)!;

                private static Func<int> Fold() =>
                    new[] { 1 }.Aggregate<int, Func<int>>(() => 3 + 4, (f, x) => f);

                public static int Get() => Fallback() + Seeded();
            }
            """);

        // The lambda bodies stay warm; Pick and Fold themselves are still static-init-only.
        var inLambdas = r.Catalog.Where(m => m.Replacement is "1 - 2" or "3 - 4").ToList();
        await Assert.That(inLambdas.Count).IsEqualTo(2).Because(r.Dump());
        await Assert.That(inLambdas.All(m => !m.StaticInit)).IsTrue().Because(r.Dump());
        await AssertRouted(r, "Get", cold: false);
    }

    [Test]
    public async Task Scoped_rewrite_keeps_partial_class_transitive_static_init_routing_and_deterministic_ids()
    {
        var sources = new Dictionary<string, string>
        {
            ["PartA.cs"] = """
                namespace Probe;
                public static partial class Split
                {
                    private static readonly int Seed = Relay(2);
                    private static int Relay(int n) => Leaf(n) + 1;
                    public static int Get() => Seed;
                }
                """,
            ["PartB.cs"] = """
                namespace Probe;
                public static partial class Split
                {
                    private static int Leaf(int n) => n * 3 + 1;
                }
                """,
            ["Other.cs"] = """
                namespace Probe;
                public static class Other
                {
                    public static int Add(int a, int b) => a + b;
                    public static int Sub(int a, int b) => a - b;
                }
                """,
        };

        var scoped = Snippets.Rewrite(sources, scopeFiles: ["PartB.cs"]);
        await Snippets.AssertMutatedCompiles(scoped);
        await AssertRouted(scoped, "Leaf", cold: true);

        var run1 = Snippets.Rewrite(sources);
        var run2 = Snippets.Rewrite(sources);
        await Snippets.AssertMutatedCompiles(run1);
        await Assert.That(run1.Catalog.SequenceEqual(run2.Catalog)).IsTrue();
        await Assert.That(run1.Catalog.Select(m => m.Id).SequenceEqual(Enumerable.Range(1, run1.Catalog.Count)))
            .IsTrue();

        var faulted = Snippets.Rewrite(sources, faultFile: "PartB.cs");
        await Snippets.AssertMutatedCompiles(faulted);
        await Assert.That(faulted.Catalog.Select(m => m.Id).SequenceEqual(Enumerable.Range(1, faulted.Catalog.Count)))
            .IsTrue();
        await Assert.That(faulted.In("Add")).IsNotEmpty();
    }
}

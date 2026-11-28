namespace Rewriter.Tests;

/// <summary>
/// Lambdas and local functions written in a static initializer (#608). <c>.cctor</c> routes a
/// mutant cold, so it is only for code that runs during type initialization. A lambda the
/// initializer stores, returns or passes on runs at call time, every time (Superpower's
/// <c>public static TextParser&lt;long&gt; IntegerInt64 { get; } = input =&gt; …</c>): named
/// <c>.cctor</c>, each of its mutants cost a full-suite cold run, and one no test calls read
/// Survived instead of NoCoverage. It keeps the member's name and goes warm. A lambda the
/// initializer runs on the spot (invoked, or drained by an eager materializer) is still
/// initialization code and stays <c>.cctor</c>.
/// </summary>
public class StaticLambdaRoutingTests
{
    private static async Task<Rewritten> Rewrite(string source)
    {
        var r = Snippets.Rewrite(source);
        await Snippets.AssertMutatedCompiles(r);
        return r;
    }

    private static async Task<List<Mutant>> At(Rewritten r, string lineFragment)
    {
        var rows = r.Catalog.Where(m => m.LineText.Contains(lineFragment)).ToList();
        await Assert.That(rows).IsNotEmpty().Because($"'{lineFragment}' should carry mutants:\n{r.Dump()}");
        return rows;
    }

    private static async Task AssertWarm(Rewritten r, string lineFragment, string method)
    {
        var rows = await At(r, lineFragment);
        await Assert.That(rows.All(m => m.MethodName == method && !m.StaticInit && !m.LazyInit)).IsTrue()
            .Because($"'{lineFragment}' should be warm, named {method}:\n{r.Dump()}");
    }

    private static async Task AssertCctor(Rewritten r, string lineFragment)
    {
        var rows = await At(r, lineFragment);
        await Assert.That(rows.All(m => m.MethodName == ".cctor")).IsTrue()
            .Because($"'{lineFragment}' runs during type initialization:\n{r.Dump()}");
    }

    [Test]
    public async Task A_lambda_stored_in_a_static_property_or_field_is_warm_and_named_by_its_member()
    {
        // Superpower's Numerics.IntegerInt64 shape.
        var r = await Rewrite("""
            namespace Probe;
            public static class Numerics
            {
                public static Func<string, long> IntegerInt64 { get; } = input =>
                {
                    long r = 0;
                    foreach (var c in input) r = r * 10 + (c - '0');
                    return r;
                };

                private static readonly Func<int, int> Twice = x => x * 2;
                public static readonly Func<int, int> Thrice = delegate (int x) { return x * 3; };
                public static int Get(int x) => Twice(x);
            }
            """);

        await AssertWarm(r, "r * 10", "IntegerInt64");
        await AssertWarm(r, "x * 2", "Twice");
        await AssertWarm(r, "x * 3", "Thrice");
    }

    [Test]
    public async Task A_lambda_passed_on_to_a_combinator_or_lazy_operator_is_warm()
    {
        // Superpower builds its parsers from combinators: the lambda runs whenever the parser does.
        var r = await Rewrite("""
            namespace Probe;
            public static class Parsers
            {
                public static Func<int, int> Map(Func<int, int> f) => x => f(x);
                public static Func<int, int> Inc { get; } = Map(x => x + 1);
                public static IEnumerable<int> Evens { get; } = Enumerable.Range(0, 10).Where(i => i % 2 == 0);
            }
            """);

        await AssertWarm(r, "x + 1", "Inc");
        await AssertWarm(r, "i % 2", "Evens");
    }

    [Test]
    public async Task A_lambda_a_static_constructor_stores_is_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Handlers
            {
                public static Func<int, int> Handle;
                static Handlers()
                {
                    var k = 4 + 1;
                    Handle = x => x - k;
                }
            }
            """);

        await AssertCctor(r, "4 + 1");
        await AssertWarm(r, "x - k", "<.cctor>");
    }

    [Test]
    public async Task A_lambda_the_initializer_runs_on_the_spot_stays_cctor()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Tables
            {
                private static readonly int Invoked = ((Func<int>)(() => 2 + 3))();
                private static readonly int Created = new Func<int>(() => 5 - 1)();
                private static readonly Dictionary<string, int> ByName =
                    new[] { "a", "bb" }.ToDictionary(n => n + "!", n => n.Length - 7);
                private static readonly int[] Squares =
                    Enumerable.Range(0, 4).Select(i => i * i).Where(i => i > 1).ToArray();
                public static int Get() => Invoked + Created + ByName.Count + Squares.Length;
            }
            """);

        await AssertCctor(r, "2 + 3");
        await AssertCctor(r, "5 - 1");
        await AssertCctor(r, "n.Length - 7");
        await AssertCctor(r, "i * i");
    }

    [Test]
    public async Task A_lazy_operator_that_nothing_drains_on_the_spot_is_warm_even_inside_an_eager_call()
    {
        // The outer ToDictionary runs during initialization, but each group's Select is stored lazily.
        var r = await Rewrite("""
            namespace Probe;
            public static class Groups
            {
                private static readonly Dictionary<int, IEnumerable<int>> ByLength =
                    new[] { "a", "bb" }.GroupBy(s => s.Length + 1).ToDictionary(g => g.Key, g => g.Select(s => s.Length * 2));
                public static int Get() => ByLength.Count;
            }
            """);

        var rows = r.Catalog.Where(m => m.Replacement.Contains("s.Length / 2")).ToList();
        await Assert.That(rows).IsNotEmpty().Because(r.Dump());
        await Assert.That(rows.All(m => m.MethodName == "ByLength")).IsTrue().Because(r.Dump());
        var key = r.Catalog.Where(m => m.Replacement.Contains("s.Length - 1")).ToList();
        await Assert.That(key).IsNotEmpty().Because(r.Dump());
        await Assert.That(key.All(m => m.MethodName == ".cctor")).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_helper_called_from_a_drained_lazy_chain_in_an_initializer_is_static_init()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Labels
            {
                private static readonly string[] All = new[] { 1, 2 }.Select(Label).ToArray();
                private static readonly string[] Some = new[] { 1, 2 }.Select(i => Pad(i)).ToArray();
                private static string Label(int i) => "L" + i;
                private static string Pad(int i) => (i + 10).ToString();
                public static int Get() => All.Length + Some.Length;
            }
            """);

        // Label is a method group, so it may run anywhere: warm, as before. Pad is only called
        // from a lambda ToArray drains during initialization: static-init-only, cold.
        await Assert.That(r.In("Label").All(m => !m.StaticInit)).IsTrue().Because(r.Dump());
        await Assert.That(r.In("Pad").ToList()).IsNotEmpty().Because(r.Dump());
        await Assert.That(r.In("Pad").All(m => m.StaticInit)).IsTrue().Because(r.Dump());
    }

    [Test]
    public async Task A_lazy_factory_built_during_type_initialization_is_lazy_init()
    {
        // Lazy<T> runs its factory once per process, on the first Value: not type initialization,
        // but a warm lane has the same blind spot, so it goes cold as a lazy static initialization.
        var r = await Rewrite("""
            namespace Probe;
            public sealed class Config
            {
                private static readonly Lazy<int> Shared = new(() => 6 + 1);
                private readonly Lazy<int> _own = new(() => 8 + 1);
                public int Get() => Shared.Value + _own.Value;
            }
            """);

        var shared = await At(r, "6 + 1");
        await Assert.That(shared.All(m => m.LazyInit && m.MethodName == "Shared")).IsTrue().Because(r.Dump());
        var own = await At(r, "8 + 1");
        await Assert.That(own.All(m => !m.LazyInit && !m.StaticInit && m.MethodName == ".ctor")).IsTrue()
            .Because(r.Dump());
    }

    [Test]
    public async Task A_local_function_in_a_static_constructor_is_routed_by_its_callers()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Locals
            {
                public static readonly int Value;
                public static Func<int, int> Step;
                static Locals()
                {
                    Value = Seed(1);
                    Step = Next;
                    int Seed(int n) => n + 20;
                    int Next(int n) => n + 30;
                }
            }
            """);

        var seed = await At(r, "n + 20");
        await Assert.That(seed.All(m => m.StaticInit)).IsTrue().Because(r.Dump());
        await AssertWarm(r, "n + 30", "<.cctor>");
    }

    [Test]
    public async Task A_lambda_in_an_instance_initializer_keeps_its_ctor_name()
    {
        // ".ctor" routes nothing: instance initializers run on every construction, warm already.
        var r = await Rewrite("""
            namespace Probe;
            public sealed class Box
            {
                private readonly Func<int, int> _f = x => x + 40;
                public int Get(int x) => _f(x);
            }
            """);

        await AssertWarm(r, "x + 40", ".ctor");
    }

    [Test]
    public async Task Lazy_factories_and_drained_callbacks_in_every_spelling_route_by_where_they_run()
    {
        // Review round on #619: each spelling of a once-per-process factory or a drained callback
        // must route like its plain form, and each look-alike that keeps the lambda must stay warm.
        var r = await Rewrite("""
            namespace Probe;
            public static class Spellings
            {
                private static readonly int[] Src = [1, 2];
                private static readonly IEnumerable<int>[] Seqs = [];
                // A callback the Lazy factory drains runs in its one evaluation: lazy init.
                private static readonly Lazy<int[]> Drains = new(() => Src.Select(x => x * 2).ToArray());
                // A callback the factory returns runs later, any number of times: warm.
                private static readonly Lazy<Func<int, int>> Keeps = new(() => x => x * 3);
                // A cast or parentheses around the factory change nothing.
                private static readonly Lazy<int> Cast = new((Func<int>)(() => 6 + 2));
                private static readonly Lazy<int> Parens = new((() => 6 + 3));
                // Lazy<T, TMetadata>: the metadata is a value, even a delegate one.
                private static readonly Lazy<int, Func<int>> Meta = new(() => 1 + 4, () => 7 + 3);
                // A cast callback and the static spelling of a drained chain are drained all the same.
                private static readonly int[] CastSelector = Src.Select((Func<int, int>)(x => x - 5)).ToArray();
                private static readonly int[] StaticForm = Enumerable.ToArray(Src.Select(x => x + 6));
                private static readonly int[] Wrapped = (Src.Select(x => x + 13)).ToArray();
                private static readonly int[] WrappedArg = Enumerable.ToArray((Src.Select(x => x + 14)));
                private static readonly int[] Upcast = ((IEnumerable<int>)Src.Select(x => x + 15)).ToArray();
                private static readonly int[] UpcastArg = Enumerable.ToArray((IEnumerable<int>)Src.Select(x => x + 16));
                // FirstOrDefault's first written argument is the default value, returned, not drained.
                private static readonly IEnumerable<int> Fallback = Seqs.FirstOrDefault(Src.Select(x => x * 7));
                // An explicit delegate creation around the factory changes nothing either.
                private static readonly Lazy<int> Explicit = new(new Func<int>(() => 5 + 8));
                // A delegate invoked through Invoke runs on the spot, like a direct call.
                private static readonly int Invoked = new Func<int>(() => 2 + 9).Invoke();
                // A local function only the factory calls runs in its one evaluation; one it returns
                // runs later.
                private static readonly Lazy<int> Local = new(() => { return Build(); int Build() => 3 + 11; });
                private static readonly Lazy<Func<int>> Escapes = new(() => { return Later; int Later() => 3 + 12; });
                private static readonly Lazy<int> Built;
                static Spellings()
                {
                    Built = Make();
                    // A Lazy built in a function only type initialization reaches.
                    Lazy<int> Make() => new(() => 9 + 4);
                }
                public static int Get() => Drains.Value.Length + Keeps.Value(1) + Cast.Value + Parens.Value
                    + Meta.Value + CastSelector.Length + StaticForm.Length + Fallback.Count() + Built.Value
                    + Explicit.Value + Invoked + Local.Value + Escapes.Value() + Wrapped.Length + WrappedArg.Length
                    + Upcast.Length + UpcastArg.Length;
            }
            """);

        (string Fragment, string Route)[] table =
        [
            ("x * 2", "lazy"),
            ("x * 3", "warm"),
            ("6 + 2", "lazy"),
            ("6 + 3", "lazy"),
            ("1 + 4", "lazy"),
            ("7 + 3", "warm"),
            ("x - 5", ".cctor"),
            ("x + 6", ".cctor"),
            ("x + 13", ".cctor"),
            ("x + 14", ".cctor"),
            ("x + 15", ".cctor"),
            ("x + 16", ".cctor"),
            ("x * 7", "warm"),
            ("9 + 4", "lazy"),
            ("5 + 8", "lazy"),
            ("2 + 9", ".cctor"),
            ("3 + 11", "static-init"),
            ("3 + 12", "warm"),
        ];
        var wrong = new List<string>();
        foreach (var (fragment, route) in table)
        {
            // The mutants inside the fragment itself, not the rest of its line or a call around it.
            var rows = r.Catalog.Where(m => m.StartLine == m.EndLine && m.LineText.IndexOf(fragment) is var at and >= 0
                && m.StartColumn > at && m.EndColumn <= at + 1 + fragment.Length).ToList();
            if (rows.Count == 0)
            {
                wrong.Add($"{fragment}: no mutants");
                continue;
            }
            foreach (var m in rows)
            {
                var actual = m.MethodName == ".cctor"
                    ? ".cctor"
                    : m.LazyInit ? "lazy" : m.StaticInit ? "static-init" : "warm";
                if (actual != route)
                {
                    wrong.Add($"{fragment}: #{m.Id} `{m.Replacement}` is {actual}, expected {route}");
                }
            }
        }
        await Assert.That(wrong).IsEmpty().Because(r.Dump());
    }
}

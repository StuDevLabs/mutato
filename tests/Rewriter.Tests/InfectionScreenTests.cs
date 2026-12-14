using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// SPIKE: the infection screen. A screened site keeps its mutant arms and binds its operands once in the original
/// arm, so every mutant must behave exactly as it does unscreened. And the screen must be sound: wherever it says a
/// mutant's value never differed for an input, activating that mutant gives the pristine outcome for that input.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class InfectionScreenTests
{
    private const string Source = """
        namespace Probe;

        public enum Color { Red, Green, Blue }

        public class Holder
        {
            public readonly int Field;
            public Holder(int n) : this(n, n * 2 > 4) { }
            private Holder(int n, bool big) { Field = big ? n - 1 : n + 1; }
        }

        public static class Chain
        {
            public static bool InRanges(int c) =>
                c >= 10 && c <= 19 || c >= 30 && c <= 39 || c > 50 && c < 59;

            public static int Sum(int a, int b) => a + b - a * b + (a - b) * 2 - b;

            public static int Div(int a, int b) => b == 0 ? -1 : a / b + a % b;

            public static int Checked(int a, int b) => checked(a * b + 1);

            public static bool Unsigned(uint u, ulong v) => u < 1 || v > 2 || u >= 4u;

            public static int Shift(int a, int b) => (a << 2) ^ (b >> 1) | (a & b);

            public static double Fp(double a, double b) => a * b - a / b;

            public static decimal Money(decimal a, decimal b) => a * b + a / (b + 1m);

            public static bool Colors(Color c, int n) => c == Color.Green || (int)c > n;

            public static int? Lifted(int? a, int b) => a + b * 2;

            public static int Short(int a, int b)
            {
                var calls = 0;
                bool Touch(bool v) { calls++; return v; }
                var x = Touch(a > 0) && Touch(b > 0);
                var y = Touch(a < 0) || Touch(b < 0);
                return calls * 10 + (x ? 1 : 0) + (y ? 2 : 0);
            }

            public static int Query(int a, int b) =>
                (from i in System.Linq.Enumerable.Range(0, 4) where i * a > b select i + b).Sum();

            public static async System.Threading.Tasks.Task<bool> Later(int a, int b) =>
                await System.Threading.Tasks.Task.FromResult(a) > b && a - b != 3;

            public static int Ctor(int n) => new Holder(n).Field;

            public static bool Strings(string s, int n) => s == "x" || s.Length + n > 3;
        }
        """;

    private static readonly int[] Ints = [-3, -1, 0, 1, 2, 3, 5, 9];

    private static readonly (string Method, object[] Args)[] Grid =
    [
        .. new[] { 0, 9, 10, 19, 20, 30, 39, 50, 51, 58, 59 }.Select(c => ("InRanges", new object[] { c })),
        .. Pairs("Sum"), .. Pairs("Div"), .. Pairs("Checked"), .. Pairs("Shift"), .. Pairs("Lifted"),
        .. Pairs("Short"), .. Pairs("Query"), .. Pairs("Later"), .. new[] { -1, 1, 2, 3, 9 }.Select(
            n => ("Ctor", new object[] { n })),
        .. new[] { (0u, 0ul), (1u, 2ul), (4u, 3ul), (9u, 0ul) }.Select(
            p => ("Unsigned", new object[] { p.Item1, p.Item2 })),
        .. new[] { (0.0, 1.0), (-0.0, 2.0), (2.0, 0.0), (double.NaN, 1.0), (3.0, 1.0), (1.0, 1.0) }
            .Select(p => ("Fp", new object[] { p.Item1, p.Item2 })),
        .. new[] { (1m, 1m), (2.50m, 0m), (0m, 3m), (4m, -1m) }.Select(
            p => ("Money", new object[] { p.Item1, p.Item2 })),
        .. new[] { 0, 1, 2 }.SelectMany(c => new[] { 0, 1, 2 }.Select(n => ("Colors", new object[] { (int)c, n }))),
        .. new[] { ("x", 0), ("y", 3), ("abc", 0), ("ab", 1) }.Select(
            p => ("Strings", new object[] { p.Item1, p.Item2 })),
    ];

    private static IEnumerable<(string, object[])> Pairs(string method) =>
        Ints.SelectMany(a => Ints.Where(b => b != a + 1).Select(b => (method, new object[] { a, b })));

    private static Rewritten Weave(bool screen)
    {
        SchemataRewriter.ScreenAll = screen;
        try
        {
            return Snippets.Rewrite(Source);
        }
        finally
        {
            SchemataRewriter.ScreenAll = false;
        }
    }

    private static string Outcome(System.Reflection.Assembly asm, string method, object[] args)
    {
        var t = asm.GetType("Probe.Chain", throwOnError: true)!;
        var m = t.GetMethod(method)!;
        var call = method == "Colors"
            ? new object[] { Enum.ToObject(asm.GetType("Probe.Color")!, args[0]), args[1] }
            : args;
        try
        {
            var r = m.Invoke(null, call);
            if (r is System.Threading.Tasks.Task<bool> task)
            {
                r = task.GetAwaiter().GetResult();
            }

            return r is double d ? BitConverter.DoubleToInt64Bits(d).ToString() : $"{r}";
        }
        catch (System.Reflection.TargetInvocationException e)
        {
            return e.InnerException!.GetType().Name;
        }
        catch (Exception e)
        {
            return e.GetType().Name;
        }
    }

    [Test]
    public async Task A_screened_weave_compiles_and_offers_the_same_mutants()
    {
        var plain = Weave(screen: false);
        var screened = Weave(screen: true);
        await Snippets.AssertMutatedCompiles(screened);
        await Assert.That(screened.Catalog.Select(m => (m.Id, m.Symbol, m.StartLine, m.StartColumn)))
            .IsEquivalentTo(plain.Catalog.Select(m => (m.Id, m.Symbol, m.StartLine, m.StartColumn)));
        var text = screened.Mutated.SyntaxTrees.First(t => t.FilePath.EndsWith("Snippet.cs")).ToString();
        await Assert.That(text.Split("MutantContext.Screen(").Length - 1).IsGreaterThan(20).Because(text);
    }

    [Test]
    public async Task Every_mutant_behaves_as_it_does_unscreened()
    {
        var plain = Weave(screen: false);
        var screened = Weave(screen: true);
        var before = plain.LoadMutated();
        var after = screened.LoadMutated();
        var pristine = screened.LoadPristine();
        foreach (var (method, args) in Grid)
        {
            await Assert.That(Outcome(after, method, args)).IsEqualTo(Outcome(pristine, method, args));
        }

        foreach (var m in screened.Catalog)
        {
            foreach (var (method, args) in Grid)
            {
                var want = Activation.With(m.Id, () => Outcome(before, method, args));
                var got = Activation.With(m.Id, () => Outcome(after, method, args));
                await Assert.That(got).IsEqualTo(want)
                    .Because($"#{m.Id} {m.Category} `{m.Symbol}` at {method}({string.Join(", ", args)})");
            }
        }
    }

    [Test]
    public async Task A_mutant_never_infected_for_an_input_gives_the_pristine_outcome_there()
    {
        var screened = Weave(screen: true);
        var asm = screened.LoadMutated();
        var pristine = screened.LoadPristine();
        IReadOnlyDictionary<int, HashSet<string>> coverage, infection;
        MutantContext.ClearCoverage();
        MutantContext.Recording = true;
        try
        {
            for (int i = 0; i < Grid.Length; i++)
            {
                MutantContext.CurrentTest.Value = $"t{i}";
                Outcome(asm, Grid[i].Method, Grid[i].Args);
            }
        }
        finally
        {
            MutantContext.Recording = false;
            MutantContext.CurrentTest.Value = null!;
            coverage = MutantContext.Coverage;
            infection = MutantContext.Infection;
            MutantContext.ClearCoverage();
        }

        int screenedPairs = 0, clean = 0, cleanMutants = 0;
        foreach (var m in screened.Catalog.Where(m => infection.ContainsKey(m.Id)))
        {
            var neverInfected = true;
            for (int i = 0; i < Grid.Length; i++)
            {
                var test = $"t{i}";
                if (!coverage.TryGetValue(m.Id, out var tests) || !tests.Contains(test))
                {
                    continue;
                }

                screenedPairs++;
                if (infection[m.Id].Contains(test))
                {
                    neverInfected = false;
                    continue;
                }

                clean++;
                var (method, args) = Grid[i];
                await Assert.That(Activation.With(m.Id, () => Outcome(asm, method, args)))
                    .IsEqualTo(Outcome(pristine, method, args))
                    .Because(
                        $"#{m.Id} {m.Category} `{m.Symbol}` was never infected at {method}({string.Join(", ", args)})");
            }

            cleanMutants += neverInfected ? 1 : 0;
        }

        await Assert.That(infection.Count).IsGreaterThan(20);
        await Assert.That(clean).IsGreaterThan(50).Because($"{clean} of {screenedPairs} screened pairs never infected");
        // Div's `a / b` -> `a * b` and Checked's overflow: a mutant that throws where the original doesn't is infected.
        await Assert.That(cleanMutants).IsLessThan(infection.Count);
    }
    // The coverage pass runs suites that assert a warm path allocates nothing (Humanizer's DoNotAllocate tests), so a
    // screened site must allocate nothing once its first infection is recorded.
    [Test]
    public async Task A_warm_screened_site_allocates_nothing_while_screening()
    {
        var asm = Weave(screen: true).LoadMutated();
        var t = asm.GetType("Probe.Chain", throwOnError: true)!;
        var sum = t.GetMethod("Sum")!.CreateDelegate<Func<int, int, int>>();
        var shift = t.GetMethod("Shift")!.CreateDelegate<Func<int, int, int>>();
        var shortCircuit = t.GetMethod("InRanges")!.CreateDelegate<Func<int, bool>>();
        MutantContext.ClearCoverage();
        MutantContext.Recording = true;
        MutantContext.CurrentTest.Value = "alloc";
        long allocated;
        try
        {
            void Loop()
            {
                for (int i = 0; i < 1000; i++)
                {
                    sum(i % 7, 3);
                    shift(i, 5);
                    shortCircuit(i % 60);
                }
            }

            Loop();
            var before = GC.GetAllocatedBytesForCurrentThread();
            Loop();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            MutantContext.Recording = false;
            MutantContext.CurrentTest.Value = null!;
            MutantContext.ClearCoverage();
        }

        await Assert.That(allocated).IsEqualTo(0L);
    }
}

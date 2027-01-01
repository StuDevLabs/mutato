using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// The regression net for mutants that don't compile. Each row is a source shape that once
/// made some operator offer an invalid mutant (or is listed in adding-an-operator.md §2 as
/// one that can). Every row is rewritten with EVERY opt-in operator on and the backstop OFF,
/// then the mutated program must compile: a backstop would quietly revert the bad mutant (or
/// the whole file), so with it on a regression could never fail here.
///
/// Add every shape that ever broke an operator here — one row in <see cref="Shapes"/>, named
/// after the diagnostic it produced. A new operator must pass this table with its flag on.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class HostileShapesTests
{
    /// <summary>One hostile shape. <paramref name="Body"/> is the members of a static class
    /// (a <c>Read(out int)</c> helper is already there). <paramref name="Skip"/> parks a row
    /// that still fails, with the issue that tracks it.</summary>
    public sealed record Shape(string Name, string Body, string? Skip = null)
    {
        public override string ToString() => Name;
    }

    private const string Prelude = """
        using System.ComponentModel;
        using System.Linq.Expressions;

        namespace Hostile;

        public enum Color { Red, Green, Blue }

        public static class Ext
        {
            public static int Twice(this int x) => x * 2;
        }

        public sealed class Box
        {
            public int Value;
            public string? Name;
            public int Get() => Value;
        }

        public static partial class Shapes
        {
            public static int Read(out int v) { v = 1; return v; }
            public static Func<int, bool> Make(out int k) { k = 1; return x => x > 1; }
            public static int Sink(int x) => x;
        }
        """;

    // Add every shape that ever broke an operator here.
    public static IEnumerable<Func<Shape>> Shapes()
    {
        // ---- declarations inside a mutated node ----
        yield return () => new("CS0128 out var in LINQ argument", """
            public static IEnumerable<int> M(IEnumerable<int> xs)
            {
                var r = xs.Append(Read(out var n));
                return r.Append(n);
            }
            """);
        yield return () => new("CS0165 out var in Where predicate", """
            public static int M(IEnumerable<int> xs)
            {
                var c = xs.Where(Make(out var k)).Count();
                return c + k;
            }
            """);
        yield return () => new("CS0165 out to existing local in Where predicate", """
            public static int M(IEnumerable<int> xs)
            {
                int k;
                var c = xs.Where(Make(out k)).Count();
                return c + k;
            }
            """);
        yield return () => new("CS0128 out var in Math argument", """
            public static int M()
            {
                var m = Math.Min(Read(out var n), 1);
                return m + n;
            }
            """);
        yield return () => new("CS0103 out var in compound assignment", """
            public static int M(int h)
            {
                h ^= Read(out var v);
                return h + v;
            }
            """);
        yield return () => new("CS0103 out var in additive compound assignment", """
            public static int M(int total)
            {
                total += Read(out var n);
                total -= n;
                return total;
            }
            """);
        yield return () => new("CS0165 out var in an expression statement call", """
            public static int M(List<int> xs)
            {
                xs.Add(Read(out var n));
                return n;
            }
            """);
        yield return () => new("CS0165 out var in a condition", """
            public static int M(int x)
            {
                if (x > Read(out var n)) return n;
                return -n;
            }
            """);
        yield return () => new("CS0165 out var behind &&", """
            public static int M(bool a, Dictionary<int, int> d)
            {
                if (a && d.TryGetValue(1, out var v)) return v;
                return d.TryGetValue(2, out var w) && w > 0 ? w : 0;
            }
            """);
        yield return () => new("CS0128 is-pattern variable in a mutated node", """
            public static int M(object o, List<int> xs)
            {
                xs.Add(o is int i ? i : 0);
                var ok = o is string s && s.Length > 1;
                if (!(o is Box b)) return 0;
                return b.Value + (ok ? 1 : 0);
            }
            """);
        yield return () => new("CS0165 is-pattern variable read after the condition", """
            public static int M(object o)
            {
                if (o is not int i || i < 0) return 0;
                return i + 1;
            }
            """);
        yield return () => new("CS0103 is-pattern in compound assignment", """
            public static int M(int total, object o)
            {
                total += o is int i ? i : 0;
                return total;
            }
            """);
        yield return () => new("CS0128 declaration in a switch expression arm", """
            public static int M(object o, int x) => Math.Max(o switch
            {
                int i when i > x => i,
                string s => s.Length,
                _ => 0,
            }, x);
            """);

        // ---- named and reordered arguments (CS1739) ----
        yield return () => new("CS1739 named arguments to a Math call", """
            public static int M(int a, int b) => Math.Min(val1: a, val2: b);
            public static int Reordered(int a, int b) => Math.Max(val2: b, val1: a);
            public static int Clamped(int a) => Math.Clamp(value: a, min: 0, max: 10);
            public static double Rounded(double d) => Math.Round(d, digits: 2);
            public static double Floored(double d) => Math.Floor(d: d);
            """);
        yield return () => new("CS1739 named arguments to LINQ and string calls", """
            public static IEnumerable<int> Taken(IEnumerable<int> xs) => xs.Take(count: 3);
            public static int First(IEnumerable<int> xs) => xs.First(predicate: x => x > 1);
            public static int Max(IEnumerable<int> xs) => xs.Max(selector: x => x);
            public static bool Starts(string s) => s.StartsWith(value: "a");
            public static string Trimmed(string s) => s.TrimStart(trimChar: 'a');
            public static string Padded(string s) => s.PadLeft(totalWidth: 4, paddingChar: ' ');
            public static string Sub(string s) => s.Substring(startIndex: 1, length: 2);
            public static DateTime Later(DateTime d) => d.AddDays(value: 1);
            """);

        // ---- constant-target typing (CS0220, CS0266, CS0031) ----
        yield return () => new("CS0220 unary plus on MinValue", """
            public static int M() => +int.MinValue;
            public static long L() => +long.MinValue;
            public static int Unchecked() => unchecked(+int.MinValue);
            """);
        yield return () => new("CS0220 CS0020 CS0463 a swapped constant folds to an error", """
            public static int Overflows() => int.MaxValue - 1;
            public static long Grows(int x) => x + (long.MaxValue / 2);
            public static int ByZero() => 4 * 0;
            public static uint Under() => 1u + 2u;
            public static decimal Dec() => decimal.MaxValue - 1m;
            public static double Fine() => double.MaxValue - 1.0;
            """);
        yield return () => new("CS0266 constant target-typed to a narrow or nullable type", """
            public static byte? M()
            {
                byte? b = 128 >> 1;
                return b;
            }
            public static byte Narrow() { byte b = 127 + 1; return b; }
            public static sbyte Signed() { sbyte s = 100 + 27; return s; }
            public static short Short() { short s = -1; return s; }
            public static ushort Mask() { ushort u = 0xFF & 0x0F; return u; }
            public static char C() { char c = (char)('a' + 1); return c; }
            public static Color E() { Color c = 0; return c; }
            public static uint Unsigned() { uint u = 1 - 0; return u; }
            public static byte Arg() => Id(64 * 2);
            private static byte Id(byte b) => b;
            """);
        yield return () => new("CS0266 constant into a property of a narrow type", """
            public static List<byte> M() => new() { 1, 2 + 3, 255 };
            public static byte[] A() => new byte[] { 1, 0x80 >> 1, 254 };
            public static (byte, short) T() => (10 + 1, -5);
            """);

        // ---- constant contexts (adding-an-operator.md §2) ----
        yield return () => new("constant contexts", """
            private const int Floor = -1 + 2;
            private const string Name = "a" + "b";
            private const bool Flag = !false;

            [DefaultValue(-1 + 2)]
            public static int Tagged { get; set; }

            public static int Defaulted(int x = 1 + 2, string s = "a" + "b", double d = -0.5) => x;

            public static int Cased(int x, string s)
            {
                switch (x)
                {
                    case -1: return 0;
                    case 1 + 1: return 2;
                }
                switch (s)
                {
                    case "a" + "b": return 1;
                }
                return x switch { > 1 and < 10 => 1, -1 => 2, _ => 3 };
            }

            public static bool Pattern(object o) => o is "x" or 1 or -1;
            """);
        yield return () => new("expression trees", """
            public static Expression<Func<int, bool>> M() => x => x > 1 && x + 1 < 10 && !(x == 3);
            public static Expression<Func<string, string>> S() => s => s.Trim().ToUpper() + "x";
            public static Expression<Func<IEnumerable<int>, int>> L() => xs => xs.Where(x => x > 0).First();
            public static Expression<Func<double, double>> D() => d => Math.Max(d, -d);
            public static Expression<Func<DateTime, DateTime>> T() => d => d.AddDays(1);
            public static Expression<Func<int, int>> U() => x => -x + ~x;
            public static Expression<Func<Box, int?>> N() => b => b == null ? 0 : b.Value;
            """);

        // ---- target-typed conversions ----
        yield return () => new("interpolated-string handlers and FormattableString", """
            public static FormattableString F(int x) => $"{x + 1}";
            public static string Concat(int x) => string.Create(null, $"{x}" + $"{x - 1}");
            public static IFormattable I(int x) => $"{x * 2}";
            public static string Created(int n) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{n + 1}");
            public static string Plain(int x, string s) => $"{x + 1} {s.Trim()}" + s.ToUpper();
            public static void Append(System.Text.StringBuilder sb, int x) => sb.Append($"{x - 1}");
            """);

        // ---- equivalent spellings of one call ----
        yield return () => new("equivalent spellings and literal suffixes", """
            public static string? Q(Box? b) => b?.Name?.Trim();
            public static int? G(Box? b) => b?.Get();
            public static int E(int x) => Ext.Twice(x) + x.Twice();
            public static long Suffix(long x) => x + 0L + 1L;
            public static uint U(uint x) => x + 0u + 1u;
            public static ulong UL(ulong x) => x * 1UL;
            public static float F(float x) => x * 0f + 1.5f;
            public static decimal M(decimal x) => x - 0m + 1.5m;
            """);

        // ---- receiver and argument side effects ----
        yield return () => new("side effects in receivers and arguments", """
            public static int M(List<int> xs, Queue<int> q)
            {
                xs.Add(q.Dequeue());
                var s = xs.Select(x => x + q.Count).Take(q.Dequeue()).Sum();
                q.Enqueue(xs.Count);
                return Math.Max(q.Dequeue(), s);
            }
            """);

        // ---- assignments and increments the removal operators target ----
        yield return () => new("readonly, ref and init assignments", """
            public sealed class Holder
            {
                private readonly int _x;
                public int Init { get; init; }
                public Holder(int x) { _x = x; Init = x + 1; }
                public int X => _x;
            }
            public static void Swap(ref int a, ref int b) { (a, b) = (b, a); }
            public static int Out(out int v) { v = 2; return v; }
            public static int RefLocal(int[] xs) { ref int r = ref xs[0]; r += 1; r++; return r; }
            """);
        yield return () => new("null-coalescing and checked arithmetic", """
            public static int M(int? x, string? s)
            {
                x ??= 1;
                s ??= "a";
                checked { x += int.MaxValue - 1; }
                return x.Value + s.Length;
            }
            """);
        yield return () => new("guards that make code reachable", """
            public static int M(int[]? xs)
            {
                if (xs is null) throw new ArgumentNullException(nameof(xs));
                if (xs.Length == 0) return 0;
                ArgumentOutOfRangeException.ThrowIfNegative(xs[0]);
                return xs[0];
            }
            public static int Loop(int n)
            {
                while (true)
                {
                    if (n > 10) return n;
                    n++;
                }
            }
            """);
        yield return () => new("unsigned and enum arithmetic", """
            public static uint M(uint a, uint b) => a - b + ~a;
            public static ulong L(ulong a) => a >> 1 | a << 2;
            public static Color Next(Color c) => c + 1;
            public static int Diff(Color a, Color b) => a - b;
            public static Color Flags(Color a) => a | Color.Blue & ~Color.Green;
            public static byte B(byte a, byte b) => (byte)(a + b);
            public static char Ch(char c) => (char)(c - 'a' + 'A');
            """);
        yield return () => new("ref returns and spans", """
            public static ref int At(int[] xs, int i) => ref xs[i + 1];
            public static int Span(ReadOnlySpan<int> s) => s.Slice(1, s.Length - 1).IndexOf(2) + s[^1];
            public static int[] Range(int[] xs) => xs[1..^1];
            """);
        // ---- string.Empty: a field read, where a literal never sits ----
        yield return () => new("CS8156 CS8081 string.Empty by ref, by in and in nameof", """
            private static int Len(in string s) => s.Length;
            public static int ByIn() => Len(in string.Empty) + Len(string.Empty);
            public static ref readonly string ByRef() => ref string.Empty;
            public static int RefLocal() { ref readonly string r = ref string.Empty; return r.Length; }
            public static string Named() => nameof(string.Empty) + nameof(string.Empty.Length);
            public static Expression<Func<string, bool>> Tree() => s => s == string.Empty;
            public static string Handled(int n) => string.Create(null, $"{n}{string.Empty}");
            public static ReadOnlySpan<char> Span() => string.Empty;
            """);
        yield return () => new("async and iterators", """
            public static async Task<int> A(Task<int> t) => await t + 1;
            public static IEnumerable<int> I(int n)
            {
                for (var i = 0; i < n; i++)
                {
                    if (i % 2 == 0) yield return i;
                }
                yield break;
            }
            """);

        // ---- ++/-- outside statement position ----
        yield return () => new("CS0201 increment in a statement-expression slot", """
            private static int _count;
            public static void Bump() => _count++;
            public static int Prop { get => _count; set => _count--; }
            public static readonly Action Tick = () => _count++;
            public static Func<Task> Later(int n) => async () => n++;
            public static void Walk(int[] a)
            {
                for (int i = 0, j = a.Length - 1; i < j; i++, --j) { (a[i], a[j]) = (a[j], a[i]); }
                var k = a.Length;
                for (k--, _count++; k >= 0; k--) { a[k]++; }
                void Local() => _count--;
                Local();
                new Thread(() => _count++).Start();
            }
            """);
        yield return () => new("CS0128 variable declared in an incremented operand", """
            public static int M(int[] a) => a[Read(out var k) - k]++;
            public static int P(int[] a, object o) => a[o is int k ? k : 0]--;
            """);
        yield return () => new("CS0023 user-defined ++ with no --, dynamic", """
            public struct Up
            {
                public int V;
                public static Up operator ++(Up u) => new Up { V = u.V + 1 };
            }
            public static Up U(Up u) => u++;
            public static object D(dynamic d) => d++;
            public static void E(List<int> xs) { var n = 0; xs.ForEach(_ => n++); }
            """);
        yield return () => new("increments through indexers, properties, refs and checked", """
            public static int Idx(Box b, int[] a, int i) => a[i++] + b.Value++ + --a[--i];
            public static int Span(Span<int> s, int i) => s[i]++ + s[++i];
            public static int Ref(int[] a, int i) { ref int r = ref a[i++]; return r++; }
            public static byte Checked(byte b) => checked(b++);
            public static int? Lifted(int? x) => x-- ?? 0;
            public static Color Next(Color c) => ++c;
            public static string Text(int i) => $"{i++}:{++i}";
            public static long Value(long n) { var id = n++; while (n-- > 0) { id += n; } return id; }
            public static Func<int> Natural(int n) { var f = () => n++; return f; }
            public static Task<int> Run(int n) => Task.Run(() => n++);
            """);
        // ---- the await guard: every wait on a task goes through Guard(..) ----
        yield return () => new("await guard: await in every syntactic home", """
            public static async Task<int> Body(Task<int> t) => await t + 1;
            public static readonly Func<Task<int>, Task<int>> Lambda = async t => await t * 2;
            public static readonly Func<Task, Task> Discard = async t => await t;
            public static async Task<int> Local(Task<int> t)
            {
                async Task<int> Inner() => await t - 1;
                static async Task<int> Pure(Task<int> u) => await u.ConfigureAwait(false) + 2;
                return await Inner() + await Pure(t);
            }
            public static async Task<int> CatchFinally(Task<int> t, Task u)
            {
                try { return await t + 1; }
                catch (InvalidOperationException) { return await t - 1; }
                catch { await u; return 0; }
                finally { await u.ConfigureAwait(false); }
            }
            public static async Task<int> Query(Task<int[]> t, Task<int[]> u) =>
                (from x in await t join y in await u on x equals y select x + 1).Sum();
            public static async Task<int> Switch(int k, Task<int> t, ValueTask<int> v) => k switch
            {
                0 => await t + 1,
                1 => await v.ConfigureAwait(false) - 1,
                _ => await t.ConfigureAwait(ConfigureAwaitOptions.None) * 2,
            };
            public static async Task Options(Task t, bool b)
            {
                await t.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                await t.ConfigureAwait(continueOnCapturedContext: b && true);
            }
            public static async Task<int> Prop(Task<int> t) => (await t) switch { > 1 => 2, _ => 3 };
            """);
        yield return () => new("await guard: operands that are not plain tasks", """
            public sealed class MyTask : Task<int> { public MyTask() : base(() => 1) { } }
            public static async Task<int> Sub(MyTask t) => await t + 1;
            public static async Task<int> Bound<T>(T t) where T : Task<int> => await t + 1;
            public static async Task Bound2<T>(T t, bool b) where T : Task { await t; if (b && true) { } }
            public static async Task<object> Dyn(dynamic d) => await d + 1;
            public static async Task Nulls(bool b, Task<int> t)
            {
                if (b && true) await (Task)null!;
                await (b ? null! : t);
                _ = await (b ? default(Task<int>)! : t) + 1;
            }
            public static async Task<int> Value(ValueTask v, ValueTask<int> w) { await v; return await w + 1; }
            public static async Task<int> Ext(IAsyncDisposable d, IAsyncEnumerable<int> xs)
            {
                var n = 0;
                await foreach (var x in xs) n += x;
                await foreach (var x in xs.ConfigureAwait(false)) n -= x;
                await using (d) { n++; }
                await using (d.ConfigureAwait(false)) { n--; }
                await using var held = d;
                return n + 1;
            }
            """);
        yield return () => new("await guard: sync waits in nameof, refs, trees and ?.", """
            public static string Named(Task<int> t) => nameof(t.Result) + nameof(Task<int>.Result) + 1;
            public static int Tree(Task<int> t)
            {
                Expression<Func<Task<int>, int>> e = x => x.Result + 1;
                Expression<Action<Task>> w = x => x.Wait();
                return e.Compile()(t) + 1;
            }
            public sealed class Holder { public Task<int> Pending = Task.FromResult(1); public Holder? Next; }
            public static int? Cond(Task? t, Task<int>? u, Holder? h)
            {
                t?.Wait();
                t?.GetAwaiter().GetResult();
                h?.Pending.Wait();
                h?.Next?.Pending.GetAwaiter().GetResult();
                return u?.Result + h?.Pending.Result + h?.Next!.Pending.Result + 1;
            }
            public static async Task<int?> CondAwait(Holder? h) => await (h?.Pending ?? Task.FromResult(0)) + 1;
            public static Task<int> MakeTask(out int k) { k = 1; return Task.FromResult(k); }
            public static int Outs(Task<int>[] a, ref Task<int> r, in Task<int> i)
            {
                ref Task<int> slot = ref a[0];
                return slot.Result + r.Result + i.Result + MakeTask(out var k).Result + k
                    + a[0].GetAwaiter().GetResult() + Volatile.Read(ref r).Result - 1;
            }
            public static async Task<int> OutAwait() => await MakeTask(out var k) + k;
            public static void Waits(Task t, Task<int> u, bool b)
            {
                t.Wait();
                ((Task)u).Wait();
                u.GetAwaiter().GetResult();
                t.ConfigureAwait(false).GetAwaiter().GetResult();
                if (b && true) t.Wait(10);
                _ = u.Result.ToString() + u.Result;
            }
            """);

        // `++*p` swapped to `*p++` is `*(p++)` once csc lexes it: on a fixed pointer, CS1656.
        yield return () => new("CS1656 prefix increment through a pointer, swapped to postfix", """
            public static unsafe int Deref(int[] a)
            {
                fixed (int* p = a)
                {
                    return ++*p + --*p;
                }
            }
            """);

        // ---- local initializer value: the value is replaced, so the initializer's own
        // writes are skipped, and a local is read after it, which a returned value never is ----
        yield return () => new("CS0165 local initializer that declares or assigns a variable read later", """
            public static int Declares(Dictionary<int, int> d, int k)
            {
                var ok = d.TryGetValue(k, out var v);
                int w;
                var got = Read(out w) > 0;
                var both = ok && got;
                return both ? v + w : 0;
            }
            public static int Writes(int i, Box b)
            {
                int k;
                var n = (k = b.Get()) + i++;
                var m = b.Value++ + Read(out i);
                return n + k + m + i;
            }
            """);

        yield return () => new("local initializers in typed, target-typed and nullable slots", """
            public static async Task<int> Typed(Box? box, string s, List<int> xs)
            {
                long total = xs.Sum();
                double half = s.Length / 2;
                byte low = (byte)(s.Length & 0xFF);
                var name = box?.Name?.Trim();
                string? upper = box?.Name?.ToUpper();
                Box? found = xs.Count > 1 ? box : null;
                var awaited = await Task.FromResult(xs.Count);
                FormattableString f = $"{s}";
                IFormattable? g = $"{s}!";
                ReadOnlySpan<char> span = s.AsSpan(1);
                object boxed = xs.Count;
                var maybe = xs.FirstOrDefault(x => x > 1);
                return (int)total + (int)half + low + (name?.Length ?? 0) + (upper?.Length ?? 0)
                    + (found?.Value ?? 0) + awaited + f.ArgumentCount + (g is null ? 0 : 1) + span.Length
                    + (boxed is int i ? i : 0) + maybe;
            }
            """);

        // ---- range tables: a long || chain of constant ranges, collapsed ----
        yield return () => new("range tables in conditions, guards, lambdas, nullable and lifted operands", """
            private static readonly bool Seeded = Probe('x');
            private const int Top = 0x90;

            private static bool Probe(char c) => c >= 0x10 && c <= 0x12 || c >= 0x20 && c <= 0x22
                || c >= 0x30 && c <= 0x32 || c >= 0x40 && c <= 0x42 || c >= 0x50 && c <= 0x52
                || c >= 0x60 && c <= 0x62 || c >= 0x70 && c <= 0x72 || c >= 0x80 && c <= 0x82
                || c > Top && c < Top + 3 || c == 0x99;

            public static int Walk(string s, int? n, Box box)
            {
                int i = 0, hits = 0;
                while (i < s.Length && (s[0] >= 'a' && s[0] <= 'b' || s[0] >= 'c' && s[0] <= 'd'
                    || s[0] >= 'e' && s[0] <= 'f' || s[0] >= 'g' && s[0] <= 'h' || s[0] >= 'i' && s[0] <= 'j'
                    || s[0] >= 'k' && s[0] <= 'l' || s[0] >= 'm' && s[0] <= 'n' || s[0] >= 'o' && s[0] <= 'p'
                    || s[0] >= 'q' && s[0] <= 'r'))
                {
                    i++;
                }

                switch (box.Value)
                {
                    case var v when v >= 1 && v <= 2 || v >= 3 && v <= 4 || v >= 5 && v <= 6 || v >= 7 && v <= 8
                        || v >= 9 && v <= 10 || v >= 11 && v <= 12 || v >= 13 && v <= 14 || v >= 15 && v <= 16
                        || v >= 17 && v <= 18:
                        hits++;
                        break;
                }

                Func<int, bool> f = x => x >= 1 && x <= 2 || x >= 3 && x <= 4 || x >= 5 && x <= 6 || x >= 7 && x <= 8
                    || x >= 9 && x <= 10 || x >= 11 && x <= 12 || x >= 13 && x <= 14 || x >= 15 && x <= 16
                    || x >= 17 && x <= 18;
                bool lifted = n >= 1 && n <= 2 || n >= 3 && n <= 4 || n >= 5 && n <= 6 || n >= 7 && n <= 8
                    || n >= 9 && n <= 10 || n >= 11 && n <= 12 || n >= 13 && n <= 14 || n >= 15 && n <= 16
                    || n >= 17 && n <= 18 || n == 99;
                return (Seeded ? 1 : 0) + (f(i) ? 1 : 0) + (lifted ? hits : i)
                    + (box.Value >= 1 && box.Value <= 2 || box.Value >= 3 && box.Value <= 4 || box.Value >= 5 && box.Value <= 6
                        || box.Value >= 7 && box.Value <= 8 || box.Value >= 9 && box.Value <= 10
                        || box.Value >= 11 && box.Value <= 12 || box.Value >= 13 && box.Value <= 14
                        || box.Value >= 15 && box.Value <= 16 || box.Value >= 17 && box.Value <= 18 ? 1 : 0);
            }

            public static Expression<Func<int, bool>> Tree() => x => x >= 1 && x <= 2 || x >= 3 && x <= 4
                || x >= 5 && x <= 6 || x >= 7 && x <= 8 || x >= 9 && x <= 10 || x >= 11 && x <= 12
                || x >= 13 && x <= 14 || x >= 15 && x <= 16 || x >= 17 && x <= 18;
            """);

        // ---- compile shapes (CompileShapeTests pins the mutants each keeps) ----
        yield return () => new("CS0019 | -> & on a user type that defines only |", """
            public readonly struct Style
            {
                public readonly int Bits;
                public Style(int bits) => Bits = bits;
                public static Style operator |(Style a, Style b) => new(a.Bits | b.Bits);
                public static Style operator &(Style a, int bits) => new(a.Bits & bits);
            }

            public readonly struct Vote
            {
                public readonly bool Yes;
                public Vote(bool yes) => Yes = yes;
                public static Vote operator &(Vote a, Vote b) => new(a.Yes && b.Yes);
                public static bool operator true(Vote v) => v.Yes;
                public static bool operator false(Vote v) => !v.Yes;
            }

            public static Style Merge(Style a, Style b, int n)
            {
                a |= b;
                return (a | b) & n;
            }

            public static bool Both(Vote a, Vote b) => a && b ? true : false;
            """);
        yield return () => new("CS0019 comparisons on types without the swapped operator", """
            public readonly struct Rank
            {
                public readonly int Value;
                public Rank(int value) => Value = value;
                public static bool operator <(Rank a, Rank b) => a.Value < b.Value;
                public static bool operator >(Rank a, Rank b) => a.Value > b.Value;
            }

            public readonly struct Mask
            {
                public static Mask operator <(Mask a, Mask b) => a;
                public static Mask operator >(Mask a, Mask b) => b;
                public static Mask operator <=(Mask a, Mask b) => a;
                public static Mask operator >=(Mask a, Mask b) => b;
            }

            public static bool Ranked(Rank a, Rank b) => a < b || a > b;

            public static Mask Masked(Mask a, Mask b) => a <= b;

            public static bool Dyn(dynamic d, DateTime t) => d < 5 && t > d;

            public static unsafe bool Before(int* p, int* q) => p < q;

            public static bool Lifted(DateTime? a, TimeSpan? b, Color? c) => a > DateTime.MinValue && b <= TimeSpan.Zero && c >= Color.Green;

            public static Expression<Func<DateTime?, Color, bool>> Tree() => (d, c) => d < DateTime.MaxValue && c > Color.Red;

            public static bool Exact(DateTimeOffset a, DateTimeOffset b, out int v) => Read(out v) > 0 && a < b;
            """);
        yield return () => new("CS0165 a call whose &local argument is the local's first write", """
            private static unsafe void Tokenize(int n, int** tokens, uint* size)
            {
                *tokens = null;
                *size = (uint)n;
            }

            private static unsafe bool Fill(int* v)
            {
                *v = 1;
                return true;
            }

            public static unsafe int First(int n, bool fill)
            {
                int* tokens;
                uint size;
                Tokenize(n, &tokens, &size);
                if (size == 0) return -1;
                int value;
                if (fill && Fill(&value)) return value;
                return tokens == null ? (int)size : tokens[0];
            }
            """);
        yield return () => new("CS0103 global:: injected into an interpolation hole", """
            public static string Describe(Task<string> content, int code) =>
                $"Got:\n{code + 1}\nContent:\n{content.Result}";

            public static async Task<string> Await(Task<string> content, int code) =>
                $"[{await content}] {code - 1:D3} {content.Result,8} {(code > 1 ? 1 : 2)}";
            """);
        yield return () => new("CS0150 a mutant in an interpolation alignment", """
            public static string Width(string name)
            {
                const int alignStandard = 13;
                const int columnWidth = 3 + 4 + 1;
                return $" {"ASCII printable characters",-(columnWidth * 2 + alignStandard + 1)} {name,alignStandard - 1}";
            }
            """);
        yield return () => new("CS0150/CS9135 is -> is not where a member shadows the type name", """
            public sealed class OnComplete { }

            public sealed class TryPull { }

            public sealed class Processor<T>
            {
                public int Count;

                private void OnComplete() => Count++;

                private void TryPull() => Count--;

                public bool Receive(object message)
                {
                    if (message is OnComplete)
                        OnComplete();
                    else if (message is TryPull)
                        TryPull();
                    else
                        return false;
                    return true;
                }
            }
            """);
        yield return () => new("a call statement removed through ?. with outs, refs, ! and nested chains", """
            public sealed class Node
            {
                public Node? Next;
                public List<int> Items = new();
                public void Touch(ref int n) => n++;
                public bool TryRead(out int v) { v = 1; return true; }
                public Node Self() => this;
            }
            public static int Removed(Node? a, Node?[] all, Func<Node?> f)
            {
                int n = 0, outer = 0;
                a?.Touch(ref n);
                a?.TryRead(out outer);
                a?.Next!.Items.Add(n);
                a?.Self()?.Next?.Items.Clear();
                all[0]?.Self().Items.Remove(1);
                f()?.Items.Add(2);
                if (a is null) a?.Items.Add(3); else a?.Items.Add(4);
                return n + outer + 1;
            }
            """);

        // ---- spacing ----
        yield return () => new("CS1073 swapped operator runs into a sign", """
            public static int Minus(int a, int b) => a + -b;
            public static int Plus(int a, int b) => a - +b;
            public static double Literal(double a) => a + -1.5;
            public static unsafe int Pointee(int a, int* p) => a * *p;
            """);

        // ---- constants ----
        yield return () => new("CS0266 constant compound operand of a narrow target", """
            public static int Narrow(sbyte a, byte? b, ushort[] c)
            {
                a += 15 - 4;
                b -= 2;
                c[0] *= 15 % 4;
                if ((a += 7 - 2) < 3) return 0;
                return a + c[0];
            }
            """);
        yield return () => new("CS0150 size of an array with an initializer", """
            public static int[] Sized() => new int[2 + 1] { 4, 5, 6 };
            public static int[,] Grid() => new int[1, 2] { { 7, 8 } };
            public static int Stack()
            {
                Span<int> s = stackalloc int[2] { 4, 5 };
                return s[0];
            }
            """);

        // ---- null handling ----
        yield return () => new("CS0266 coalesce arm narrower than the site", """
            public static int N(int? n) => n ?? 0;
            public static int L(string? s) => s?.Length ?? -1;
            public static int A(int? n) { int r = n ??= 1; return r; }
            """);
        yield return () => new("CS0201 conditional access with a discarded result", """
            public static void D(IDisposable? d) => d?.Dispose();
            public static void E(List<IDisposable?> xs) => xs.ForEach(x => x?.Dispose());
            public static void S(Box? b) { b?.Get(); }
            public static int? C(int? n) => n?.CompareTo(1);
            public static string? Q(Box? b) => b?.Name?.Trim();
            """);
    }

    [Test]
    [MethodDataSource(nameof(Shapes))]
    public async Task Every_operator_on_offers_only_compiling_mutants(Shape shape)
    {
        if (shape.Skip is not null)
        {
            Skip.Test(shape.Skip);
        }

        var source = Prelude + "\npublic static partial class Shapes\n{\n" + shape.Body + "\n}\n";
        // Both ways: --numeric-literals turns constant operands into IsActive() ternaries, which
        // hides the shapes that only break while an expression is still constant.
        foreach (var numericLiterals in new[] { false, true })
        {
            var r = Snippets.RewriteWithEveryOperator(source, numericLiterals);
            // A row the rewriter leaves untouched proves nothing; make it mutate something.
            await Assert.That(r.Catalog).IsNotEmpty();
            await Snippets.AssertMutatedCompiles(r);
            // exclude-operators and the disable comments name operators from this list.
            await Assert.That(r.Catalog.Select(m => m.Category).Where(c => !MutationOperators.Categories.Contains(c)))
                .IsEmpty();
        }
    }
}

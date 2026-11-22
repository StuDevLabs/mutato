namespace Rewriter.Tests;

/// <summary>
/// Local initializer value (#553), category <c>InitializerValue</c>, default-on. A local's computed initializer gets the value the Return family
/// would give a <c>return</c> of the local's type:
///
/// <list type="bullet">
/// <item><c>bool</c>: <c>e</c> → <c>!(e)</c></item>
/// <item>numeric: <c>e</c> → <c>0</c>, typed to the local</item>
/// <item><c>string</c>: <c>e</c> → <c>""</c></item>
/// <item>an annotated <c>T?</c> reference: <c>e</c> → <c>null</c></item>
/// </list>
///
/// What is pinned here: each positive shape's exact row; a
/// refusal for every shape that cannot compile, is equivalent, or repeats a shipped mutant;
/// and the dead-store analysis, both ways. Every snippet is compiled with the backstop off, so
/// a refusal is proven by the compiler, not argued.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class InitializerValueTests
{
    private const string Not = "local = e -> local = !(e)";
    private const string Zero = "local = e -> local = 0";
    private const string Empty = "local = e -> local = \"\"";
    private const string Null = "local = e -> local = null";

    private static string[] Rows(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "InitializerValue").Select(m => $"{m.Symbol} | {m.Replacement}")
            .Order().ToArray();

    private const string Positive = """
        using System.Diagnostics.CodeAnalysis;

        namespace Probe;

        public sealed class User
        {
            public string Name = "n";
        }

        public static class P
        {
            private static readonly Dictionary<int, User> Users = new();

            public static bool Validate(int x) => x > 2;
            public static User? Find(int id) => Users.GetValueOrDefault(id);

            [return: MaybeNull]
            public static User Lookup(int id) => Users.GetValueOrDefault(id)!;
            public static Task<int> CountAsync(List<int> xs) => Task.FromResult(xs.Count);

            public static int Bool(int x)
            {
                var ok = Validate(x);
                return ok ? 1 : 2;
            }

            public static int Both(List<int> a, List<int> b)
            {
                var both = a.Any() && b.Any();
                return both ? 1 : 2;
            }

            public static int Index(string s, char c)
            {
                var n = s.IndexOf(c);
                return n + 1;
            }

            public static int Length(string s)
            {
                var len = s.Length;
                return len * 2;
            }

            public static long Total(List<int> xs)
            {
                long total = xs.Sum();
                return total - 1;
            }

            public static long VarLong(string s)
            {
                var t = s.Length + 1L;
                return t * 3;
            }

            public static double Widened(string s)
            {
                double d = s.Length;
                return d / 2;
            }

            public static int Narrow(string s)
            {
                var b = (byte)s.Length;
                return b + 1;
            }

            public static int Name(User user)
            {
                var name = user.Name.Trim();
                return name.Length;
            }

            public static async Task<int> Awaited(List<int> xs)
            {
                var v = await CountAsync(xs);
                return v + 1;
            }

            public static int Explicit(int id)
            {
                User? u = Find(id);
                return u is null ? 0 : 1;
            }

            public static int Inferred(int id)
            {
                var u = Find(id);
                return u is null ? 0 : 1;
            }

            // under var, the initializer's nullability as the compiler reads it at the site:
            // a [MaybeNull] return may be null, so the caller must already handle it
            public static int MaybeNull(int id)
            {
                var u = Lookup(id);
                return u is null ? 0 : 1;
            }

            // two declarators, one site each
            public static int Pair(string s)
            {
                int a = s.IndexOf('a'), z = s.IndexOf('z');
                return a + z;
            }
        }
        """;

    [Test]
    public async Task Each_type_class_gets_the_Return_familys_value()
    {
        var r = Snippets.Rewrite(Positive);
        await Snippets.AssertMutatedCompiles(r);

        var expected = new (string Method, string[] Rows)[]
        {
            ("Bool", [$"{Not} | !(Validate(x))"]),
            ("Both", [$"{Not} | !(a.Any() && b.Any())"]),
            ("Index", [$"{Zero} | 0"]),
            ("Length", [$"{Zero} | 0"]),
            ("Total", [$"{Zero} | 0L"]),
            ("VarLong", [$"{Zero} | 0L"]),
            ("Widened", [$"{Zero} | 0D"]),
            ("Narrow", [$"{Zero} | (byte)0"]),
            ("Name", [$"{Empty} | \"\""]),
            ("Awaited", [$"{Zero} | 0"]),
            ("Explicit", [$"{Null} | null"]),
            ("Inferred", [$"{Null} | null"]),
            ("MaybeNull", [$"{Null} | null"]),
            ("Pair", [$"{Zero} | 0", $"{Zero} | 0"]),
        };

        foreach (var (method, rows) in expected)
        {
            await Assert.That(Rows(r, method)).IsEquivalentTo(rows).Because($"{method}\n{r.Dump()}");
        }
    }

    [Test]
    public async Task The_mutant_replaces_the_value_and_the_original_still_runs()
    {
        var r = Snippets.Rewrite(Positive);
        var asm = r.LoadMutated();

        int Index() => (int)Snippets.Call(asm, "Probe.P", "Index", ["abc", 'c'])!;

        await Assert.That(Index()).IsEqualTo(3);
        var id = r.In("Index").Single(m => m.Category == "InitializerValue").Id;
        await Assert.That(Activation.With(id, Index)).IsEqualTo(1);
    }

    // Every method here must emit NO InitializerValue row.
    private const string Refused = """
        using System.Runtime.CompilerServices;

        namespace Probe;

        public sealed class User
        {
            public string Name = "n";
            public User? Parent;
        }

        public static class R
        {
            private const int Max = 9;
            private static readonly int[] Arr = [1, 2];

            public static User Make() => new User();
            public static User? Find(int id) => id > 0 ? new User() : null;
            public static Task<int> CountAsync() => Task.FromResult(1);
            public static dynamic Dyn() => 1;
            public static IDisposable? Open() => null;
            public static T Same<T>(T t) => t;

            // the initializer declares or writes a variable the method reads later (CS0165)
            public static int DeclaresOut(Dictionary<int, int> d, int k)
            {
                var ok = d.TryGetValue(k, out var v);
                return ok ? v : 0;
            }

            public static int AssignsOut(Dictionary<int, int> d, int k)
            {
                int v;
                var ok = d.TryGetValue(k, out v);
                return ok ? v : 0;
            }

            public static int WritesRef(int i)
            {
                var n = Next(ref i);
                return n + i;
            }

            private static int Next(ref int i) => ++i;

            public static int Increments(int i)
            {
                var n = i++;
                return n + i;
            }

            public static int Assigns(string s)
            {
                int k;
                var n = k = s.Length;
                return n + k;
            }

            // literals and constants: the literal operators' sites, and never a call's result
            public static int Literals()
            {
                var n = 5;
                var b = true;
                var s = "x";
                var m = Max;
                var z = default(int);
                string? none = null;
                var shifted = 1 << 3;
                return n + (b ? 1 : 0) + s.Length + m + z + (none?.Length ?? 0) + shifted;
            }

            // a shipped operator already offers the same mutant
            public static int Shipped(bool flag, int n, string a, string b)
            {
                var neg = !flag;
                var big = n > 3;
                var same = a == b;
                var other = a != b;
                return (neg ? 1 : 0) + (big ? 1 : 0) + (same ? 1 : 0) + (other ? 1 : 0);
            }

            // already the default
            public static int AlreadyDefault()
            {
                var e = string.Empty;
                return e.Length;
            }

            // a bare copy of a local, a parameter or `this`'s value came from a mutated site
            public static int Copies(int value, string s)
            {
                var c = value;
                var t = s;
                return c + t.Length;
            }

            public static int Const()
            {
                const int k = Max + 1;
                return k;
            }

            public static int Refs()
            {
                ref int r = ref Arr[0];
                ref readonly int ro = ref Arr[1];
                return r + ro;
            }

            public static unsafe int Fixed()
            {
                fixed (int* p = Arr)
                {
                    return *p;
                }
            }

            public static int Stackalloc(int n)
            {
                Span<int> buf = stackalloc int[n];
                Span<int> buf2 = stackalloc[] { n, n };
                return buf.Length + buf2.Length;
            }

            public static int Lambdas()
            {
                Func<int, bool>? f = x => x > 1;
                var g = (int x) => x > 2;
                Func<User>? h = Make;
                return (f(1) ? 1 : 0) + (g(3) ? 1 : 0) + h().Name.Length;
            }

            // target-typed conversions
            public static int TargetTyped(int n)
            {
                FormattableString? f = $"{n}";
                IFormattable? i = $"{n}!";
                var s = $"{n}?";
                int[]? xs = [n, n];
                return f.Format.Length + i.ToString(null, null).Length + s.Length + xs.Length;
            }

            // null where the type does not admit it
            public static int NotNullable(int id)
            {
                User u = Make();
                var v = Make();
                return u.Name.Length + v.Name.Length;
            }

            // a T? member already checked: not null here, so null would only throw
            public static int NullChecked(User u)
            {
                if (u.Parent != null)
                {
                    var p = u.Parent;
                    return p.Name.Length;
                }

                return 0;
            }

            public static int Dynamic()
            {
                dynamic d = Dyn();
                var d2 = Dyn();
                return (int)d + (int)d2;
            }

            public static async Task<int> Tasks()
            {
                Task<int>? t = CountAsync();
                var t2 = CountAsync();
                return await t + await t2;
            }

            public static int Anonymous(int n)
            {
                var a = new[] { new { X = n } }.FirstOrDefault();
                var b = Same(new { Y = n });
                return (a?.X ?? 0) + b.Y;
            }

            public static int Nullable(string? s)
            {
                var len = s?.Length;
                return len ?? 0;
            }

            // the carve-out registry: exception text
            public static string Carved(int n)
            {
                Exception? ex = new ArgumentException("bad " + n);
                return ex.Message;
            }

            public static int Using()
            {
                using var r = Open();
                return r is null ? 0 : 1;
            }

            // a local function, a lambda body and a top-level field get the operator only
            // through their own locals: field initializers are not locals
            private static readonly string Field = Make().Name.Trim();
        }
        """;

    [Test]
    public async Task Refused_shapes_get_no_row_and_compile()
    {
        var r = Snippets.Rewrite(Refused);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Where(m => m.Category == "InitializerValue")).IsEmpty().Because(r.Dump());
    }

    private const string Ignored = """
        namespace Probe;

        public static class Lib
        {
            public static int Compute(int x) => x * 3;
        }

        public static class I
        {
            public static int Uses(int x)
            {
                var n = Lib.Compute(x);
                var m = x.GetHashCode();
                return n + m;
            }
        }
        """;

    [Test]
    public async Task An_ignored_method_keeps_its_result()
    {
        var r = Snippets.Rewrite(Ignored, ignoreMethods: ["Probe.Lib.Compute"]);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Rows(r, "Uses")).IsEquivalentTo(new[] { $"{Zero} | 0" }).Because(r.Dump());
        await Assert.That(r.In("Uses").Single(m => m.Category == "InitializerValue").LineText)
            .Contains("GetHashCode");
    }

    // Methods named Dead* must emit no row (the value is overwritten or never read on every
    // path); methods named Live* must emit exactly one.
    private const string Stores = """
        namespace Probe;

        public static class D
        {
            public static int F(string s) => s.Length;
            public static void Use(int n) { }

            public static int DeadOverwritten(string s)
            {
                var n = F(s);
                n = 3;
                return n;
            }

            public static int DeadOnBothBranches(string s, bool flag)
            {
                var n = F(s);
                if (flag)
                {
                    n = 1;
                }
                else
                {
                    n = 2;
                }

                return n;
            }

            public static int DeadNeverRead(string s)
            {
                var n = F(s);
                return 0;
            }

            public static int DeadInLoop(string s, int k)
            {
                var total = 0;
                for (var i = 0; i < k; i++)
                {
                    var n = F(s);
                    n = i;
                    total += n;
                }

                return total;
            }

            public static int LiveOnOneBranch(string s, bool flag)
            {
                var n = F(s);
                if (flag)
                {
                    n = 1;
                }

                return n;
            }

            public static int LiveCompound(string s)
            {
                var n = F(s);
                n += 1;
                return n;
            }

            public static int LiveSelfRead(string s)
            {
                var n = F(s);
                n = n + 1;
                return n;
            }

            public static int LiveInCondition(string s)
            {
                var n = F(s);
                if (n > 2)
                {
                    return 1;
                }

                return 0;
            }

            public static int LiveAcrossLoop(string s, int k)
            {
                var n = F(s);
                for (var i = 0; i < k; i++)
                {
                    Use(n);
                    n = i;
                }

                return 0;
            }

            public static int LiveCaptured(string s)
            {
                var n = F(s);
                Func<int> read = () => n;
                n = 4;
                return read();
            }

            public static int LiveLocalFunction(string s)
            {
                var n = F(s);
                Use(Read());
                n = 4;
                return 0;

                int Read() => n;
            }

            public static int LiveInCatch(string s)
            {
                var n = F(s);
                try
                {
                    n = int.Parse(s);
                }
                catch (FormatException)
                {
                    return n;
                }

                return 0;
            }

            // the overwrite is in a try block that a handler leaves, and the read after it sees
            // the initial value when int.Parse throws
            public static int LiveWriteInTry(string s)
            {
                var n = F(s);
                try
                {
                    n = int.Parse(s);
                }
                catch (FormatException)
                {
                }

                return n;
            }

            // a constant stored first thing in the try block: nothing can throw before it
            public static int DeadConstantFirstInTry(string s)
            {
                var n = F(s);
                try
                {
                    n = 3;
                }
                catch (FormatException)
                {
                }

                return n;
            }

            // the same constant, after a call that can throw: the initial value can be returned
            public static int LiveConstantAfterThrowInTry(string s)
            {
                var n = F(s);
                try
                {
                    _ = int.Parse(s);
                    n = 3;
                }
                catch (FormatException)
                {
                }

                return n;
            }

            // the declaration is in the same try block: an exception leaves the local's scope
            public static int DeadWriteInSameTry(string s)
            {
                try
                {
                    var n = F(s);
                    n = int.Parse(s);
                    return n;
                }
                catch (FormatException)
                {
                    return 0;
                }
            }

            // a query clause is a lambda: the select reads n whenever the caller enumerates
            public static IEnumerable<int> LiveInQuery(string s, List<int> xs)
            {
                var n = F(s);
                return from x in xs select x + n;
            }

            public static int LiveInsideLambda(List<string> xs) => xs.Sum(x =>
            {
                var n = F(x);
                return n * 2;
            });

            public static int LiveInLocalFunction(string s)
            {
                return Inner(s);

                static int Inner(string t)
                {
                    var n = F(t);
                    return n * 2;
                }
            }

        }
        """;

    [Test]
    public async Task Dead_stores_get_no_row_and_live_ones_do()
    {
        var r = Snippets.Rewrite(Stores);
        await Snippets.AssertMutatedCompiles(r);
        var byMethod = r.Catalog.Where(m => m.Category == "InitializerValue").GroupBy(m => m.MethodName)
            .ToDictionary(g => g.Key, g => g.Count());

        await Assert.That(byMethod.Keys.Where(k => k.StartsWith("Dead"))).IsEmpty().Because(r.Dump());
        foreach (var live in new[]
        {
            "LiveOnOneBranch",
            "LiveCompound",
            "LiveSelfRead",
            "LiveInCondition",
            "LiveAcrossLoop",
            "LiveCaptured",
            "LiveLocalFunction",
            "LiveInCatch",
            "LiveInsideLambda",
            "LiveInLocalFunction",
            "LiveWriteInTry",
            "LiveInQuery",
            "LiveConstantAfterThrowInTry",
        })
        {
            await Assert.That(byMethod.GetValueOrDefault(live)).IsEqualTo(1).Because($"{live}\n{r.Dump()}");
        }
    }
}

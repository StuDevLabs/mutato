namespace Rewriter.Tests;

/// <summary>
/// The return-value family (#412) — category <c>Return</c>, default-on. A returned value is replaced by its type's default, or negated
/// for <c>bool</c>:
///
/// <list type="bullet">
/// <item><c>bool</c>: <c>return e</c> → <c>return !(e)</c></item>
/// <item>numeric: → <c>return 0</c>, unless <c>e</c> is already a constant zero</item>
/// <item><c>string</c>: → <c>return ""</c>, unless <c>e</c> is already empty</item>
/// <item>a nullable reference: → <c>return null</c>, only where the declared type admits it</item>
/// </list>
///
/// Block returns, expression bodies and the awaited value of <c>async Task&lt;T&gt;</c> /
/// <c>ValueTask&lt;T&gt;</c> are mutated alike. Every snippet is compiled with the backstop
/// off, so a refusal is proven by the compiler, not argued.
/// </summary>
[NotInParallel(Activation.NotInParallelGroup)]
public class ReturnValueTests
{
    private static string[] Returns(Rewritten r, string method) =>
        r.In(method).Where(m => m.Category == "Return").Select(m => $"{m.Symbol} | {m.Replacement}").Order().ToArray();

    private const string Bools = """
        namespace Probe;

        public static class B
        {
            public static bool Block(int n)
            {
                return n.ToString().Length > 1 && n % 2 == 1;
            }
        }
        """;

    [Test]
    public async Task A_bool_block_return_is_negated()
    {
        var r = Snippets.Rewrite(Bools);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(Returns(r, "Block")).IsEquivalentTo(new[]
        {
            "return e -> return !(e) | !(n.ToString().Length > 1 && n % 2 == 1)",
        }).Because(r.Dump());
    }

    // Each type class in each syntactic shape: block return, expression body, async
    // Task<T> and async ValueTask<T> — plus the member kinds an expression body comes in.
    private const string Shapes = """
        namespace Probe;

        public sealed class Node
        {
            public string Name = "n";
        }

        public sealed class S
        {
            private readonly int _n;
            private readonly string _s;
            public S(int n, string s) { _n = n; _s = s; }

            // bool
            public bool BoolBlock() { return _n > 1 && _s.Length > 0; }
            public bool BoolArrow() => _s.StartsWith('a');
            public async Task<bool> BoolTask() { await Task.Yield(); return _s.Contains('b'); }
            public async ValueTask<bool> BoolValueTask() { await Task.Yield(); return _s.EndsWith('c'); }

            // numeric
            public int IntBlock() { return _n * 2; }
            public long LongArrow() => _n + 1L;
            public async Task<double> DoubleTask() { await Task.Yield(); return _n / 2.0; }
            public async ValueTask<decimal> DecimalValueTask() { await Task.Yield(); return _n; }
            public byte ByteArrow() => (byte)_n;

            // string
            public string StringBlock() { return _s.Trim(); }
            public string StringArrow() => _s + "!";
            public async Task<string> StringTask() { await Task.Yield(); return _s.ToUpper(); }
            public async ValueTask<string> StringValueTask() { await Task.Yield(); return $"{_n}"; }

            // nullable reference
            public Node? NodeBlock() { return new Node(); }
            public Node? NodeArrow() => Make();
            public async Task<Node?> NodeTask() { await Task.Yield(); return Make(); }
            public async ValueTask<object?> ObjectValueTask() { await Task.Yield(); return _s; }
            public async ValueTask<Node?> NodeValueTask() { await Task.Yield(); return Make(); }
            public async Task<int> IntAsyncArrow() => await Task.FromResult(_n) + 1;

            // lambdas assigned to members: the delegate type is declared, not inferred
            public Func<int, bool> IsBig = x => x > 10 && x < 100;
            public Func<string> Shout { get; } = () => "n".ToUpper();
            private Func<int>? _twice;
            public int Twice() { _twice = () => _n * 2; return _twice(); }
            public Func<Task<int>> Later = async () => { await Task.Yield(); return 7 * 6; };

            // member kinds an expression body comes in
            public int Prop => _n - 1;
            public int Accessor { get => _n + 2; }
            public int this[int i] => _n + i;
            public int Local() { return Twice(); int Twice() => _n * 2; }
            public static bool operator true(S s) => s._n > 0 || s._s.Length > 0;
            public static bool operator false(S s) => s._n == 0;

            private static Node Make() => new Node();
        }
        """;

    [Test]
    public async Task Every_type_class_is_mutated_in_every_return_shape()
    {
        var r = Snippets.Rewrite(Shapes);
        await Snippets.AssertMutatedCompiles(r);

        const string Not = "return e -> return !(e)";
        const string Zero = "return e -> return 0";
        const string Empty = "return e -> return \"\"";
        const string Null = "return e -> return null";

        var expected = new (string Method, string Row)[]
        {
            ("BoolBlock", $"{Not} | !(_n > 1 && _s.Length > 0)"),
            ("BoolArrow", $"{Not} | !(_s.StartsWith('a'))"),
            ("BoolTask", $"{Not} | !(_s.Contains('b'))"),
            ("BoolValueTask", $"{Not} | !(_s.EndsWith('c'))"),
            ("IntBlock", $"{Zero} | 0"),
            ("LongArrow", $"{Zero} | 0L"),
            ("DoubleTask", $"{Zero} | 0D"),
            ("DecimalValueTask", $"{Zero} | 0M"),
            ("ByteArrow", $"{Zero} | (byte)0"),
            ("StringBlock", $"{Empty} | \"\""),
            ("StringArrow", $"{Empty} | \"\""),
            ("StringTask", $"{Empty} | \"\""),
            ("StringValueTask", $"{Empty} | \"\""),
            ("NodeBlock", $"{Null} | null"),
            ("NodeArrow", $"{Null} | null"),
            ("NodeTask", $"{Null} | null"),
            ("ObjectValueTask", $"{Null} | null"),
            ("NodeValueTask", $"{Null} | null"),
            ("IntAsyncArrow", $"{Zero} | 0"),
            ("get_Prop", $"{Zero} | 0"),
            ("get_Accessor", $"{Zero} | 0"),
            ("get_Item", $"{Zero} | 0"),
            ("op_True", $"{Not} | !(s._n > 0 || s._s.Length > 0)"),
        };

        foreach (var (method, row) in expected)
        {
            await Assert.That(Returns(r, method)).IsEquivalentTo(new[] { row })
                .Because($"{method}\n{r.Dump()}");
        }

        // The local function's own body and the call that returns its value are two sites.
        await Assert.That(Returns(r, "Local")).IsEquivalentTo(new[] { $"{Zero} | 0", $"{Zero} | 0" })
            .Because(r.Dump());
        // Member-assigned lambdas: a field initializer runs in the constructor, and the one
        // assigned in Twice sits beside Twice's own `return _twice()`.
        await Assert.That(Returns(r, ".ctor")).IsEquivalentTo(new[]
        {
            $"{Not} | !(x > 10 && x < 100)",
            $"{Empty} | \"\"",
            $"{Zero} | 0",
        }).Because(r.Dump());
        await Assert.That(Returns(r, "Twice")).IsEquivalentTo(new[] { $"{Zero} | 0", $"{Zero} | 0" })
            .Because(r.Dump());

        // `s._n == 0` is Equality's negation already.
        await Assert.That(Returns(r, "op_False")).IsEmpty().Because(r.Dump());
    }

    // Every method here must emit NO Return row. Each is either a mutant that cannot compile,
    // one that is equivalent, or one a shipped operator already offers.
    private const string Refused = """
        #define LIVE
        namespace Probe;

        public sealed class Node
        {
        }

        public sealed class R
        {
            private readonly int[] _a = [1, 2];
            private readonly int _n = 3;
            private readonly string _s = "s";

            // the value is a call that never returns, and the negation still makes the call, so
            // it can never run: an equivalent mutant (FlatSharp's generated
            // `=> FSThrow.NotMutable_DeserializedVector()`)
            public bool Unsupported() => Fail.Bool();

            // already the default
            public int Zero() { return 0; }
            public long ZeroLong() => 0L;
            public double ZeroDouble() => 0.0;
            public double NegativeZero() => -0.0;
            public float ZeroFloat() => 0f;
            public decimal ZeroDecimal() => 0m;
            public int ZeroDefault() { return default; }
            public string Empty() { return ""; }
            public string EmptyField() => string.Empty;
            public Node? Null() { return null; }
            public Node? NullDefault() => default;

            // a shipped operator already offers this exact mutant
            public bool Literal() { return false; }
            public bool Negated() => !(_n > 1 && _s.Length > 0);
            public bool Equal() => _n == 2;
            public bool Less() { return _n < 2; }
            public string Text() { return "abc"; }

            // `ref` returns: the value is a location, not a value
            public ref int Ref() { return ref _a[0]; }
            public ref readonly int RefReadonly() => ref _a[1];

            // iterators carry no `return e`
            public IEnumerable<int> Iterator() { yield return _n; yield break; }
            public async IAsyncEnumerable<int> AsyncIterator() { await Task.Yield(); yield return _n; }

            // non-nullable reference in a nullable-enabled context: null would be CS8603
            public Node NonNull() => new Node();
            public List<int> NonNullList() { return new List<int> { _n }; }

            // a lambda as the value has no natural type for the ternary to take
            public Func<int>? Delegate() => () => _n;

            // lambdas and anonymous methods: the return type is the delegate's, often
            // inferred from the body
            public void Lambdas()
            {
                Func<int> f = () => _n + 1;
                var g = () => _n * 2;
                Func<bool> h = () => { return _n > 1 && _s.Length > 1; };
                Func<string> d = delegate { return _s.Trim(); };
                var lengths = new[] { "a" }.Select(x => x.Length).Sum();
                _ = lengths + f() + g() + (h() ? 1 : 0) + d().Length;
            }

            // generic T: refused unless it is known to be a reference type
            public T Id<T>(T x) => x;
            public T? Maybe<T>(T x) => x;
            public T Struct<T>(T x) where T : struct => x;

            // types outside the family
            public int? NullableInt() => _n;
            public char Char() => _s[0];
            public DayOfWeek Enum() => (DayOfWeek)_n;
            public dynamic Dynamic() => _s;
            public void Void() { return; }
            public async Task Plain() { await Task.Yield(); return; }

            // a constant hash keeps the Equals / GetHashCode contract: only a test that
            // asserts a hash value can tell, so `return 0` here is an equivalent (LunrCore)
            public override int GetHashCode() => _n * 31 + _s.Length;

            // the value is what assigns an `out` parameter: a constant in its place leaves it
            // unassigned at the return, CS0177 (Cake.Core's PropertyAliasGenerator)
            public string Generate(bool c, out string hash)
            {
                if (c)
                {
                    return Fill(out hash);
                }

                hash = "";
                return "x";
            }
            private static string Fill(out string hash) => hash = "h";

            // a target-typed conversion from the value: `null : $"…"` has the natural type
            // string, which does not convert to FormattableString (CS0029)
            public FormattableString? Formattable() => $"{_n}";
            public IFormattable? AsFormattable() { return $"{_s}!"; }

            // an int constant narrowed to byte / ushort: `cond ? (byte)0 : 5` has no natural
            // type, so it would bind only by C# 9's target-typed conditional
            public byte Five() => 5;
            public ushort Seven() { return 7; }

            // a null Task is a crash at the await, not a returned value
            public Task<int>? NotAsync() => Task.FromResult(_n);
            public Task? Bare() { return Task.Delay(_n); }

            // a lambda that is not assigned to a member: a local, an argument, nested
            public void Nested()
            {
                Func<int> local = () => _n + 1;
                Func<int, IEnumerable<int>> outer = x => new[] { x }.Select(y => y + 1);
                _ = local() + outer(1).Sum();
            }

            // a declaration the negation would duplicate
            public bool Parsed(string s) { return int.TryParse(s, out var v) && v > 0; }

            // no expression to mutate
            public int Throws() => throw new InvalidOperationException();

        #nullable disable
            // oblivious: the declared Task admits null, and is still not a value
            public Task<string> ObliviousTask() => Task.FromResult(_s);
        #nullable restore

            // a directive inside the value: the negation repeats the value, and a repeated
            // `#if` without its `#endif` breaks the whole file (Shouldly's Numerics.cs)
            public static bool Numeric(object? o)
            {
                return o is int or long
        #if LIVE
                    or Half
        #endif
                    ;
            }

        }

        public static class Fail
        {
            [System.Diagnostics.CodeAnalysis.DoesNotReturn]
            public static bool Bool() => throw new NotSupportedException();
        }
        """;

    [Test]
    public async Task Refuses_every_site_outside_the_family()
    {
        var r = Snippets.Rewrite(Refused);
        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Where(m => m.Category == "Return")).IsEmpty()
            .Because($"every return here is refused\n{r.Dump()}");
    }

    // Sites that would be easy to over-refuse: each emits, and each compiles.
    private const string Edges = """
        #define LIVE
        using IntTask = System.Threading.Tasks.Task<int>;
        using PlainTask = System.Threading.Tasks.Task;
        namespace Probe;

        public class Node
        {
        }

        public sealed class E
        {
            private readonly int _n = 3;

            // a type parameter known to be a reference type admits null when annotated
            public T? ClassBound<T>(T x) where T : class => x;
            public T? BaseBound<T>(T x) where T : Node => x;

            // an int widened to the declared long / double: the zero is OF the declared type
            public long Widened() { return _n; }
            public double Promoted() => _n;

            // a declaration inside a value whose replacement is a constant is fine
            public int Parsed(string s) { return int.TryParse(s, out var v) ? v : 1; }

            // target-typed values
            public Node? TargetTyped() { return new(); }
            public int[]? Collection() => [_n];

            // a constant other than the default is still a value to replace
            public int One() => 1;

            // named like a throw helper but it returns: only [DoesNotReturn] refuses
            public bool ThrowLike() => ThrowIfOdd(_n);
            private static bool ThrowIfOdd(int n) => n % 2 == 0;

            // a call that never returns, replaced by a constant: the replacement skips the call
            // and its exception, so a test that expects the throw kills it
            public int Indexer(int i) { return Fail.Value<int>(); }
            public string Message() => Fail.Value<string>();
            public Node? Missing() { return Fail.Value<Node?>(); }

            // floating-point constants no decimal can hold, or that round to a decimal zero:
            // each is a value, not a zero, and none may throw (a throw drops the whole file)
            public double Max() => double.MaxValue;
            public double NotANumber() => double.NaN;
            public float Infinite() => float.PositiveInfinity;
            public double Tiny() => 1e-40;

            // a mutated expression body becomes a block for the recursion guard; the `;` it
            // drops carried the newline the next `#endif` needs (OpenTelemetry's
            // BaggagePropagator, reverted whole by the backstop: CS1040)
        #if LIVE
            public static bool Guarded(string s) =>
                s.Contains('x');
        #endif

            // an async expression body whose task type is an alias: the recursion guard turns
            // it into a block, and only the semantic model knows whether that block returns
            public async IntTask Aliased() => await Task.FromResult(_n) + 1;
            public async PlainTask AliasedPlain() => await Task.Delay(_n + 1);

            // alternative declarations sharing one `;` after `#endif`: the directives are the
            // `;`'s leading trivia, outside the value, and the guard pass drops that `;`
        #if LIVE
            public static int Alt(int n) => n * 3
        #else
            public static int Alt(int n) => n * 4
        #endif
            ;

            // a string constant returned as object?: String blanks it to "", which is not null
            public object? Boxed() => "value";
            private const string Named = "named";
            public object? BoxedConst() { return Named; }

            // the directives sit on the `;`, outside the value, which appears only once
            public static int Width(int n)
            {
                return n
        #if WIDE
                    * 2
        #endif
                    ;
            }
        }

        #nullable disable
        public static class Oblivious
        {
            // nullable-oblivious: the declared type admits null
            public static Node Make() => new Node();
            public static List<int> List() { return new List<int>(); }
        }
        #nullable restore

        public static class Fail
        {
            [System.Diagnostics.CodeAnalysis.DoesNotReturn]
            public static T Value<T>() => throw new IndexOutOfRangeException();
        }
        """;

    [Test]
    public async Task Emits_at_the_edges_of_the_refusals()
    {
        var r = Snippets.Rewrite(Edges);
        await Snippets.AssertMutatedCompiles(r);

        var expected = new (string Method, string Row)[]
        {
            ("ClassBound", "return e -> return null | null"),
            ("BaseBound", "return e -> return null | null"),
            ("Widened", "return e -> return 0 | 0L"),
            ("Promoted", "return e -> return 0 | 0D"),
            ("Parsed", "return e -> return 0 | 0"),
            ("TargetTyped", "return e -> return null | null"),
            ("Collection", "return e -> return null | null"),
            ("One", "return e -> return 0 | 0"),
            ("ThrowLike", "return e -> return !(e) | !(ThrowIfOdd(_n))"),
            ("Indexer", "return e -> return 0 | 0"),
            ("Message", "return e -> return \"\" | \"\""),
            ("Missing", "return e -> return null | null"),
            ("Max", "return e -> return 0 | 0D"),
            ("NotANumber", "return e -> return 0 | 0D"),
            ("Infinite", "return e -> return 0 | 0F"),
            ("Tiny", "return e -> return 0 | 0D"),
            ("Width", "return e -> return 0 | 0"),
            ("Boxed", "return e -> return null | null"),
            ("Aliased", "return e -> return 0 | 0"),
            ("Alt", "return e -> return 0 | 0"),
            ("BoxedConst", "return e -> return null | null"),
            ("Guarded", "return e -> return !(e) | !(s.Contains('x'))"),
            ("Make", "return e -> return null | null"),
            ("List", "return e -> return null | null"),
        };

        foreach (var (method, row) in expected)
        {
            await Assert.That(Returns(r, method)).IsEquivalentTo(new[] { row })
                .Because($"{method}\n{r.Dump()}");
        }
    }

    private const string Live = """
        namespace Probe;

        public static class Api
        {
            public static bool IsEven(int n) => n % 2 is 0;
            public static int Square(int n) { return n * n; }
            public static string Greet(string who) => "hi " + who;
            public static object? Box(int n) { return n.ToString(); }
            public static async Task<int> Later(int n) { await Task.Yield(); return n + 1; }
            public static int AwaitLater(int n) => Later(n).GetAwaiter().GetResult();
        }
        """;

    [Test]
    public async Task Each_mutant_is_inert_at_baseline_and_changes_the_returned_value_when_selected()
    {
        var r = Snippets.Rewrite(Live);
        await Snippets.AssertMutatedCompiles(r);
        var pristine = r.LoadPristine();
        var mutated = r.LoadMutated();

        object? Probe(System.Reflection.Assembly asm, string method, object? arg) =>
            Snippets.Call(asm, "Probe.Api", method, arg);

        var cases = new (string Method, object? Arg, object? Pristine, object? Mutant)[]
        {
            ("IsEven", 4, true, false),
            ("Square", 3, 9, 0),
            ("Greet", "bo", "hi bo", ""),
            ("Box", 7, "7", null),
            ("AwaitLater", 5, 6, 0),
        };

        foreach (var c in cases)
        {
            var site = c.Method == "AwaitLater" ? "Later" : c.Method;
            var id = r.In(site).Single(m => m.Category == "Return").Id;

            await Assert.That(Probe(pristine, c.Method, c.Arg)).IsEqualTo(c.Pristine);
            await Assert.That(Probe(mutated, c.Method, c.Arg)).IsEqualTo(c.Pristine)
                .Because($"instrumentation changed inactive behaviour at {c.Method}");
            await Assert.That(Activation.With(id, () => Probe(mutated, c.Method, c.Arg))).IsEqualTo(c.Mutant)
                .Because($"Return mutant #{id} at {site} did not change the value\n{r.Dump()}");
        }
    }
}

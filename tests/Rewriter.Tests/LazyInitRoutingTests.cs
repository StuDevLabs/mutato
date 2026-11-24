namespace Rewriter.Tests;

/// <summary>
/// Lazy static initialization (#569). A null check on a static field that guards its own
/// assignment runs on every call, so the second coverage pass sees it and the first-touch scan
/// never flags it. But only its FIRST evaluation decides anything: once the field is set, a warm
/// worker takes the same path whatever the mutant does, so a flipped check (Pidgin's
/// <c>if (_returnUnit == null)</c> made <c>!=</c>) falsely survives. Its mutants go cold, where
/// the mutant is active before the field is first filled.
/// <para>
/// The must-not-route half: a false hit costs a full-suite cold run per mutant, so a null check
/// on a parameter, a local or an instance field, or one that guards no assignment to the field,
/// stays warm, and so does code after the pattern or in a lambda the pattern only builds.
/// </para>
/// </summary>
public class LazyInitRoutingTests
{
    private static async Task<Rewritten> Rewrite(string source)
    {
        var r = Snippets.Rewrite(source);
        await Snippets.AssertMutatedCompiles(r);
        return r;
    }

    private static async Task AssertLazy(Rewritten r, string lineFragment, bool cold)
    {
        var rows = r.Catalog.Where(m => m.LineText.Contains(lineFragment)).ToList();
        await Assert.That(rows).IsNotEmpty().Because($"'{lineFragment}' should carry mutants:\n{r.Dump()}");
        await Assert.That(rows.All(m => m.LazyInit == cold)).IsTrue()
            .Because($"'{lineFragment}' mutants should be {(cold ? "cold (lazy init)" : "warm")}:\n{r.Dump()}");
    }

    [Test]
    public async Task The_null_check_guarding_a_static_fields_assignment_is_cold()
    {
        // Pidgin's Parser<TToken, T>.ReturnUnit, the confirmed false survivor.
        var r = await Rewrite("""
            namespace Probe;
            public sealed class Parser<T>
            {
                private static object? _returnUnit;
                private readonly int _n = 1;

                private static object ReturnUnit
                {
                    get
                    {
                        if (_returnUnit == null)
                        {
                            _returnUnit = Make(2 + 1);
                        }

                        return _returnUnit;
                    }
                }

                private static object Make(int n) => n;

                public object Get() => _n > 0 ? ReturnUnit : "none";
            }
            """);

        await AssertLazy(r, "_returnUnit == null", cold: true);
        await AssertLazy(r, "2 + 1", cold: true);
        await AssertLazy(r, "_n > 0", cold: false);
    }

    [Test]
    public async Task The_is_null_and_reversed_forms_and_a_braceless_body_are_cold()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Cache
            {
                private static string? _a;
                private static string? _b;

                public static string A()
                {
                    if (_a is null) _a = "a" + "1";
                    return _a;
                }

                public static string B()
                {
                    if (null == Cache._b)
                    {
                        Cache._b = string.Concat("b", "2");
                    }
                    return Cache._b + "!";
                }
            }
            """);

        await AssertLazy(r, "\"a\" + \"1\"", cold: true);
        await AssertLazy(r, "null == Cache._b", cold: true);
        // After the pattern: runs every call and reads the cached value, so warm sees it.
        await AssertLazy(r, "Cache._b + \"!\"", cold: false);
    }

    [Test]
    public async Task A_coalescing_assignment_to_a_static_field_is_cold()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Cache
            {
                private static int[]? _table;
                private static int? _seed;

                public static int[] Table => _table ??= Build(3 * 2);
                // The return mutant spans the whole body and runs on every call: warm. The pattern's own
                // initializer (its own line) goes cold.
                public static int Seed() => (_seed ?? (_seed =
                    4 - 1)).Value;

                private static int[] Build(int n) => new int[n];

                public static int Width(int k) => k * 5;
            }
            """);

        await AssertLazy(r, "3 * 2", cold: true);
        await AssertLazy(r, "4 - 1", cold: true);
        await AssertLazy(r, "k * 5", cold: false);
    }

    [Test]
    public async Task The_early_return_form_is_cold()
    {
        // if (F != null) return F; F = ...; return F; — the check is the same switch flipped.
        var r = await Rewrite("""
            namespace Probe;
            public static class Cache
            {
                private static string? _name;

                public static string Name()
                {
                    if (_name != null)
                    {
                        return _name;
                    }
                    _name = "n" + "x";
                    return _name + "!";
                }
            }
            """);

        await AssertLazy(r, "_name != null", cold: true);
        // The fall-through initializer fills the field once, like the body of the == form.
        await AssertLazy(r, "\"n\" + \"x\"", cold: true);
        // After it: runs on the first call only too, but reads the cache; measured, not inferred.
        await AssertLazy(r, "return _name + \"!\";", cold: false);
    }

    [Test]
    public async Task The_early_return_form_with_a_returned_assignment_is_cold()
    {
        // if (F != null) return F; return F = ...; — the initializer sits in a return, not an expression statement.
        var r = await Rewrite("""
            namespace Probe;
            public static class Cache
            {
                private static string? _tag;

                public static string Tag()
                {
                    if (_tag != null)
                    {
                        return _tag;
                    }
                    return _tag =
                        "t" + "g";
                }

                public static int Len(string s) => s.Length * 2;
            }
            """);

        await AssertLazy(r, "_tag != null", cold: true);
        await AssertLazy(r, "\"t\" + \"g\"", cold: true);
        await AssertLazy(r, "s.Length * 2", cold: false);
    }

    [Test]
    public async Task A_negative_check_that_does_not_return_stays_warm()
    {
        // F is written on every call: nothing here is cached.
        var r = await Rewrite("""
            namespace Probe;
            public static class Counter
            {
                private static string? _last;

                public static int Bump(int n)
                {
                    if (_last != null) n += 1;
                    _last = "v" + "1";
                    return n * 3;
                }
            }
            """);

        await AssertLazy(r, "_last != null", cold: false);
        await AssertLazy(r, "\"v\" + \"1\"", cold: false);
    }

    [Test]
    public async Task An_assignment_inside_a_nested_local_function_does_not_count()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Cache
            {
                private static string? _f;

                public static int Get()
                {
                    if (_f == null)
                    {
                        void Init() { _f = "x"; }
                        return 2 + 1;
                    }
                    return _f.Length;
                }
            }
            """);

        await AssertLazy(r, "2 + 1", cold: false);
    }

    [Test]
    public async Task A_check_and_an_assignment_on_different_constructions_do_not_match()
    {
        var r = await Rewrite("""
            namespace Probe;
            public static class Slot<T>
            {
                public static object? Value;
            }

            public static class User
            {
                public static int Get()
                {
                    if (Slot<int>.Value == null)
                    {
                        Slot<string>.Value = 5 - 2;
                    }
                    return 1;
                }
            }
            """);

        await AssertLazy(r, "5 - 2", cold: false);
    }

    [Test]
    public async Task Null_checks_on_parameters_locals_and_instance_fields_stay_warm()
    {
        var r = await Rewrite("""
            namespace Probe;
            public sealed class Holder
            {
                private string? _inst;
                private static string? _shared;

                public string Inst()
                {
                    if (_inst == null)
                    {
                        _inst = "i" + "1";
                    }
                    return _inst;
                }

                public static int Arg(string? s)
                {
                    if (s == null)
                    {
                        s = "p" + "2";
                    }
                    return s.Length;
                }

                // Checks a static field but never assigns it here: not a lazy init.
                public static int Read()
                {
                    if (_shared == null)
                    {
                        return 7 - 1;
                    }
                    return _shared.Length;
                }

                public static void Set(string v) => _shared = v;
            }
            """);

        await AssertLazy(r, "\"i\" + \"1\"", cold: false);
        await AssertLazy(r, "\"p\" + \"2\"", cold: false);
        await AssertLazy(r, "7 - 1", cold: false);
    }

    [Test]
    public async Task A_lambda_the_lazy_init_only_builds_stays_warm()
    {
        // The lambda runs on every Apply, long after the field is filled, and reads the active
        // mutant when it runs: warm judges it honestly.
        var r = await Rewrite("""
            namespace Probe;
            public static class Cache
            {
                private static Func<int, int>? _f;

                public static int Apply(int x)
                {
                    _f ??= v =>
                        v + 9;
                    return _f(x);
                }
            }
            """);

        await AssertLazy(r, "v + 9", cold: false);
    }
}

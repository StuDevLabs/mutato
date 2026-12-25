using Mutato;

namespace Rewriter.Tests;

/// <summary>
/// InlineIL.Fody rewrites, after csc, the IL of every method that calls its API, and rejects the build when a schema
/// broke a pattern it looks for. A member that uses the API gets no mutants and is counted; its neighbours keep theirs.
/// </summary>
public class InlineIlTests
{
    // The slice of InlineIL's API the snippets use, in its own namespace as the package has it.
    private const string Api = """
        namespace InlineIL
        {
            public static class IL
            {
                public static void Push<T>(T value) => throw new InvalidOperationException();
                public static T Return<T>() => throw new InvalidOperationException();
                public static class Emit
                {
                    public static void Ldtoken(TypeRef type) => throw new InvalidOperationException();
                    public static void Ceq() => throw new InvalidOperationException();
                }
            }

            public sealed class TypeRef(string assembly, string name)
            {
                public string Full => assembly + name;
                public static TypeRef Type<T>() => new("", typeof(T).Name);
            }
        }
        """;

    private const string Weaved = """
        using InlineIL;
        using static InlineIL.IL;
        using static InlineIL.IL.Emit;
        using static InlineIL.TypeRef;

        namespace Probe;

        public class Woven
        {
            public static bool ByStaticImport(int x)
            {
                Push(x + 1);
                Ceq();
                return Return<bool>();
            }

            public static bool Qualified(int x)
            {
                global::InlineIL.IL.Push(x + 1);
                return IL.Return<bool>();
            }

            public static RuntimeTypeHandle Handle
            {
                get
                {
                    Ldtoken(new TypeRef("System.Runtime", "System.Void"));
                    return Return<RuntimeTypeHandle>();
                }
            }

            public static bool InLocalFunction(object o, int x)
            {
                return x > 3 && Fast(o);

                static bool Fast(object o)
                {
                    Push(o);
                    return Return<bool>();
                }
            }

            public static int InLambda(int x)
            {
                Func<int, int> twice = y => { Push(y * 2); return Return<int>(); };
                return twice(x) + 1;
            }

            private static readonly Func<int, int> Field = y => { Push(y * 2); return Return<int>(); };

            public static int Kept(int x) => x + 1;
        }
        """;

    private const string Lookalike = """
        namespace Mine
        {
            public static class IL
            {
                public static void Push<T>(T value) { }
                public static T Return<T>() => default!;
                public static class Emit { public static void Ceq() { } }
            }
        }

        namespace Probe
        {
            using Mine;

            public static class Plain
            {
                public static bool Named(int x)
                {
                    IL.Push(x + 1);
                    IL.Emit.Ceq();
                    return IL.Return<bool>();
                }
            }
        }
        """;

    private static readonly Lazy<Rewritten> R = new(() => Snippets.Rewrite(
        new Dictionary<string, string> { ["Api.cs"] = Api, ["Woven.cs"] = Weaved, ["Lookalike.cs"] = Lookalike },
        scopeFiles: ["Woven.cs", "Lookalike.cs"]));

    [Test]
    public async Task A_member_that_calls_InlineIL_gets_no_mutants_and_its_neighbours_keep_theirs()
    {
        await Snippets.AssertMutatedCompiles(R.Value);
        await Assert.That(
                R.Value.Catalog.Where(m => m.DeclaringType == "Probe.Woven").Select(m => m.MethodName).Distinct())
            .IsEquivalentTo(["Kept"]).Because(R.Value.Dump());
    }

    [Test]
    public async Task Each_such_member_is_counted_once()
    {
        var rows = R.Value.Recovery.Excluded.Where(x => x.Reason == Exclusions.InlineIl).ToList();

        await Assert.That(rows).IsEquivalentTo([new RecoveryExclusion(Exclusions.InlineIl, Exclusions.Member, 6)]);
    }

    [Test]
    public async Task A_type_that_only_shares_the_names_is_mutated()
    {
        await Assert.That(R.Value.Catalog.Where(m => m.DeclaringType == "Probe.Plain")).IsNotEmpty()
            .Because(R.Value.Dump());
    }

    [Test]
    [Arguments("Probe.Woven", 6)]
    [Arguments("Probe.Other", 0)]
    public async Task Only_members_of_the_types_a_filter_names_are_counted(string type, int members)
    {
        var r = Snippets.Rewrite(
            new Dictionary<string, string> { ["Api.cs"] = Api, ["Woven.cs"] = Weaved },
            typeFilter: t => t == type,
            scopeFiles: ["Woven.cs"]);

        await Assert.That(r.Recovery.Excluded.Where(x => x.Reason == Exclusions.InlineIl).Sum(x => x.Count))
            .IsEqualTo(members);
    }
}

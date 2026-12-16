namespace Rewriter.Tests;

/// <summary>
/// The catalog's <c>Owner</c> (ADR 0005): the member a mutant belongs to as a reader sees it, by its documentation id,
/// which a <c>--filter</c> member selector is matched against. A lambda or local function belongs to the member it is
/// written in, an initializer to its field or property, an accessor to its property. <c>MethodName</c> keeps its own
/// attribution, since the mutant handle and the run history key on it.
/// </summary>
public class OwnerTests
{
    private const string Source = """
        using System;
        namespace Probe;
        public sealed class Calc
        {
            private static readonly int Seed = 1 + 2;
            public int Bytes { get; } = 3 * 4;
            private long _n;
            public Calc(long n) { _n = n + 6; }
            public int Scale(int x)
            {
                int Local(int y) => y + 7;
                Func<int, int> f = z => z - 8;
                return Local(x) * f(x);
            }
            public int this[int i] => i + 9;
            public long Half { get => _n / 10; }
            public static Calc operator +(Calc a, Calc b) => new Calc(a._n - b._n);
            public T Pick<T>(T[] xs) => xs[xs.Length - 11];
            public sealed class Inner
            {
                public bool Small(int x) => x < 12;
            }
        }
        """;

    [Test]
    [Arguments("1 + 2", "F:Probe.Calc.Seed")]
    [Arguments("3 * 4", "P:Probe.Calc.Bytes")]
    [Arguments("n + 6", "M:Probe.Calc.#ctor(System.Int64)")]
    [Arguments("y + 7", "M:Probe.Calc.Scale(System.Int32)")]
    [Arguments("z - 8", "M:Probe.Calc.Scale(System.Int32)")]
    [Arguments("i + 9", "P:Probe.Calc.Item(System.Int32)")]
    [Arguments("_n / 10", "P:Probe.Calc.Half")]
    [Arguments("a._n - b._n", "M:Probe.Calc.op_Addition(Probe.Calc,Probe.Calc)")]
    [Arguments("xs.Length - 11", "M:Probe.Calc.Pick``1(``0[])")]
    [Arguments("x < 12", "M:Probe.Calc.Inner.Small(System.Int32)")]
    public async Task A_mutant_belongs_to_the_member_a_reader_sees_it_in(string code, string owner)
    {
        var r = Snippets.Rewrite(Source);
        var line = Source.Split('\n').Select((l, i) => (Line: i + 1, Text: l)).Single(l => l.Text.Contains(code)).Line;

        var owners = r.Catalog.Where(m => m.StartLine == line).Select(m => m.Owner).Distinct().ToList();
        await Assert.That(owners).IsNotEmpty().Because(r.Dump());
        await Assert.That(owners.All(o => o == owner)).IsTrue()
            .Because($"line {line}: {string.Join(", ", owners)}\n{r.Dump()}");
    }

    [Test]
    public async Task MethodName_keeps_its_own_attribution()
    {
        var r = Snippets.Rewrite(Source);

        // The static field initializer runs during type initialization, so it is still routed as the .cctor's.
        await Assert.That(r.Catalog.Where(m => m.Owner == "F:Probe.Calc.Seed").Select(m => m.MethodName).Distinct())
            .IsEquivalentTo(new[] { ".cctor" }).Because(r.Dump());
    }

    private const string Extensions = """
        namespace Probe;
        public static class ExtHost
        {
            extension(int self)
            {
                public int Plus(int y) => self + y;
            }
        }
        """;

    [Test]
    public async Task An_extension_block_member_is_its_static_class_s_method()
    {
        // A filter naming it reaches the block, and the mutant's owner is the method the class declares.
        var r = Snippets.Rewrite(Extensions, typeFilter: Mutato.TypeFilter.For("Probe.ExtHost.Plus"));

        await Assert.That(r.Catalog.Select(m => m.Owner).Distinct())
            .IsEquivalentTo(new[] { "M:Probe.ExtHost.Plus(System.Int32,System.Int32)" }).Because(r.Dump());
        var files = r.Pristine.SyntaxTrees.Select(t => t.FilePath).Where(f => f.EndsWith("Snippet.cs")).ToList();
        await Assert.That(Mutato.Declarations.MembersIn(r.Pristine, files, Mutato.TypeFilter.For("Probe.ExtHost.Plus")))
            .Contains("M:Probe.ExtHost.Plus(System.Int32,System.Int32)");
    }
}

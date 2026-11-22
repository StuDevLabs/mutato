namespace Rewriter.Tests;

/// <summary>
/// The catalog's <c>Member</c>: a hash of the code of the member a mutant sits in. The run history reuses a
/// verdict only while it is unchanged, because an edit elsewhere in a mutant's own method can decide whether a
/// test notices it even though the mutant's own lines (its history key) are untouched.
/// </summary>
public class MemberHashTests
{
    private const string V1 = """
        namespace Probe;
        public sealed class Calc
        {
            public int Scale(int x)
            {
                var k = 2;
                return x * k + 1;
            }

            public bool Small(int x) => x < 10;
        }
        """;

    private static IReadOnlyList<string?> Hashes(Rewritten r, string method) =>
        r.In(method).Select(m => m.Member).Distinct().ToList();

    [Test]
    public async Task Every_mutant_in_a_member_shares_its_hash_and_other_members_differ()
    {
        var r = Snippets.Rewrite(V1);
        var scale = Hashes(r, "Scale");
        var small = Hashes(r, "Small");
        await Assert.That(r.In("Scale").Count()).IsGreaterThan(1).Because(r.Dump());
        await Assert.That(scale).HasSingleItem().Because(r.Dump());
        await Assert.That(small).HasSingleItem().Because(r.Dump());
        await Assert.That(scale[0]).IsNotNull();
        await Assert.That(scale[0]).IsNotEqualTo(small[0]);
    }

    [Test]
    public async Task An_edit_elsewhere_in_the_member_changes_it_and_an_edit_in_another_member_does_not()
    {
        var before = Snippets.Rewrite(V1);
        var inScale = Snippets.Rewrite(V1.Replace("var k = 2;", "var k = 3;"));
        var inSmall = Snippets.Rewrite(V1.Replace("x < 10", "x < 11"));

        await Assert.That(Hashes(inScale, "Scale")[0]).IsNotEqualTo(Hashes(before, "Scale")[0]);
        await Assert.That(Hashes(inScale, "Small")[0]).IsEqualTo(Hashes(before, "Small")[0]);
        await Assert.That(Hashes(inSmall, "Scale")[0]).IsEqualTo(Hashes(before, "Scale")[0]);
    }

    [Test]
    public async Task Comments_and_layout_do_not_count()
    {
        var before = Snippets.Rewrite(V1);
        var after = Snippets.Rewrite(V1.Replace("var k = 2;", "// the factor\n        var  k =\n 2;"));
        await Assert.That(Hashes(after, "Scale")[0]).IsEqualTo(Hashes(before, "Scale")[0]);
    }

    [Test]
    public async Task Lambdas_and_local_functions_take_their_members_hash()
    {
        var r = Snippets.Rewrite("""
            using System.Linq;
            namespace Probe;
            public sealed class Calc
            {
                public int Sum(int[] xs)
                {
                    int Twice(int v) => v * 2;
                    return xs.Where(x => x > 0).Sum(Twice) + 1;
                }
            }
            """);
        var rows = r.In("Sum").ToList();
        await Assert.That(rows.Count(m => m.LineText.Contains("Twice(int v)"))).IsGreaterThan(0).Because(r.Dump());
        await Assert.That(rows.Count(m => m.LineText.Contains("x > 0"))).IsGreaterThan(0).Because(r.Dump());
        await Assert.That(Hashes(r, "Sum")).HasSingleItem().Because(r.Dump());
    }
}

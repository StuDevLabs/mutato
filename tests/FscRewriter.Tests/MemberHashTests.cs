namespace FscRewriter.Tests;

/// <summary>
/// The catalog's <c>Member</c> on the F# front-end: a hash of the outermost binding a mutant sits in, which the
/// run history requires unchanged before it reuses a verdict (see the C# front-end's MemberHashTests).
/// </summary>
public class MemberHashTests
{
    private const string V1 = """
        namespace Probe

        module Calc =
            let scale (x: int) =
                let twice v = v * 2
                twice x + 1

            let small (x: int) = x < 10
        """;

    private static List<string?> Hashes(Catalogued r, params string[] methods) =>
        r.Catalog.Where(m => methods.Contains(m.MethodName)).Select(m => m.Member).Distinct().ToList();

    [Test]
    public async Task A_local_function_shares_its_outer_bindings_hash_and_other_bindings_differ()
    {
        var r = Snippets.Collect(V1);
        var scale = Hashes(r, "scale", "twice");
        var small = Hashes(r, "small");
        await Assert.That(r.Catalog.Any(m => m.MethodName == "twice")).IsTrue().Because(r.Dump());
        await Assert.That(scale).HasSingleItem().Because(r.Dump());
        await Assert.That(small).HasSingleItem().Because(r.Dump());
        await Assert.That(scale[0]).IsNotNull();
        await Assert.That(scale[0]).IsNotEqualTo(small[0]);
    }

    [Test]
    public async Task An_edit_elsewhere_in_the_binding_changes_it_and_an_edit_in_another_binding_does_not()
    {
        var before = Snippets.Collect(V1);
        var inScale = Snippets.Collect(V1.Replace("twice x + 1", "twice x + 2"));
        var inSmall = Snippets.Collect(V1.Replace("x < 10", "x < 11"));

        await Assert.That(Hashes(inScale, "twice")[0]).IsNotEqualTo(Hashes(before, "twice")[0]);
        await Assert.That(Hashes(inScale, "small")[0]).IsEqualTo(Hashes(before, "small")[0]);
        await Assert.That(Hashes(inSmall, "scale", "twice")[0]).IsEqualTo(Hashes(before, "scale", "twice")[0]);
    }
}

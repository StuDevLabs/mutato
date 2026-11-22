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

    [Test]
    public async Task A_comment_does_not_count_but_layout_does()
    {
        var before = Snippets.Collect(V1);
        var commented = Snippets.Collect(V1
            .Replace("twice x + 1", "twice x + 1 // the offset")
            .Replace("let twice v = v * 2", "let twice v = (* doubled *) v * 2"));
        // Layout is syntax in F#, so it is part of the code: the same tokens on two lines are a different member.
        var reflowed = Snippets.Collect(V1.Replace("twice x + 1", "twice x\n            + 1"));

        await Assert.That(Hashes(commented, "scale", "twice")).HasSingleItem().Because(commented.Dump());
        await Assert.That(Hashes(commented, "scale", "twice")[0]).IsEqualTo(Hashes(before, "scale", "twice")[0]);
        await Assert.That(Hashes(reflowed, "twice")[0]).IsNotEqualTo(Hashes(before, "twice")[0]);
    }

    [Test]
    public async Task A_literal_counts_exactly_and_a_comment_never_joins_the_tokens_beside_it()
    {
        // Spacing between tokens doesn't count, but spacing inside a string literal is its value.
        const string literal = """
            namespace Probe

            module Calc =
                let greet (x: int) = if x > 0 then "a  b" else "c"
            """;
        var spaced = Snippets.Collect(literal);
        var closed = Snippets.Collect(literal.Replace("\"a  b\"", "\"a b\""));
        await Assert.That(Hashes(closed, "greet")[0]).IsNotEqualTo(Hashes(spaced, "greet")[0]).Because(spaced.Dump());

        // `g(*c*)x` is the two tokens `g x`, never the one `gx`.
        const string commented = """
            namespace Probe

            module Calc =
                let apply (g: int -> int) (x: int) = g(*c*)x + 1
            """;
        var apart = Snippets.Collect(commented);
        var joined = Snippets.Collect(commented.Replace("g(*c*)x", "gx"));
        await Assert.That(Hashes(joined, "apply")[0]).IsNotEqualTo(Hashes(apart, "apply")[0]).Because(apart.Dump());
    }

    [Test]
    public async Task Whether_tokens_touch_counts_but_how_far_apart_they_are_does_not()
    {
        // `a -b` applies `a` to `-b`; `a - b` subtracts. The amount of spacing parses the same.
        const string v1 = """
            namespace Probe

            module Calc =
                let f (a: int) (b: int) = (a - b) * 2
            """;
        var spaced = Snippets.Collect(v1);
        var touching = Snippets.Collect(v1.Replace("a - b", "a -b"));
        var wider = Snippets.Collect(v1.Replace("a - b", "a   -   b"));

        await Assert.That(Hashes(touching, "f")[0]).IsNotEqualTo(Hashes(spaced, "f")[0]).Because(spaced.Dump());
        await Assert.That(Hashes(wider, "f")[0]).IsEqualTo(Hashes(spaced, "f")[0]).Because(wider.Dump());
    }

    [Test]
    public async Task A_member_val_bounds_the_hash_of_the_local_functions_in_its_initializer()
    {
        // `member val` is no SynBinding, but it is the member: an edit to the rest of its initializer must move
        // the hash of the local function inside it.
        const string v1 = """
            namespace Probe

            type Box() =
                member val Value =
                    let twice v = v * 2
                    (twice 2 - 4) * 1 with get, set

                member _.Small(x: int) = x < 10
            """;
        var before = Snippets.Collect(v1);
        var edited = Snippets.Collect(v1.Replace("(twice 2 - 4) * 1", "(twice 2 - 4) * 3"));
        var unrelated = Snippets.Collect(v1.Replace("x < 10", "x < 11"));

        await Assert.That(before.Catalog.Any(m => m.MethodName == "twice")).IsTrue().Because(before.Dump());
        await Assert.That(Hashes(edited, "twice")[0]).IsNotEqualTo(Hashes(before, "twice")[0]);
        await Assert.That(Hashes(unrelated, "twice")[0]).IsEqualTo(Hashes(before, "twice")[0]);
    }

    [Test]
    public async Task A_tuple_pattern_binding_bounds_the_hash_of_the_local_functions_inside_it()
    {
        // `let (f, unused) = …` has no name to attribute MethodName to, but it is still the member: an edit to
        // the lambda beside `twice` must move `twice`'s hash.
        const string v1 = """
            namespace Probe

            module Calc =
                let (f, unused) =
                    let twice v = v * 2
                    ((fun x -> (twice x - 4) * 1), 0)

                let small (x: int) = x < 10
            """;
        var before = Snippets.Collect(v1);
        var edited = Snippets.Collect(v1.Replace(") * 1)", ") * 3)"));
        var unrelated = Snippets.Collect(v1.Replace("x < 10", "x < 11"));

        await Assert.That(before.Catalog.Any(m => m.MethodName == "twice")).IsTrue().Because(before.Dump());
        await Assert.That(Hashes(edited, "twice")[0]).IsNotEqualTo(Hashes(before, "twice")[0]);
        await Assert.That(Hashes(unrelated, "twice")[0]).IsEqualTo(Hashes(before, "twice")[0]);
    }
}

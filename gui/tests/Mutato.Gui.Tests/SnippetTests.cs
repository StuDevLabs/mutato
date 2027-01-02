using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

public sealed class SnippetTests
{
    /// <summary><c>if (a &amp;&amp; b)</c> with a mutant on <c>a</c>, two on <c>a &amp;&amp; b</c>, and one on the whole
    /// statement, which goes on to the next line.</summary>
    private static RunModel Nested()
    {
        var model = new RunModel();
        model.Apply(Feed.Parse(
            """{"ev":"catalog","ms":0,"files":[{"path":"A.cs","text":"if (a && b)\n    x();\n"}],"mutants":[{"id":1,"file":0,"span":[1,5,1,6]},{"id":2,"file":0,"span":[1,5,1,11]},{"id":3,"file":0,"span":[1,5,1,11]},{"id":4,"file":0,"span":[1,1,2,9]}]}""")!.Value);
        return model;
    }

    private static long[] Ids(Snippet snippet) => [.. snippet.Mutants.Select(static m => m.Id)];

    [Test]
    public async Task A_line_is_cut_where_its_mutants_change_innermost_first()
    {
        var file = Nested().Files[0];
        var first = Snippet.On(file, 1);
        await Assert.That(first.Select(static s => (s.Start, s.End))).IsEquivalentTo([
            (0, 4),
            (4, 5),
            (5, 10),
            (10, 11)
        ]);
        await Assert.That(Ids(first[1])).IsEquivalentTo([1L, 2, 3, 4]);
        await Assert.That(Ids(first[2])).IsEquivalentTo([2L, 3, 4]);
        var second = Snippet.On(file, 2);
        await Assert.That(second.Select(static s => (s.Start, s.End))).IsEquivalentTo([(4, 8)]);
        await Assert.That(Ids(second[0])).IsEquivalentTo([4L]);
    }

    [Test]
    public async Task Clicking_steps_out_span_by_span_and_then_closes()
    {
        var snippet = Snippet.On(Nested().Files[0], 1)[1];
        List<long?> steps = [];
        Mutant? selected = null;
        for (var i = 0; i < 4; i++)
        {
            selected = snippet.Step(selected);
            steps.Add(selected?.Id);
        }
        await Assert.That(steps).IsEquivalentTo([1L, 2L, 4L, (long?)null]);
    }

    [Test]
    public async Task A_survivor_shows_over_the_others_on_its_span()
    {
        var model = Nested();
        model.Apply(Feed.Parse(
            """{"ev":"verdicts","ms":1,"mutants":[{"id":1,"status":"killed"},{"id":2,"status":"survived"},{"id":3,"status":"killed"}]}""")!.Value);
        var snippets = Snippet.On(model.Files[0], 1);
        await Assert.That(snippets[1].Shown.Id).IsEqualTo(1);
        await Assert.That(snippets[2].Shown.Id).IsEqualTo(2);
    }
}

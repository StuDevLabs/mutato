namespace Mutato.Gui.Model;

/// <summary>A stretch of one line that the same mutants cover.</summary>
/// <param name="Mutants">Innermost span first: the smallest change around these characters leads.</param>
public sealed record Snippet(int Start, int End, IReadOnlyList<Mutant> Mutants)
{
    /// <summary>The mutant whose status the stretch shows: of those on the innermost span, one that survived if any
    /// did.</summary>
    public Mutant Shown
    {
        get
        {
            var innermost = Mutants[0].Span;
            var shown = Mutants[0];
            foreach (var mutant in Mutants)
            {
                if (mutant.Span != innermost)
                {
                    break;
                }
                if (mutant is { Status: MutantStatus.Survived, Running: null })
                {
                    return mutant;
                }
                shown = mutant;
            }
            return shown;
        }
    }

    /// <summary>
    /// Line <paramref name="line"/> of <paramref name="file"/> cut where the mutants covering it change, so that nested
    /// spans (<c>a</c> inside <c>a &amp;&amp; b</c>) are separate things to click. Unmutated stretches are left out.
    /// </summary>
    public static IReadOnlyList<Snippet> On(SourceFile file, int line)
    {
        List<(int Start, int End, Mutant Mutant)> here = [];
        foreach (var mutant in file.MutantsOver(line))
        {
            if (mutant.Span is { } span && file.SpanOnLine(span, line) is { } place)
            {
                here.Add((place.Start, place.End, mutant));
            }
        }
        if (here.Count == 0)
        {
            return [];
        }

        // Fewest lines first, then the shortest here, then, between spans with the same lines that both cover this one
        // whole, the one that starts later and ends sooner.
        Mutant[] Covering(int start, int end) =>
        [
            .. here.Where(h => h.Start <= start && end <= h.End)
                .OrderBy(static h => h.Mutant.Span!.Value.EndLine - h.Mutant.Span.Value.StartLine)
                .ThenBy(static h => h.End - h.Start)
                .ThenByDescending(static h => h.Mutant.Span!.Value.StartColumn)
                .ThenBy(static h => h.Mutant.Span!.Value.EndColumn)
                .ThenBy(static h => h.Mutant.FirstLine)
                .ThenBy(static h => h.Mutant.Id)
                .Select(static h => h.Mutant),
        ];

        int[] cuts = [.. here.SelectMany(static h => (int[])[h.Start, h.End]).Distinct().Order()];
        var snippets = new List<Snippet>();
        for (var i = 0; i + 1 < cuts.Length; i++)
        {
            if (Covering(cuts[i], cuts[i + 1]) is { Length: > 0 } mutants)
            {
                snippets.Add(new Snippet(cuts[i], cuts[i + 1], mutants));
            }
        }
        return snippets;
    }

    /// <summary>
    /// What a click here selects next: the innermost span's first mutant; then, with one of this stretch's spans
    /// already open, the span around it; and after the outermost, nothing.
    /// </summary>
    public Mutant? Step(Mutant? selected)
    {
        var last = -1;
        for (var i = 0; i < Mutants.Count; i++)
        {
            if (selected is not null && selected.File == Mutants[i].File && Mutants[i].Span == selected.Span)
            {
                last = i;
            }
        }
        return last + 1 < Mutants.Count ? Mutants[last + 1] : null;
    }
}

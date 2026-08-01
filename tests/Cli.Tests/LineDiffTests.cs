using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The --since content diff. The contract under test: Ranges returns the NEW-side lines
/// that were added or modified (1-based, inclusive, ascending, merged), deletion-only
/// edits return nothing, and line splitting is CRLF-insensitive so an autocrlf worktree
/// never reads as a whole-file change against its LF-normalized blob.
/// </summary>
public class LineDiffTests
{
    static string[] L(params string[] lines) => lines;

    static List<LineRange> Diff(string[] a, string[] b) => LineDiff.Ranges(a, b);

    [Test]
    public async Task Identical_files_produce_no_ranges()
    {
        await Assert.That(Diff(L("a", "b", "c"), L("a", "b", "c"))).IsEmpty();
    }

    [Test]
    public async Task Single_modified_line()
    {
        var r = Diff(L("a", "b", "c"), L("a", "B", "c"));
        await Assert.That(r).IsEquivalentTo([new LineRange(2, 2)]);
    }

    [Test]
    public async Task Insertion_in_the_middle()
    {
        var r = Diff(L("a", "c"), L("a", "b1", "b2", "c"));
        await Assert.That(r).IsEquivalentTo([new LineRange(2, 3)]);
    }

    [Test]
    public async Task Deletion_only_produces_no_ranges()
    {
        await Assert.That(Diff(L("a", "b", "c"), L("a", "c"))).IsEmpty();
    }

    [Test]
    public async Task Replacement_of_unequal_size()
    {
        // 1 line replaced by 3: all 3 new lines are in scope.
        var r = Diff(L("a", "x", "z"), L("a", "p", "q", "r", "z"));
        await Assert.That(r).IsEquivalentTo([new LineRange(2, 4)]);
    }

    [Test]
    public async Task Two_separate_edits_yield_two_ranges()
    {
        var r = Diff(
            L("a", "b", "c", "d", "e", "f", "g"),
            L("a", "B", "c", "d", "e", "F", "g"));
        await Assert.That(r).IsEquivalentTo([new LineRange(2, 2), new LineRange(6, 6)]);
    }

    [Test]
    public async Task Edit_at_file_start_and_end()
    {
        var r = Diff(L("a", "b", "c"), L("A", "b", "C"));
        await Assert.That(r).IsEquivalentTo([new LineRange(1, 1), new LineRange(3, 3)]);
    }

    [Test]
    public async Task Append_at_end_of_file()
    {
        var r = Diff(L("a", "b"), L("a", "b", "c", "d"));
        await Assert.That(r).IsEquivalentTo([new LineRange(3, 4)]);
    }

    [Test]
    public async Task Empty_base_marks_whole_new_file()
    {
        var r = Diff([], L("a", "b"));
        await Assert.That(r).IsEquivalentTo([new LineRange(1, 2)]);
    }

    [Test]
    public async Task Empty_new_side_produces_no_ranges()
    {
        await Assert.That(Diff(L("a", "b"), [])).IsEmpty();
    }

    [Test]
    public async Task Crlf_only_difference_is_not_a_change()
    {
        var a = LineDiff.SplitLines("a\nb\nc\n");
        var b = LineDiff.SplitLines("a\r\nb\r\nc\r\n");
        await Assert.That(Diff(a, b)).IsEmpty();
    }

    [Test]
    public async Task Missing_final_newline_is_not_a_change()
    {
        var a = LineDiff.SplitLines("a\nb\n");
        var b = LineDiff.SplitLines("a\nb");
        await Assert.That(Diff(a, b)).IsEmpty();
    }

    [Test]
    public async Task Split_preserves_interior_blank_lines()
    {
        var lines = LineDiff.SplitLines("a\n\nb\n");
        await Assert.That(lines).IsEquivalentTo(["a", "", "b"]);
    }

    [Test]
    public async Task Duplicate_line_content_still_localizes_the_edit()
    {
        // Classic diff trap: many identical lines ("}" in C#). The edit must not smear.
        var r = Diff(
            L("{", "x", "}", "{", "y", "}"),
            L("{", "x", "}", "{", "Y", "}"));
        await Assert.That(r).IsEquivalentTo([new LineRange(5, 5)]);
    }

    [Test]
    public async Task Huge_diff_falls_back_to_whole_region_never_under_reports()
    {
        // Force the O(ND) budget to blow: two large files with nothing in common.
        var a = Enumerable.Range(0, 5000).Select(i => $"a{i}").ToArray();
        var b = Enumerable.Range(0, 5000).Select(i => $"b{i}").ToArray();
        var r = Diff(a, b);
        // Whatever the internal path, every new line must be covered (over-inclusion ok).
        await Assert.That(r.Count).IsEqualTo(1);
        await Assert.That(r[0]).IsEqualTo(new LineRange(1, 5000));
    }

    [Test]
    public async Task Randomized_diffs_cover_every_changed_line()
    {
        // Property check against a seeded corpus: any line whose content differs from the
        // base version at the same "identity" must be covered by a range. We verify the
        // weaker but sufficient invariant for --since: patching base with the reported
        // ranges' content reproduces the new file (no changed line escapes the ranges).
        var rng = new Random(42);
        for (var iter = 0; iter < 200; iter++)
        {
            var baseLines = Enumerable.Range(0, rng.Next(0, 40)).Select(_ => rng.Next(5).ToString()).ToArray();
            var newLines = baseLines.ToList();
            for (var edits = rng.Next(1, 5); edits > 0; edits--)
            {
                switch (rng.Next(3))
                {
                    case 0 when newLines.Count > 0:                       // modify
                        newLines[rng.Next(newLines.Count)] = "M" + rng.Next(100);
                        break;
                    case 1:                                               // insert
                        newLines.Insert(rng.Next(newLines.Count + 1), "I" + rng.Next(100));
                        break;
                    case 2 when newLines.Count > 0:                       // delete
                        newLines.RemoveAt(rng.Next(newLines.Count));
                        break;
                }
            }

            var ranges = Diff(baseLines, [.. newLines]);
            // Invariant: outside the reported ranges, the new file must be reconstructible
            // from base lines in order — i.e. unreported lines are genuinely unchanged.
            var covered = new bool[newLines.Count];
            foreach (var r in ranges)
            {
                for (var i = r.Start; i <= Math.Min(r.End, newLines.Count); i++)
                {
                    covered[i - 1] = true;
                }
            }

            var uncoveredNew = newLines.Where((_, i) => !covered[i]).ToList();
            // The uncovered lines must appear in base in the same order (subsequence).
            var bi = 0;
            foreach (var line in uncoveredNew)
            {
                while (bi < baseLines.Length && baseLines[bi] != line)
                {
                    bi++;
                }

                await Assert.That(bi < baseLines.Length)
                    .IsTrue()
                    .Because($"iter {iter}: line '{line}' not covered by any range yet absent from base");
                bi++;
            }
        }
    }
}

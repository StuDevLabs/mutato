namespace Mutato.Cli;

/// <summary>Inclusive 1-based line range on the NEW (worktree) side of a diff.</summary>
public readonly record struct LineRange(int Start, int End);

// Myers line diff for --since: given a file's content at the merge-base and in the
// worktree, produce the NEW-side line ranges that were added or modified. Deletion-only
// edits contribute no range — a mutant sitting NEAR deleted lines is not "changed code".
// Only ranges are computed (never a patch), so this stays a few hundred lines of pure code
// instead of a dependency.
public static class LineDiff
{
    // Both sides are split with the same rule: '\n' separators, one trailing '\r' trimmed
    // per line. That makes the diff CRLF-insensitive, so an autocrlf worktree diffed
    // against an LF-normalized blob does not report every line as changed.
    public static string[] SplitLines(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].EndsWith('\r'))
            {
                lines[i] = lines[i][..^1];
            }
        }

        // "a\nb\n" and "a\nb" are the same two lines; the split's trailing empty element
        // would otherwise make a final-newline change look like an edit.
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>New-side changed ranges (1-based, inclusive, ascending, non-overlapping).
    /// Empty when the sides are line-identical.</summary>
    public static List<LineRange> Ranges(string[] baseLines, string[] newLines)
    {
        // Trim the common prefix/suffix first — the interesting region of a source edit is
        // almost always a small middle window, and it bounds the O(ND) work below.
        var prefix = 0;
        var maxPrefix = Math.Min(baseLines.Length, newLines.Length);
        while (prefix < maxPrefix && baseLines[prefix] == newLines[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        var maxSuffix = Math.Min(baseLines.Length, newLines.Length) - prefix;
        while (suffix < maxSuffix && baseLines[^(suffix + 1)] == newLines[^(suffix + 1)])
        {
            suffix++;
        }

        var a = baseLines.AsSpan(prefix, baseLines.Length - prefix - suffix);
        var b = newLines.AsSpan(prefix, newLines.Length - prefix - suffix);
        if (b.Length == 0)
        {
            return [];                                       // identical, or deletion-only
        }

        if (a.Length == 0)
        {
            return [new LineRange(prefix + 1, prefix + b.Length)];   // pure insertion
        }

        var inserted = MyersInsertedLines(a, b);
        if (inserted is null)
        {
            // Diff too large for the budget — treat the whole middle as changed. Strictly
            // over-inclusive: --since must never silently EXCLUDE a changed mutant.
            return [new LineRange(prefix + 1, prefix + b.Length)];
        }

        var ranges = new List<LineRange>();
        foreach (var idx in inserted)                        // 0-based in b, ascending
        {
            var line = prefix + idx + 1;
            if (ranges.Count > 0 && ranges[^1].End == line - 1)
            {
                ranges[^1] = ranges[^1] with { End = line };
            }
            else
            {
                ranges.Add(new LineRange(line, line));
            }
        }

        return ranges;
    }

    // Classic Myers O(ND) shortest-edit-script with a full trace for backtracking. Returns
    // the 0-based b-indices that are insertions (modified lines surface as delete+insert
    // pairs, so the new-side lines are exactly what we want). Null when D exceeds the
    // budget — the caller falls back to whole-region. The trace costs O(D²) ints; with the
    // cap at 2048 that is ~16 MB transient worst-case, and real post-trim source edits are
    // orders of magnitude smaller.
    static List<int>? MyersInsertedLines(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        const int MaxD = 2048;
        var n = a.Length;
        var m = b.Length;
        var max = Math.Min(n + m, MaxD);
        var v = new int[2 * max + 1];                        // index k + max
        var trace = new List<int[]>();
        var found = -1;
        for (var d = 0; d <= max && found < 0; d++)
        {
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && v[max + k - 1] < v[max + k + 1])
                    ? v[max + k + 1]
                    : v[max + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[x] == b[y])
                {
                    x++;
                    y++;
                }

                v[max + k] = x;
                if (x >= n && y >= m)
                {
                    found = d;
                    break;
                }
            }

            trace.Add((int[])v.Clone());
        }

        if (found < 0)
        {
            return null;
        }

        var inserted = new List<int>();
        int cx = n, cy = m;
        for (var d = found; d > 0; d--)
        {
            var pv = trace[d - 1];
            var k = cx - cy;
            var prevK = k == -d || (k != d && pv[max + k - 1] < pv[max + k + 1]) ? k + 1 : k - 1;
            var prevX = pv[max + prevK];
            var prevY = prevX - prevK;
            while (cx > prevX && cy > prevY)                 // snake (matching lines)
            {
                cx--;
                cy--;
            }

            if (cx == prevX)
            {
                inserted.Add(prevY);                         // down-move: b[prevY] inserted
            }

            cx = prevX;
            cy = prevY;
        }

        inserted.Reverse();
        return inserted;
    }
}

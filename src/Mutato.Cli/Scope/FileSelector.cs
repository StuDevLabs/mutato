using System.Text.RegularExpressions;

namespace Mutato.Cli.Scope;

/// <summary>One <c>--files</c> entry (ADR 0005): a glob (<see cref="FileGlob"/>), and the lines it names in each file
/// the glob matches, <c>glob:START-END</c> or <c>glob:LINE</c>; no range names every line. Only a trailing
/// <c>:digits</c> or <c>:digits-digits</c> is a range, so a glob never needs escaping for it.</summary>
internal readonly partial record struct FileSelector(string Entry, string Glob, int From, int To)
{
    public bool HasRange => From > 1 || To < int.MaxValue;

    public static FileSelector Parse(string entry)
    {
        var m = RangeSuffix().Match(entry);
        if (!m.Success || m.Groups["glob"].Value.Length == 0)
        {
            return new FileSelector(entry, entry, 1, int.MaxValue);
        }
        var from = ParseLine(m.Groups["from"].Value);
        var to = m.Groups["to"].Success ? ParseLine(m.Groups["to"].Value) : from;
        return new FileSelector(entry, m.Groups["glob"].Value, from, to);
    }

    static int ParseLine(string digits) => int.TryParse(digits, out var n) ? n : int.MaxValue;

    /// <summary>A comma-separated <c>--files</c> value as its entries.</summary>
    public static IReadOnlyList<FileSelector> Split(string? csv) => [.. FileGlob.Split(csv).Select(Parse)];

    /// <summary>The globs of a <c>--files</c> value with their ranges taken off, for the compiler front-ends, which
    /// narrow a compile by file only: a range changes nothing they do, so it is kept out of the instrument-cache stamp
    /// too. Null when there are none.</summary>
    public static string? Globs(string? csv) =>
        Split(csv).Select(s => s.Glob).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } globs
            ? string.Join(',', globs)
            : null;

    /// <summary>What is wrong with an entry's range, or null when it has none or it reads as a range.</summary>
    public string? Problem() =>
        !HasRange ? null
            : From < 1 ? $"--files entry '{Entry}': lines count from 1"
                : To < From ? $"--files entry '{Entry}': the range ends before it starts"
                    : null;

    public bool Matches(string path) => FileGlob.Matches(Glob, path);

    /// <summary>Does the entry take in a mutant in <paramref name="path"/> spanning these lines? A span that overlaps
    /// the range is in, as <c>--since</c> takes a span that overlaps a changed line.</summary>
    public bool Admits(string path, int startLine, int endLine) =>
        Matches(path) && startLine <= To && endLine >= From;

    /// <summary>Is a mutant in the scope of <paramref name="selectors"/> (any mutant, when there are none)?</summary>
    public static bool InScope(IReadOnlyList<FileSelector> selectors, string path, int startLine, int endLine) =>
        selectors.Count == 0 || selectors.Any(s => s.Admits(path, startLine, endLine));

    [GeneratedRegex(@"^(?<glob>.*):(?<from>\d+)(?:-(?<to>\d+))?$")]
    private static partial Regex RangeSuffix();
}

namespace Mutato.Gui.Model;

/// <summary>A source file of the catalog, or the bucket for mutants with no source mapping.</summary>
public sealed class SourceFile
{
    private readonly string[] _lines;
    private Tally _tally;
    private long _talliedVersion = -1;

    internal SourceFile(FileEntry entry)
    {
        Path = entry.Path.Replace('\\', '/');
        var slash = Path.LastIndexOf('/') + 1;
        Dir = Path[..slash];
        Name = Path[slash..];
        Lang = entry.Lang;
        var lines = entry.Text.Split('\n');
        // The newline that ends the last line starts no line of its own.
        var count = lines.Length > 1 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        _lines = [.. lines.Take(count).Select(static l => l.EndsWith('\r') ? l[..^1] : l)];
    }

    /// <summary>The unmapped bucket.</summary>
    internal SourceFile()
    {
        (Path, Dir, Name, Lang) = ("(unmapped)", "", "(unmapped)", "");
        _lines = [""];
        IsUnmapped = true;
    }

    /// <summary>Relative to the catalog root, <c>/</c>-separated.</summary>
    public string Path
    {
        get;
    }

    /// <summary>The folder up to and including its last <c>/</c>, less the part every file shares; "" at the root.
    /// </summary>
    public string Dir
    {
        get; internal set;
    }

    public string Name
    {
        get;
    }

    public string Lang
    {
        get;
    }

    public bool IsUnmapped
    {
        get;
    }

    /// <summary>Its place in <see cref="RunModel.Files"/>.</summary>
    public int Index
    {
        get; internal set;
    }

    /// <summary>Its mutants, in source order.</summary>
    public IReadOnlyList<Mutant> Mutants
    {
        get; private set;
    } = [];

    /// <summary>The most mutants any one line has: how wide the source view's gutter must be for every line's markers.
    /// </summary>
    public int WidestLine
    {
        get; private set;
    }

    /// <summary>Goes up whenever one of its mutants changes, so a view redraws only the files that did.</summary>
    public long Version
    {
        get; private set;
    }

    /// <summary>Its mutants' counts, the data mutants the score leaves out included.</summary>
    public Tally Tally
    {
        get
        {
            if (_talliedVersion != Version)
            {
                (_tally, _talliedVersion) = (Tally.Of(Mutants), Version);
            }
            return _tally;
        }
    }

    public int LineCount => _lines.Length;

    private Dictionary<int, List<Mutant>> ByLine
    {
        get;
    } = [];

    private Dictionary<int, List<Mutant>> OverLine
    {
        get;
    } = [];

    /// <summary>Line <paramref name="number"/> (1-based) without its newline, or "" past the end.</summary>
    public string Line(int number) => number >= 1 && number <= _lines.Length ? _lines[number - 1] : "";

    /// <summary>The mutants whose change starts on <paramref name="line"/>.</summary>
    public IReadOnlyList<Mutant> MutantsOn(int line) => ByLine.TryGetValue(line, out var found) ? found : [];

    /// <summary>The mutants whose change covers some of <paramref name="line"/>, wherever it starts.</summary>
    public IReadOnlyList<Mutant> MutantsOver(int line) => OverLine.TryGetValue(line, out var found) ? found : [];

    /// <summary>The characters of <paramref name="span"/> that fall on <paramref name="line"/>: from the start column
    /// on its first line, to the end column on its last, and the whole line past its indent in between. Null when none
    /// do.</summary>
    public (int Start, int End)? SpanOnLine(SourceSpan span, int line)
    {
        if (line < span.StartLine || line > span.EndLine)
        {
            return null;
        }
        var text = Line(line);
        var start = line == span.StartLine
            ? Math.Clamp(span.StartColumn - 1, 0, text.Length)
            : text.Length - text.AsSpan().TrimStart().Length;
        var end = line == span.EndLine ? Math.Clamp(span.EndColumn - 1, 0, text.Length) : text.Length;
        return end > start ? (start, end) : null;
    }

    internal void Touch() => Version++;

    internal void SetMutants(IEnumerable<Mutant> mutants)
    {
        Mutants = [
            .. mutants
                .OrderBy(static m => m.FirstLine)
                .ThenBy(static m => m.Span?.StartColumn ?? 0)
                .ThenBy(static m => m.Id)
        ];
        ByLine.Clear();
        OverLine.Clear();
        Touch();
        foreach (var mutant in Mutants)
        {
            Add(ByLine, mutant.FirstLine, mutant);
            // A span can't cover lines the file doesn't have, whatever it says.
            var last = Math.Min(mutant.Span?.EndLine ?? 0, LineCount);
            for (var line = Math.Max(1, mutant.FirstLine); line <= last; line++)
            {
                Add(OverLine, line, mutant);
            }
        }
        WidestLine = ByLine.Count == 0 ? 0 : ByLine.Values.Max(static l => l.Count);
    }

    private static void Add(Dictionary<int, List<Mutant>> lines, int line, Mutant mutant)
    {
        if (!lines.TryGetValue(line, out var mutants))
        {
            lines[line] = mutants = [];
        }
        mutants.Add(mutant);
    }

    /// <summary>The longest <c>/</c>-ended prefix every one of <paramref name="dirs"/> starts with.</summary>
    internal static string CommonDir(IEnumerable<string> dirs)
    {
        string? shared = null;
        foreach (var dir in dirs)
        {
            shared ??= dir;
            while (!dir.StartsWith(shared, StringComparison.Ordinal))
            {
                shared = shared[..(shared.AsSpan(0, shared.Length - 1).LastIndexOf('/') + 1)];
            }
        }
        return shared ?? "";
    }
}

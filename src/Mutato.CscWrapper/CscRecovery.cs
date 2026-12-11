using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Mutato;

/// <summary>
/// Recovery from a real csc that rejects what the backstop let through. The backstop judges an
/// in-process compilation, and anything that compilation lacks (a generator's output, an option
/// csc sees and it doesn't) can hide an error there that csc then reports. Each such error is
/// read back out of csc's output, pinned on the mutant whose schema holds it, as the backstop pins
/// its own, and that mutant is dropped, so the caller can write the sources again and recompile.
/// It costs those mutants, where the fail-open costs every mutant in the target.
/// <para>All or nothing: when any error is outside a rewritten file, or outside every mutant's schema,
/// nothing is dropped and the caller falls back to compiling the original sources.</para>
/// </summary>
static partial class CscRecovery
{
    /// <summary>How many times the caller recompiles after a drop before it gives up.</summary>
    public const int MaxRetries = 3;

    // csc's error line: `<path>(<line>,<col>): error <id>: <message>`, optionally with an end
    // position (`/errorendlocation`) after the start.
    [GeneratedRegex(@"^(?<path>.+?)\((?<line>\d+),(?<col>\d+)(?:,\d+,\d+)?\): error (?<id>\w+): (?<message>.*)$")]
    private static partial Regex ErrorLine();

    /// <summary>Drops the mutants <paramref name="output"/>'s errors point to. <paramref name="written"/> maps each
    /// rewritten source to the file csc compiled in its place, <paramref name="mutated"/> to its tree (pruned here),
    /// and <paramref name="pristine"/> to its original tree. Returns how many mutants went; 0 when an error couldn't
    /// be pinned, and then nothing changed.</summary>
    public static int DropRejected(string output, IReadOnlyDictionary<string, string> written,
        Dictionary<string, SyntaxTree> mutated, IReadOnlyDictionary<string, SyntaxTree> pristine,
        List<CatalogMutant> catalog, RecoveryLedger? ledger, string baseDir, Action<string> log)
    {
        var source = written.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        var reparsed = new Dictionary<string, SyntaxTree?>(StringComparer.OrdinalIgnoreCase);
        var badIds = new Dictionary<int, string>();
        var errors = 0;
        foreach (var raw in output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains(": error ")))
        {
            errors++;
            if (Pin(raw) is not { } pinned)
            {
                log($"[csc-mutato] csc error pins no mutant: {raw}");
                return 0;
            }

            foreach (var id in pinned.Ids)
            {
                badIds.TryAdd(id, pinned.Diagnostic);
            }
        }

        if (errors == 0 || !catalog.Any(m => badIds.ContainsKey(m.Id)))
        {
            return 0;
        }

        var dropped = Backstop.Drop(badIds, "csc", mutated, catalog, ledger);
        log(
            $"[csc-mutato] csc rejected {dropped} mutant(s) the backstop passed: {string.Join(", ", badIds.Keys.Order())}");
        return dropped;

        // The mutants one error line blames, and the error as csc would print it at the original source line.
        (HashSet<int> Ids, string Diagnostic)? Pin(string raw)
        {
            var m = ErrorLine().Match(raw);
            if (!m.Success
                || !source.TryGetValue(Path.GetFullPath(m.Groups["path"].Value, baseDir), out var file)
                || !mutated.TryGetValue(file, out var tree))
            {
                return null;
            }

            // Pinned on a fresh parse of the text csc read, as the backstop pins on its own re-parse. Not
            // in a file with #line directives: csc's line numbers there are the mapped ones, not the text's.
            if (!reparsed.TryGetValue(file, out var read))
            {
                read = CSharpSyntaxTree.ParseText(tree.ToString(), (CSharpParseOptions)tree.Options, file);
                if (read.GetRoot().DescendantTrivia().Any(t =>
                        t.IsKind(SyntaxKind.LineDirectiveTrivia) || t.IsKind(SyntaxKind.LineSpanDirectiveTrivia)))
                {
                    read = null;
                }

                reparsed[file] = read;
            }

            if (read is null)
            {
                return null;
            }

            var lines = read.GetText().Lines;
            var line = int.Parse(m.Groups["line"].Value) - 1;
            if (line < 0 || line >= lines.Count)
            {
                return null;
            }

            var at = Math.Min(lines[line].Start + Math.Max(int.Parse(m.Groups["col"].Value) - 1, 0), lines[line].End);
            if (!Backstop.TryAttribute(Location.Create(read, new TextSpan(at, 0)), out var ids, memberOnly: true))
            {
                return null;
            }

            var where = pristine.TryGetValue(file, out var original)
                && new OriginalPositions(original).Map(read.GetRoot(), at) is { } mapped
                ? original.GetLineSpan(new TextSpan(mapped, 0)).StartLinePosition
                : new LinePosition(line, at - lines[line].Start);
            return (ids,
                $"{file}({where.Line + 1},{where.Character + 1}): error {m.Groups["id"].Value}: {m.Groups["message"].Value}");
        }
    }
}

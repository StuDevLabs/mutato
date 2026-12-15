using System.Globalization;
using Mutato.Cli.Model;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>
/// The surviving mutants as GitHub Actions warning annotations, written to standard output as workflow commands, one
/// for each line with any: a pull request's Files changed tab shows each beside its line, and the run's page lists
/// them. GitHub shows ten warnings a step, so a run with survivors on more lines annotates the first ten and says in a
/// notice where the rest are.
/// </summary>
internal static class SurvivorAnnotations
{
    public const int MaxWarnings = 10;
    private const int CodeChars = 80;

    /// <summary>The workflow commands, in the order the job summary lists the survivors.</summary>
    public static IReadOnlyList<string> Commands(RunOutcome outcome, GitHubActionsRun gh)
    {
        var lines = outcome.Survivors
            .Where(m => m.Source is not null)
            .Select(m => (Mutant: m, Path: gh.RepoPath(m.Source!.File)))
            .Where(x => x.Path is not null)
            .GroupBy(x => (Path: x.Path!, x.Mutant.Source!.StartLine))
            .OrderBy(g => g.Key.Path, StringComparer.Ordinal)
            .ThenBy(g => g.Key.StartLine)
            .ToList();

        var commands = new List<string>();
        foreach (var line in lines.Take(MaxWarnings))
        {
            var mutants = line.Select(x => x.Mutant).OrderBy(m => m.Source!.StartColumn).ThenBy(m => m.Id).ToList();
            var title = mutants.Count == 1 ? "Surviving mutant" : $"{N(mutants.Count)} surviving mutants";
            var message = string.Join('\n', mutants.Select(m => $"{Change(m)} ({m.Operator})"))
                + (mutants.Count == 1
                    ? "\nNo test failed with this change."
                    : "\nNo test failed with any of these changes.");
            commands.Add(
                $"::warning file={Property(line.Key.Path)},line={line.Key.StartLine.ToString(CultureInfo.InvariantCulture)},title={Property(title)}::{Data(message)}");
        }

        if (lines.Count > MaxWarnings)
        {
            var rest = lines.Count - MaxWarnings;
            commands.Add(
                $"::notice title=Mutato::{Data($"{N(rest)} more line{(rest == 1 ? "" : "s")} with surviving mutants: see the job summary and the HTML report.")}");
        }

        return commands;
    }

    /// <summary>The mutated code as the rewriter replaced it, or the operator's symbol where the span runs over a line.
    /// </summary>
    private static string Change(Mutant m)
    {
        if (m.Source is { StartLine: var start, EndLine: var end } src && start == end && m.Replacement is { } after)
        {
            var before = Code(src.SpanText);
            return after.Trim().Length == 0 ? $"{before} removed" : $"{before} → {Code(after)}";
        }

        return m.Symbol;
    }

    private static string Code(string text)
    {
        var flat = string.Join(' ', text.Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return flat.Length > CodeChars ? flat[..(CodeChars - 1)] + "…" : flat;
    }

    /// <summary>A command's message, with the characters the runner reads as the end of the command escaped.</summary>
    internal static string Data(string text) => text
        .Replace("%", "%25", StringComparison.Ordinal)
        .Replace("\r", "%0D", StringComparison.Ordinal)
        .Replace("\n", "%0A", StringComparison.Ordinal);

    /// <summary>A command's property value, which also ends at a comma or a colon.</summary>
    private static string Property(string text) => Data(text)
        .Replace(":", "%3A", StringComparison.Ordinal)
        .Replace(",", "%2C", StringComparison.Ordinal);

    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
}

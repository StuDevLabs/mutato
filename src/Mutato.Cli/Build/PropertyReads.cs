using System.Collections.Concurrent;
using Mutato.Cli.Infra;

namespace Mutato.Cli.Build;

/// <summary>One evaluation's read of some properties: whether it succeeded, the values, and what MSBuild said.</summary>
internal readonly record struct PropertyRead(bool Ok, string[]? Values, int ExitCode, string Stdout, string Stderr);

/// <summary>A project's frameworks as MSBuild declares them, or why it couldn't say.</summary>
internal sealed record TfmRead(bool Evaluated, string[] Tfms, int ExitCode, string Stdout, string Stderr);

/// <summary>
/// The run's MSBuild property reads over <paramref name="evaluate"/>, one evaluation each (about a second apiece): a
/// project's frameworks once for the whole run, a single-framework project's other properties in the evaluation that
/// found its framework, and reads started ahead, all at once, for the caller to take in its own order. A read that
/// fails ahead fails when it is taken, so the run stops on the same read, with the same words, as it would reading in
/// turn.
/// </summary>
internal sealed class PropertyReads(Func<string, string?, string[], PropertyRead> evaluate)
{
    public static readonly string[] TfmProps = ["TargetFramework", "TargetFrameworks"];

    // Once per project for the whole run: a run of several suites reads each suite's TFMs before building any of them,
    // and again as it builds each.
    readonly ConcurrentDictionary<string, Lazy<TfmRead>> tfms = new(PathCanon.Comparer);

    // Taken once, so a later read of the same project (another suite's, after a build has restored it) evaluates
    // afresh, as it would have without them.
    readonly ConcurrentDictionary<string, (string Tf, Dictionary<string, string> Props)> alongside =
        new(PathCanon.Comparer);

    readonly ConcurrentDictionary<string, Lazy<PropertyRead>> ahead = new(StringComparer.Ordinal);

    /// <summary>The project's frameworks. <paramref name="alsoRead"/>, read in the same evaluation, is kept for the
    /// next <see cref="Props"/> of the project's only framework, when it declares one.</summary>
    public TfmRead Tfms(string proj, string[]? alsoRead = null) => tfms.GetOrAdd(Path.GetFullPath(proj),
        p => new Lazy<TfmRead>(() =>
        {
            var also = alsoRead ?? [];
            var (ok, values, exitCode, stdout, stderr) = evaluate(p, null, [.. TfmProps, .. also]);
            if (!ok)
            {
                return new TfmRead(false, [], exitCode, stdout, stderr);
            }
            if (values![0].Length > 0 && also.Length > 0)
            {
                alongside[p] = (values[0], also.Select((n, k) => (n, values[TfmProps.Length + k]))
                    .ToDictionary(x => x.n, x => x.Item2));
            }
            var declared = values[0].Length > 0
                ? [values[0]]
                : values[1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new TfmRead(true, declared, exitCode, stdout, stderr);
        })).Value;

    /// <summary><paramref name="names"/> of the project built for <paramref name="tf"/>: read beside its framework, or
    /// ahead, or now.</summary>
    public PropertyRead Props(string proj, string? tf, string[] names)
    {
        if (tf is not null && Alongside(proj, tf, names)
            && alongside.TryRemove(Path.GetFullPath(proj), out var read))
        {
            return new PropertyRead(true, [.. names.Select(n => read.Props[n])], 0, "", "");
        }
        return ahead.TryRemove(AheadKey(proj, tf, names), out var started)
            ? started.Value
            : evaluate(proj, tf, names);
    }

    /// <summary>Each project's frameworks, with what it also reads beside them, all at once.</summary>
    public void TfmsAhead(IEnumerable<(string Proj, string[] AlsoRead)> reads) =>
        Parallel.ForEach(reads, r => Quietly(() => Tfms(r.Proj, r.AlsoRead)));

    /// <summary>Each read all at once, for <see cref="Props"/> to take, once, with the same project, framework and
    /// names: a build in between can change what a later read sees. A read already made beside the project's
    /// framework isn't made again.</summary>
    public void PropsAhead(IEnumerable<(string Proj, string? Tf, string[] Names)> reads)
    {
        var pending = reads
            .Where(r => r.Tf is null || !Alongside(r.Proj, r.Tf, r.Names))
            .Select(r => ahead.GetOrAdd(AheadKey(r.Proj, r.Tf, r.Names),
                _ => new Lazy<PropertyRead>(() => evaluate(r.Proj, r.Tf, r.Names))))
            .ToList();
        Parallel.ForEach(pending, read => Quietly(() => read.Value));
    }

    bool Alongside(string proj, string tf, string[] names) =>
        alongside.TryGetValue(Path.GetFullPath(proj), out var read)
        && string.Equals(read.Tf, tf, StringComparison.OrdinalIgnoreCase) && names.All(read.Props.ContainsKey);

    static string AheadKey(string proj, string? tf, string[] names) =>
        $"{Path.GetFullPath(proj)}\0{tf ?? "\0"}\0{string.Join(',', names)}";

    static void Quietly<T>(Func<T> read)
    {
        try
        {
            read();
        }
        catch (Exception)
        {
            // The Lazy keeps the exception, for the caller's own read to throw.
        }
    }
}

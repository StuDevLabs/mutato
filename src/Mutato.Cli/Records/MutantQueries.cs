using System.Text.Json.Serialization;
using Mutato.Cli.Model;
using Mutato.Cli.Scope;

namespace Mutato.Cli.Records;

/// <summary><c>mutato mutant --json</c> / <c>get_mutant</c>: one mutant in full, small enough for an agent to
/// read whole.</summary>
internal sealed record MutantDetail
{
    public required string RunId
    {
        get; init;
    }
    public required string Handle
    {
        get; init;
    }
    public required string Where
    {
        get; init;
    }
    public required string Operator
    {
        get; init;
    }
    public required string Description
    {
        get; init;
    }
    /// <summary><see cref="ResultMutant.Member"/>: pastes back into <c>--filter</c>.</summary>
    public required string Member
    {
        get; init;
    }
    /// <summary><see cref="ResultMutant.Signature"/>.</summary>
    public string? Signature
    {
        get; init;
    }
    public required string Status
    {
        get; init;
    }
    /// <summary>Which path decided the verdict and on what evidence.</summary>
    public string? Reason
    {
        get; init;
    }
    /// <summary>Why mutato doesn't stand behind the verdict; null when it does.</summary>
    public string? TrustNote
    {
        get; init;
    }
    public string? KilledBy
    {
        get; init;
    }
    /// <summary>The change as a diff with a few lines of context: lines starting " ", "-" or "+".</summary>
    public required IReadOnlyList<string> Diff
    {
        get; init;
    }
    /// <summary>Set when the source no longer holds the mutant where the run saw it: the diff is then the change
    /// alone, without context.</summary>
    public string? DiffNote
    {
        get; init;
    }
    /// <summary>The covering tests with their unmutated durations (the first <see cref="MutantQueries.TestsShown"/>;
    /// <see cref="TestCount"/> has them all).</summary>
    public IReadOnlyList<ResultTest> Tests
    {
        get; init;
    } = [];
    /// <summary><see cref="Tests"/> by suite and class, each by its short name: what the text shows.</summary>
    public IReadOnlyList<TestGroup> TestGroups
    {
        get; init;
    } = [];
    public int TestCount
    {
        get; init;
    }
    /// <summary>The run's own trust notes.</summary>
    public IReadOnlyList<string> RunTrust
    {
        get; init;
    } = [];
}

/// <summary>One mutant a recheck looked at again: how the earlier run saw it, and how this one does.</summary>
internal sealed record RecheckItem
{
    public required string Handle
    {
        get; init;
    }
    public required string Where
    {
        get; init;
    }
    public required string Was
    {
        get; init;
    }
    /// <summary>Its verdict in the recheck: "pending" while the recheck runs; with no such mutant in it, "gone" when
    /// its own code changed, "outOfScope" when it didn't, and "unknown" when that can't be told.</summary>
    public required string Now
    {
        get; init;
    }
    /// <summary>Where the recheck found it, when it did: an identical mutant added earlier in its member takes over
    /// its handle, and shows here as a different place.</summary>
    public string? NowWhere
    {
        get; init;
    }
    public required string Note
    {
        get; init;
    }
}

/// <summary>A recheck, started.</summary>
internal sealed record RecheckStart
{
    public required string RunId
    {
        get; init;
    }
    public required string OfRun
    {
        get; init;
    }
    public required string Files
    {
        get; init;
    }
    public required IReadOnlyList<RecheckedMutant> Mutants
    {
        get; init;
    }
    public required string Next
    {
        get; init;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MutantDetail))]
[JsonSerializable(typeof(RecheckStart))]
internal sealed partial class MutantQueriesJsonContext : JsonSerializerContext;

/// <summary>
/// Reading one mutant in full, and rechecking mutants by handle, for both the CLI and the MCP server. A recheck
/// is a detached run narrowed to the files the mutants are in, within the setup and scope of the run they came from, and its status reports on each handle it was for.
/// </summary>
internal static class MutantQueries
{
    public const int TestsShown = 20;
    private const int Context = 3;

    /// <summary>The run that has <paramref name="handle"/>: <paramref name="runId"/>'s, or the newest run whose results
    /// list it.</summary>
    internal static (string Dir, RunStatus Status, RunResults Results, ResultMutant Mutant)? Find(string repoDir,
        string handle, string? runId)
    {
        IEnumerable<(string Dir, RunStatus Status)> runs = runId is not null
            ? RunStore.Find(repoDir, runId) is { } one ? [one] : []
            : RunStore.List(repoDir);
        foreach (var (dir, status) in runs)
        {
            if (RunResults.Read(dir) is { } results && results.Mutants.FirstOrDefault(m => m.Handle == handle) is { } m)
            {
                return (dir, status, results, m);
            }
        }
        return null;
    }

    public static (MutantDetail? Detail, string? Error) Mutant(string repoDir, string handle, string? runId)
    {
        handle = handle.Trim().ToLowerInvariant();
        if (!MutantHandles.IsHandle(handle))
        {
            return (null, $"'{handle}' isn't a mutant handle: {MutantHandles.Length} hex characters, as list_survivors gives them");
        }
        if (Find(repoDir, handle, runId) is not var (_, status, results, m))
        {
            return (null, runId is null
                ? $"no run here has a mutant {handle} (its code may have changed since: list the survivors again)"
                : $"run {runId} has no mutant {handle}");
        }

        var (diff, note) = Diff(repoDir, m);
        return (new MutantDetail
        {
            RunId = status.Id,
            Handle = m.Handle,
            Where = $"{m.File}:{m.Line}",
            Operator = m.Operator,
            Description = m.Description,
            Member = m.Member,
            Signature = m.Signature,
            Status = m.Status,
            Reason = m.Reason,
            TrustNote = m.TrustNote,
            KilledBy = m.KilledBy is { } k ? results.Tests[k].Name : null,
            Diff = diff,
            DiffNote = note,
            Tests = [.. m.Tests.Take(TestsShown).Select(i => results.Tests[i] with { Suite = null, Class = null })],
            TestGroups = CoveringTests.Group(m.Tests.Take(TestsShown).Select(i => results.Tests[i])),
            TestCount = m.TestCount,
            RunTrust = results.Trust,
        }, null);
    }

    /// <summary>The mutant's change against the source as it is now, with <see cref="Context"/> lines around it; the
    /// change alone, with a note, when the source no longer holds it where the run saw it.</summary>
    internal static (IReadOnlyList<string> Diff, string? Note) Diff(string repoDir, ResultMutant m)
    {
        var path = Path.IsPathRooted(m.File) ? m.File : Path.Combine(repoDir, m.File);
        // One read of the file for both the check and the rendering: two could see two versions of it.
        var source = new RunResults.SourceLines();
        var lines = source.Of(path);
        var replacement = m.Replacement ?? m.Description;
        var span = lines is null
            ? null
            : source.Span(new SourceInfo(path, m.Line, m.Column, m.EndLine, m.EndColumn, ""));
        // Unchanged by the hash of the whole lines where the run recorded one: Original is capped for display, so a long
        // span would never match it.
        if (lines is null || span is null || !(m.Lines is { } hash
            ? RunResults.LinesHash(string.Join('\n', lines[(m.Line - 1)..m.EndLine])) == hash
            : span == m.Original))
        {
            return ([$"@@ {m.File}:{m.Line} @@", .. Prefixed("-", m.Original), .. Prefixed("+", replacement)],
                lines is null
                    ? "the file is gone"
                    : "the source here has changed since the run, so this is the change alone; recheck to see it now");
        }

        var first = lines[m.Line - 1];
        var last = lines[m.EndLine - 1];
        var mutated = first[..Math.Clamp(m.Column - 1, 0, first.Length)] + replacement
            + last[Math.Clamp(m.EndColumn - 1, 0, last.Length)..];
        var from = Math.Max(1, m.Line - Context);
        var to = Math.Min(lines.Length, m.EndLine + Context);
        List<string> diff = [$"@@ {m.File}:{from} @@"];
        diff.AddRange(lines[(from - 1)..(m.Line - 1)].Select(l => " " + l));
        diff.AddRange(lines[(m.Line - 1)..m.EndLine].Select(l => "-" + l));
        // A removed statement leaves its line blank: shown as nothing added, not as a blank line.
        if (mutated.Trim().Length > 0)
        {
            diff.AddRange(Prefixed("+", mutated));
        }
        diff.AddRange(lines[m.EndLine..to].Select(l => " " + l));
        return (diff, null);
    }

    private static IEnumerable<string> Prefixed(string mark, string text) =>
        text.Split('\n').Select(l => mark + l.TrimEnd('\r'));

    /// <summary>
    /// Starts a recheck of <paramref name="handles"/>: a detached run over the files they are in, with the targets,
    /// suites and options of the run they came from (its scope flags replaced by the files). Unknown handles are
    /// refused, all of them named.
    /// </summary>
    public static async Task<(RecheckStart? Started, string? Error)> RecheckAsync(string repoDir,
        IReadOnlyList<string> handles, string? runId, TimeProvider time)
    {
        var wanted = handles.Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return (null, "no handles given: pass the handles list_survivors gave");
        }
        if (wanted.Where(h => !MutantHandles.IsHandle(h)).ToList() is { Count: > 0 } malformed)
        {
            return (null, $"not mutant handles: {string.Join(", ", malformed)}");
        }

        var found = wanted.Select(h => (Handle: h, Hit: Find(repoDir, h, runId))).ToList();
        if (found.Where(f => f.Hit is null).Select(f => f.Handle).ToList() is { Count: > 0 } unknown)
        {
            return (null, $"no {(runId is null ? "run here" : $"run {runId}")} has these mutants: {string.Join(", ", unknown)}"
                + " (their code may have changed since: list the survivors again)");
        }

        var hits = found.Select(f => f.Hit!.Value).ToList();
        // One recheck keeps one run's setup and scope: handles from runs set up differently would be rechecked under
        // the wrong one, and read as gone.
        if (hits.Select(h => h.Status.Id).Distinct(StringComparer.Ordinal).ToList() is { Count: > 1 } runs)
        {
            return (null, $"these handles come from different runs ({string.Join(", ", runs)}): recheck each run's "
                + "handles on their own, naming the run");
        }
        var source = hits[0].Status;
        var files = RecheckFiles(source.Files ?? string.Join(',', FilesFlags(source.Args)),
            hits.Select(h => (h.Mutant.File, h.Mutant.Line, h.Mutant.EndLine)), repoDir);
        var target = new RecheckTarget
        {
            OfRun = source.Id,
            Mutants = [.. hits.Select(h => new RecheckedMutant
                {
                    Handle = h.Mutant.Handle,
                    Where = $"{h.Mutant.File}:{h.Mutant.Line}",
                    Was = h.Mutant.Status,
                    Span = SpanOf(repoDir, h.Mutant),
                })],
        };
        var args = WithoutScope(source.Args).Append("--files").Append(files).ToList();
        if (args.Count == 0 || args[0] != "run")
        {
            args.Insert(0, "run");
        }
        var result = await DetachedRun.StartAsync(repoDir, args,
            $"recheck of {hits.Count} mutant(s) from {source.Id}, in {files}", time, target);
        if (result.Refusal is { } why)
        {
            return (null, why);
        }

        return (new RecheckStart
        {
            RunId = result.Id!,
            OfRun = source.Id,
            Files = files,
            Mutants = target.Mutants,
            Next = $"run_status with runId \"{result.Id}\" and waitSeconds to wait: once it ends it gives each handle's "
                + "verdict now",
        }, null);
    }

    /// <summary>The <c>--files</c> a recheck of <paramref name="mutants"/> (their files by paths from
    /// <paramref name="repoDir"/>, and their lines) takes: each file by its path, narrowed to the line range of each
    /// entry of the run's own <c>--files</c> (<paramref name="runFiles"/>, from its flags or its config) that matches
    /// it and holds one of them, so the recheck keeps the run's selectors. A range that holds none may run past the
    /// file's end, which the run's guard allowed for another file the entry matched.</summary>
    internal static string RecheckFiles(string? runFiles, IEnumerable<(string File, int Line, int EndLine)> mutants,
        string repoDir)
    {
        var selectors = FileSelector.Split(runFiles);
        var entries = new List<string>();
        foreach (var group in mutants.GroupBy(m => m.File, StringComparer.Ordinal))
        {
            var file = group.Key;
            var full = Path.GetFullPath(file, repoDir);
            var matching = selectors.Where(s => s.Matches(full)).ToList();
            var holding = matching.Where(s => s.HasRange && group.Any(m => m.Line <= s.To && m.EndLine >= s.From))
                .ToList();
            // An entry without a range takes the whole file, and so does the recheck.
            entries.AddRange(matching.Count == 0 || matching.Any(s => !s.HasRange) || holding.Count == 0
                ? [file]
                : holding.Select(s => s.For(file)));
        }
        return string.Join(',', entries.Distinct(StringComparer.Ordinal));
    }

    /// <summary>The values of every <c>--files</c> in a run's flags.</summary>
    static IEnumerable<string> FilesFlags(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--files" && i + 1 < args.Count)
            {
                yield return args[++i];
            }
            else if (args[i].StartsWith("--files=", StringComparison.Ordinal))
            {
                yield return args[i]["--files=".Length..];
            }
        }
    }

    /// <summary>A run's mutate flags without its file scope (each <c>--files</c> with its value), which a recheck
    /// replaces with the files its mutants are in, and without where its reports went (<c>--json</c>, <c>--sarif</c>,
    /// <c>--html</c>) or <c>--shared-output</c>, which a recheck never inherits. The rest of the scope stays: every
    /// handle came from inside it, and a recheck that dropped <c>--since</c> would score every mutant in those files,
    /// most of them outside the change it was asked about.</summary>
    internal static IEnumerable<string> WithoutScope(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            // The file scope is replaced; and where the reports go, or whether mutated builds go to the shared output,
            // is never replayed: a recheck writes its reports to its own run folder, and builds as a run does by default.
            if (args[i] is "--files" or "--json" or "--sarif" or "--html")
            {
                i++; // and its value
                continue;
            }
            if (args[i] is "--all" or "--detach" or "--shared-output")
            {
                // A switch can be given its value as the next token: that goes with it.
                if (i + 1 < args.Count && bool.TryParse(args[i + 1], out _))
                {
                    i++;
                }
                continue;
            }
            if (new[] { "--files=", "--json=", "--sarif=", "--html=", "--all=", "--detach=", "--shared-output=" }
                    .Any(p => args[i].StartsWith(p, StringComparison.Ordinal)))
            {
                continue;
            }
            yield return args[i];
        }
    }

    /// <summary>What a recheck found for each mutant it was for; null for a run that isn't a recheck.</summary>
    public static IReadOnlyList<RecheckItem>? RecheckItems(string runDir, RunStatus status)
    {
        if (status.Recheck is not { } target)
        {
            return null;
        }

        var ended = RunPhase.IsFinal(status.Phase);
        if (ended && target.Found is { } found)
        {
            return found;
        }
        var results = RunResults.Read(runDir);
        return [.. target.Mutants.Select(t =>
        {
            var now = results?.Mutants.FirstOrDefault(m => m.Handle == t.Handle);
            var (verdict, note) = now switch
            {
                null when results is null => (ended ? "unknown" : "pending",
                    ended ? "the recheck ended without results (see its outcome)" : "the recheck is still running"),
                null => Missing(status.Directory, t.Span),
                { TrustNote: { } trust } => (now.Status, $"no verdict mutato stands behind: {trust}"),
                { Status: "killed" } => ("killed", now.KilledBy is { } k
                        ? $"killed by {results!.Tests[k].Name}"
                        : "killed"),
                { Status: "survived" } => ("survived",
                    "still survives: no covering test fails with it active (or it is an equivalent mutant)"),
                { Status: "noCoverage" } => ("noCoverage", "still no test runs this code"),
                _ => (now.Status, now.Reason ?? ""),
            };
            return new RecheckItem
            {
                Handle = t.Handle,
                Where = t.Where,
                Was = t.Was,
                Now = verdict,
                NowWhere = now is null ? null : $"{now.File}:{now.Line}",
                Note = note,
            };
        })];
    }

    /// <summary>A handle the recheck has no result for: gone when the mutant's own code changed (it is a different
    /// mutant now), and out of scope when the code is as it was, which a <c>--since</c> base that has moved since can
    /// cause. Told from the span the recheck kept when it started, not from the earlier run, whose folder a newer run
    /// may have pruned since.</summary>
    private static (string, string) Missing(string repoDir, RecheckedSpan? was)
    {
        if (was is null)
        {
            return ("unknown", "not in the recheck, and this recheck kept no record of its code to tell why "
                + "(list the survivors again)");
        }

        // Every line the span covers, as the handle's key reads them: an edit anywhere on them makes another mutant.
        // The whole lines, at the same span: the same mutant's code (Original is capped for display, so it can't tell).
        var (_, lines) = Read(repoDir, was);
        return was.Lines is not null && lines == was.Lines
            ? ("outOfScope",
                "not in the recheck, though its code is unchanged: the run's scope no longer reaches it (a --since base that "
                + "moved can do that); start a run that covers it")
            : ("gone", "not in the recheck: the mutant's own code changed, so it is a different mutant now (list the survivors again)");
    }

    /// <summary>A rechecked mutant's span as the recheck starts: the earlier run's text, and the whole lines it covers
    /// as the file holds them now, only while they are still the lines that run saw (its <see cref="ResultMutant.Lines"/>
    /// hash): lines edited in between would make another mutant, which must read as gone, not out of scope. Null when
    /// that run recorded no hash.</summary>
    internal static RecheckedSpan? SpanOf(string repoDir, ResultMutant m)
    {
        // A run that recorded no hash of the lines gives nothing to tell an edit from a moved scope by: no span is
        // kept, and a missing handle reads as unknown rather than either.
        if (m.Lines is null)
        {
            return null;
        }

        var at = new RecheckedSpan(m.File, m.Line, m.Column, m.EndLine, m.EndColumn, m.Original);
        var (span, lines) = Read(repoDir, at);
        // Told by the hash of the whole lines, never by Original, which is capped for display.
        return at with
        {
            Lines = span is not null && lines is not null && m.Lines == RunResults.LinesHash(lines) ? lines : null
        };
    }

    /// <summary>The text of <paramref name="at"/>'s span in the file now, and of the whole lines it covers; nulls when
    /// the file no longer holds them.</summary>
    private static (string? Span, string? Lines) Read(string repoDir, RecheckedSpan at)
    {
        var path = Path.IsPathRooted(at.File) ? at.File : Path.Combine(repoDir, at.File);
        var sources = new RunResults.SourceLines();
        var span = sources.Span(new SourceInfo(path, at.Line, at.Column, at.EndLine, at.EndColumn, ""));
        return span is not null && sources.Of(path) is { } lines
            ? (span, string.Join('\n', lines[(at.Line - 1)..at.EndLine]))
            : (null, null);
    }

    /// <summary>The recheck's findings in a clause, for its outcome: "recheck: 2 of 3 now killed, 1 still survives".
    /// Empty for a run that isn't a recheck.</summary>
    internal static string RecheckSummary(string runDir, RunStatus status)
    {
        if (RecheckItems(runDir, status with { Phase = RunPhase.Done }) is not { Count: > 0 } items)
        {
            return "";
        }

        var parts = items.GroupBy(i => i.Now).OrderBy(g => g.Key switch
        {
            "killed" => 0,
            "survived" => 1,
            _ => 2,
        }).Select(g => g.Key switch
        {
            "killed" => $"{g.Count()} now killed",
            "survived" => $"{g.Count()} still survive{(g.Count() == 1 ? "s" : "")}",
            "gone" => $"{g.Count()} gone (code changed)",
            "outOfScope" => $"{g.Count()} out of scope",
            _ => $"{g.Count()} {g.Key}",
        });
        return $"; recheck of {items.Count}: {string.Join(", ", parts)}";
    }

    /// <summary>A mutant in full, as a person reads it.</summary>
    internal static IEnumerable<string> Describe(MutantDetail d)
    {
        yield return $"mutant {d.Handle} (run {d.RunId}): {d.Status} — {d.Operator} at {d.Where} in {d.Member}";
        if (d.Signature is { } signature)
        {
            yield return $"  signature: {signature}";
        }
        if (d.Reason is { } reason)
        {
            yield return $"  reason   : {reason}";
        }
        if (d.TrustNote is { } trust)
        {
            yield return $"  ! untrusted: {trust}";
        }
        foreach (var runNote in d.RunTrust)
        {
            yield return $"  ! run: {runNote}";
        }
        if (d.KilledBy is { } killer)
        {
            yield return $"  killed by: {killer}";
        }
        if (d.DiffNote is { } note)
        {
            yield return $"  ! {note}";
        }
        foreach (var line in d.Diff)
        {
            yield return "    " + line;
        }
        if (d.TestGroups.Count > 0)
        {
            yield return $"  covering tests ({d.TestCount}):";
            foreach (var g in d.TestGroups)
            {
                var heading = CoveringTests.Heading(g);
                if (heading.Length > 0)
                {
                    yield return $"    {heading}";
                }
                foreach (var t in g.Tests)
                {
                    yield return $"    {(heading.Length > 0 ? "  " : "")}{t.Name}{(t.BaselineMs is { } ms ? $"  ({ms:0.#} ms)" : "")}";
                }
            }
            var shown = d.TestGroups.Sum(g => g.Tests.Count);
            if (d.TestCount > shown)
            {
                yield return $"    … {d.TestCount - shown} more";
            }
        }
        else
        {
            yield return "  no test covers it";
        }
    }
}

using System.Text.Json.Serialization;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Scope;
using Mutato.Cli.Setup;
using Mutato.Cli.Verdicts;

namespace Mutato.Cli.Records;

/// <summary>A test project a run would use, and whether it references the optional hooks package.</summary>
internal sealed record SetupSuite
{
    public required string Project
    {
        get; init;
    }
    public bool ReferencesMutatoTesting
    {
        get; init;
    }
}

/// <summary>A detached run, as the setup names it.</summary>
internal sealed record RunRef
{
    public required string Id
    {
        get; init;
    }
    public required string Phase
    {
        get; init;
    }
    public string? Outcome
    {
        get; init;
    }
    public string? RunDir
    {
        get; init;
    }
}

/// <summary><c>mutato setup --json</c> / <c>describe_setup</c>: what a run in this directory would use, found
/// the way a run finds it, without building anything.</summary>
internal sealed record SetupDescription
{
    public required string Directory
    {
        get; init;
    }
    /// <summary>The config file a run would read, or null when there is none.</summary>
    public string? Config
    {
        get; init;
    }
    /// <summary>Why the config can't be read, when it can't: a run would refuse it.</summary>
    public string? ConfigProblem
    {
        get; init;
    }
    /// <summary>Where the projects come from: "config", "discovered" (the one pair discovery settles on), "defaults"
    /// (what `mutato init --yes` would set up, which a run takes when discovery settles nothing), or "none".</summary>
    public required string Source
    {
        get; init;
    }
    public IReadOnlyList<string> Targets
    {
        get; init;
    } = [];
    public IReadOnlyList<SetupSuite> Suites
    {
        get; init;
    } = [];
    /// <summary>Why a run couldn't start here as things stand, with what to do.</summary>
    public string? Problem
    {
        get; init;
    }
    /// <summary>The projects discovery found when it couldn't pick a pair, for choosing from.</summary>
    public IReadOnlyList<string>? Candidates
    {
        get; init;
    }
    /// <summary>What a detached run started with no scope would mutate.</summary>
    public string? DefaultScope
    {
        get; init;
    }
    /// <summary>The run going in this clone, if any (it may be another worktree's).</summary>
    public RunRef? RunInProgress
    {
        get; init;
    }
    public RunRef? LatestRun
    {
        get; init;
    }
}

/// <summary>One survivor (or uncovered or untrusted mutant) as a list shows it: enough to find it and decide what
/// test would kill it, in a line or two.</summary>
internal sealed record SurvivorItem
{
    public required string Handle
    {
        get; init;
    }
    /// <summary><c>file:line</c>, the file relative to the repo directory.</summary>
    public required string Where
    {
        get; init;
    }
    public required string Operator
    {
        get; init;
    }
    /// <summary>The change on one line: original → mutated.</summary>
    public required string Change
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
    /// <summary>The covering tests' names (the first few; <see cref="TestCount"/> has them all).</summary>
    public IReadOnlyList<string>? Tests
    {
        get; init;
    }
    /// <summary><see cref="Tests"/> by suite and class, each by its short name: what the text shows.</summary>
    public IReadOnlyList<TestNameGroup>? TestGroups
    {
        get; init;
    }
    public int TestCount
    {
        get; init;
    }
    /// <summary>The verdict, in the untrusted group (pending, killed, timeout, survived).</summary>
    public string? Status
    {
        get; init;
    }
    /// <summary>Why mutato doesn't stand behind the verdict, in the untrusted group.</summary>
    public string? TrustNote
    {
        get; init;
    }
    /// <summary>What took the mutant out of the run, in the ignored group.</summary>
    public string? Reason
    {
        get; init;
    }
}

internal sealed record SurvivorGroup
{
    public required string Name
    {
        get; init;
    }
    /// <summary>What the group means, and what to do with it.</summary>
    public required string Meaning
    {
        get; init;
    }
    public int Total
    {
        get; init;
    }
    public int Offset
    {
        get; init;
    }
    public IReadOnlyList<SurvivorItem> Items
    {
        get; init;
    } = [];
}

/// <summary><c>mutato survivors --json</c> / <c>list_survivors</c>: one bounded page per group.</summary>
internal sealed record SurvivorsPage
{
    public required string RunId
    {
        get; init;
    }
    public required string Phase
    {
        get; init;
    }
    public required ResultTotals Totals
    {
        get; init;
    }
    /// <summary>The one-line form of the agent guidance.</summary>
    public required string Guidance
    {
        get; init;
    }
    public bool Aborted
    {
        get; init;
    }
    /// <summary>What a <c>--since</c> run was compared with, which the totals and the lists are limited to.</summary>
    public DiffScope? Diff
    {
        get; init;
    }
    /// <summary>The run's trust notes: anything that qualifies how far its verdicts can be trusted.</summary>
    public IReadOnlyList<string> Trust
    {
        get; init;
    } = [];
    public string? Files
    {
        get; init;
    }
    public IReadOnlyList<SurvivorGroup> Groups
    {
        get; init;
    } = [];
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SetupDescription))]
[JsonSerializable(typeof(SurvivorsPage))]
internal sealed partial class RunQueriesJsonContext : JsonSerializerContext;

/// <summary>
/// The read-only queries over a repo's setup and its detached runs, shared by the CLI commands and the MCP
/// tools. Each returns a small result, never anything sized by the whole report.
/// </summary>
internal static class RunQueries
{
    public const int DefaultLimit = 10;
    public const int MaxLimit = 100;
    private const int TestsShown = 5;
    private const int ChangeWidth = 80;

    public const string Guidance =
        "A survivor is a signal, not a hard rule: leave equivalent mutants (no test can tell them apart) alone, "
        + "don't write a test that only pins an implementation detail, don't write tests for the untrusted group, "
        + "and after adding tests recheck the handles you aimed at.";

    public static class Groups
    {
        public const string Survived = "survived";
        public const string Untrusted = "untrusted";
        public const string NoCoverage = "noCoverage";
        public const string Ignored = RunResults.Ignored;

        public static readonly string[] All = [Survived, Untrusted, NoCoverage, Ignored];

        /// <summary><see cref="All"/> in words: "a, b or c".</summary>
        public static string Listed => $"{string.Join(", ", All[..^1])} or {All[^1]}";

        public static string Meaning(string group) => group switch
        {
            Survived => "covering tests ran and all passed with the mutant active: a gap a test could close",
            Untrusted =>
                "mutato reached no verdict it stands behind (never scored, timed out, not confirmed, or order-dependent): don't write tests for these",
            Ignored => "a disable comment took it out of the run, so it never ran and isn't in the score: leave these alone",
            _ => "no test runs this code at all",
        };
    }

    public static SetupDescription DescribeSetup(string repoDir, TimeProvider time)
    {
        repoDir = PathCanon.Full(repoDir);
        var (configPath, config, peekProblem) = MutationConfig.Peek(null, repoDir);
        string? configProblem = peekProblem is null ? null : $"{peekProblem}: a run would refuse it";

        string Full(string p) => PathCanon.Full(Path.GetFullPath(p, repoDir));

        var targets = config?.Projects?.Select(Full).ToList() ?? [];
        var suites = config?.TestProjects?.Select(Full).ToList() ?? [];
        var source = targets.Count > 0 || suites.Count > 0 ? "config" : "discovered";
        string? problem = configProblem;
        IReadOnlyList<string>? candidates = null;
        if (targets.Count == 0 && suites.Count == 0 && config?.TestAssembly is null)
        {
            // As a run picks: the pair discovery settles on its own, else what `mutato init --yes` would set up.
            var why = new StringWriter();
            if (ProjectPicker.ForRun(repoDir, why) is { } picked)
            {
                targets = [.. picked.Targets.Select(PathCanon.Full)];
                suites = [.. picked.Suites.Select(PathCanon.Full)];
                source = picked.Paired ? "discovered" : "defaults";
            }
            else
            {
                source = "none";
                var analysis = ProjectDiscovery.Analyze(repoDir);
                problem ??= analysis.Error
                    ?? (why.ToString().Trim() is { Length: > 0 } said ? said : null)
                    ?? "no target/test project pair could be picked: pass project and testProject, or run `mutato init`";
                candidates = [.. analysis.Tests.Concat(analysis.Targets).Select(p => RunResults.Relative(repoDir, p))];
            }
        }
        else if (targets.Count == 0 && suites.Count > 0)
        {
            // As a run derives them: a test project with no single target to derive is refused, so it is a problem here.
            var derived = suites.Where(File.Exists).Select(t => (Tests: t, Target: ProjectDiscovery.TargetForTests(t)))
                .ToList();
            targets = derived.Select(d => d.Target).OfType<string>().Select(PathCanon.Full).Distinct(PathCanon.Comparer)
                .ToList();
            problem ??= derived.FirstOrDefault(d => d.Target is null) is { Tests: { } underived }
                ? $"no single target can be derived from {RunResults.Relative(repoDir, underived)}: set projects in the config"
                : null;
        }
        else if (targets.Count > 0 && suites.Count == 0 && config?.TestAssembly is null)
        {
            var root = HistoryStore.CheckoutRoot(Path.GetDirectoryName(targets[0])!) ?? repoDir;
            suites = [.. ProjectDiscovery.SuitesFor(targets, root)];
            problem ??= suites.Count == 0
                ? "no test project reaches the configured targets: set test-projects in the config"
                : null;
        }

        // A prebuilt test assembly alone names no target, which a run refuses.
        if (problem is null && targets.Count == 0 && suites.Count == 0 && config?.TestAssembly is not null)
        {
            problem = "a test assembly is set but no project: set projects in the config to the target it tests";
        }

        // A run refuses a project file that isn't there: say so here, before anyone starts one.
        if (problem is null
            && targets.Concat(suites).FirstOrDefault(p => !File.Exists(p)) is { } missing)
        {
            // The config names what it lists; the rest was read from the test projects' references.
            var configured = (config?.Projects ?? []).Concat(config?.TestProjects ?? []).Select(Full)
                .Contains(missing, PathCanon.Comparer);
            var why = ProjectDiscovery.WhyMissing(missing, configured ? null : suites,
                p => RunResults.Relative(repoDir, p));
            problem = $"{RunResults.Relative(repoDir, missing)} doesn't exist"
                + string.Concat((configured ? why.Prepend("fix the path in the config") : why)
                    .Select((line, i) => (i == 0 ? ": " : "; ") + line));
        }

        // Nor will a run take a target no suite reaches, or a suite that reaches no target (ADR 0002). Read from the
        // project files, as the run reads them: nothing is built.
        if (problem is null && suites.Count > 0 && targets.Count > 0 && (targets.Count > 1 || suites.Count > 1))
        {
            problem = RunPlan.ReachProblem(targets, suites, RunPlan.Reach(targets, suites));
        }

        var holder = RunLock.Holder(repoDir);
        var latest = RunStore.Find(repoDir, null);
        return new SetupDescription
        {
            Directory = repoDir,
            Config = configPath is null ? null : RunResults.Relative(repoDir, configPath),
            ConfigProblem = configProblem,
            Source = source,
            Targets = [.. targets.Select(t => RunResults.Relative(repoDir, t))],
            Suites = [.. suites.Select(s => new SetupSuite
                {
                    Project = RunResults.Relative(repoDir, s),
                    ReferencesMutatoTesting = File.Exists(s) && ProjectDiscovery.HasHooksPackage(s),
                })],
            Problem = problem,
            Candidates = candidates,
            DefaultScope = DetachedRun.DefaultScope(repoDir, new DetachedRun.ScopeFlags(null, null, null, false, null))
                is var (_, label, refusal) && refusal is null ? label : refusal,
            RunInProgress = holder is null ? null : new RunRef
            {
                Id = holder.Id,
                Phase = RunStore.Read(holder.RunDir) is { } s ? RunStore.Live(s, time).Phase : "running",
                RunDir = holder.RunDir,
            },
            LatestRun = latest is var (dir, st)
                ? new RunRef
                {
                    Id = st.Id,
                    Phase = RunStore.Live(st, time).Phase,
                    Outcome = RunStore.Live(st, time).Outcome,
                    RunDir = dir
                }
                : null,
        };
    }

    /// <summary>The survivors of run <paramref name="id"/> (the latest when null): one page of each group, or of
    /// <paramref name="group"/> alone, filtered to files matching <paramref name="files"/>. An error in words when
    /// there is nothing to list yet.</summary>
    public static (SurvivorsPage? Page, string? Error) Survivors(string repoDir, string? id, TimeProvider time,
        string? files = null,
        string? group = null, int offset = 0, int limit = DefaultLimit)
    {
        if (group is not null && !Groups.All.Contains(group))
        {
            return (null, $"unknown group '{group}': one of {string.Join(", ", Groups.All)}");
        }
        if (FileSelector.ProblemIn(files) is { } problem)
        {
            return (null, problem);
        }
        if (RunStore.Find(repoDir, id) is not var (dir, status))
        {
            return (null, id is null ? "no detached runs here: start one first" : $"no run {id} here");
        }

        var live = RunStore.Live(status, time);
        if (RunResults.Read(dir) is not { } results)
        {
            return (null, RunPhase.IsFinal(live.Phase)
                ? $"run {live.Id} ended without results ({live.Phase}): {live.Outcome}"
                : $"run {live.Id} is still in {live.Phase}: its survivors are listed once it ends (wait on its status)");
        }

        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, MaxLimit);
        var selectors = FileSelector.Split(files);
        var mutants = results.Mutants
            .Where(m => FileSelector.InScope(selectors, Path.GetFullPath(m.File, repoDir), m.Line,
                Math.Max(m.Line, m.EndLine)))
            .ToList();
        var groups = (group is null ? Groups.All : [group])
            .Select(name =>
            {
                var members = mutants.Where(m => GroupOf(m) == name).ToList();
                return new SurvivorGroup
                {
                    Name = name,
                    Meaning = Groups.Meaning(name),
                    Total = members.Count,
                    Offset = offset,
                    Items = [.. members.Skip(offset).Take(limit).Select(m => Item(m, results, name))],
                };
            })
            .ToList();

        return (new SurvivorsPage
        {
            RunId = live.Id,
            Phase = live.Phase,
            Totals = results.Totals,
            Guidance = Guidance,
            Aborted = results.Aborted,
            Diff = results.Diff,
            Trust = results.Trust,
            Files = files,
            Groups = groups,
        }, null);
    }

    /// <summary>The group a mutant lists under, or null for one that isn't listed (a trusted kill).</summary>
    internal static string? GroupOf(ResultMutant m) =>
        m.TrustNote is not null ? Groups.Untrusted
            : m.Status == "survived" ? Groups.Survived
                : m.Status == "noCoverage" ? Groups.NoCoverage
                    : m.Status == RunResults.Ignored ? Groups.Ignored
                        : null;

    private static SurvivorItem Item(ResultMutant m, RunResults results, string group) => new()
    {
        Handle = m.Handle,
        Where = $"{m.File}:{m.Line}",
        Operator = m.Operator,
        Change = Change(m),
        Member = m.Member,
        Signature = m.Signature,
        Tests = m.Tests.Count == 0 ? null : [.. m.Tests.Take(TestsShown).Select(i => results.Tests[i].Name)],
        TestGroups = m.Tests.Count == 0
            ? null
            : CoveringTests.Names(m.Tests.Take(TestsShown).Select(i => results.Tests[i])),
        TestCount = m.TestCount,
        Status = group == Groups.Untrusted ? m.Status : null,
        TrustNote = m.TrustNote,
        Reason = group == Groups.Ignored ? m.Reason : null,
    };

    /// <summary>The change on one line: "x &gt; 0 → x &gt;= 0", each side's whitespace folded and capped.</summary>
    internal static string Change(ResultMutant m) =>
        $"{OneLine(m.Original)} → {(m.Replacement is { Length: 0 } ? "(removed)" : OneLine(m.Replacement ?? m.Description))}";

    private static string OneLine(string s)
    {
        var folded = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return folded.Length <= ChangeWidth ? folded : folded[..(ChangeWidth - 1)] + "…";
    }

    /// <summary>A survivors page as a person reads it.</summary>
    internal static IEnumerable<string> Describe(SurvivorsPage page)
    {
        var t = page.Totals;
        yield return $"run {page.RunId} ({page.Phase}{(page.Aborted ? ", cancelled: partial results" : "")}): "
            + t.ScoreText
            + $" — {t.Killed} killed, {t.Survived} survived, {t.NoCoverage} with no "
            + $"coverage{(t.Pending > 0 ? $", {t.Pending} never scored" : "")}"
            + (t.Unverified > 0 ? $"; {RunOutcome.UnverifiedNote(t.Unverified)}, listed as untrusted" : "")
            + (t.Unconfirmed > 0 ? $"; {RunOutcome.UnconfirmedCount(t.Unconfirmed)}, listed as untrusted" : "")
            + (t.Ignored > 0 ? $"; {t.Ignored} ignored by disable comments, not in the score" : "");
        if (page.Diff is { } diff)
        {
            yield return $"  {diff.Label}";
        }
        foreach (var note in page.Trust)
        {
            yield return $"  ! {note}";
        }
        yield return page.Guidance;
        foreach (var g in page.Groups)
        {
            yield return "";
            var shown = g.Items.Count == 0 ? "" : $", showing {g.Offset + 1}-{g.Offset + g.Items.Count}";
            yield return $"{g.Name} ({g.Total}{shown}): {g.Meaning}";
            foreach (var i in g.Items)
            {
                yield return $"  {i.Handle}  {i.Where}  {i.Operator}  {i.Change}";
                yield return $"      in {i.Member}";
                if (i.Signature is { } signature)
                {
                    yield return $"      signature: {signature}";
                }
                if (i.TestGroups is { Count: > 0 } groups)
                {
                    // One line, each class said once by its bare name, qualified only where two would read alike.
                    var listed = groups.Sum(g => g.Tests.Count);
                    var labels = CoveringTests.Labels(groups);
                    yield return "      tests: " + string.Join("; ", groups.Select((g, k) => (labels[k], g.Suite) switch
                        {
                            ({ } c, { } s) => $"{c} ({s}): ",
                            ({ } c, null) => $"{c}: ",
                            (null, { } s) => $"({s}) ",
                            _ => "",
                        }
                            + string.Join(", ", g.Tests)))
                        + (i.TestCount > listed ? $" (+{i.TestCount - listed} more)" : "");
                }
                if (i.TrustNote is { } note)
                {
                    yield return $"      {i.Status}: {note}";
                }
                if (i.Reason is { } reason)
                {
                    yield return $"      ignored: {reason}";
                }
            }
            if (g.Offset + g.Items.Count < g.Total)
            {
                yield return $"  … {g.Total - g.Offset - g.Items.Count} more (--group {g.Name} --offset {g.Offset + g.Items.Count})";
            }
        }
    }

    /// <summary>A setup description as a person reads it.</summary>
    internal static IEnumerable<string> Describe(SetupDescription s)
    {
        yield return $"setup in {s.Directory}";
        yield return $"  config   : {s.Config ?? $"none ({MutatoDir.ConfigNames}; `mutato init` writes one)"}";
        if (s.ConfigProblem is { } cp)
        {
            yield return $"  ! {cp}";
        }
        yield return $"  projects : {s.Source}";
        foreach (var t in s.Targets)
        {
            yield return $"  target   : {t}";
        }
        foreach (var suite in s.Suites)
        {
            yield return $"  tests    : {suite.Project}{(suite.ReferencesMutatoTesting ? " (references Mutato.Testing)" : "")}";
        }
        if (s.Problem is { } p)
        {
            yield return $"  ! {p}";
        }
        foreach (var c in s.Candidates ?? [])
        {
            yield return $"    candidate: {c}";
        }
        if (s.DefaultScope is { } scope)
        {
            yield return $"  default  : a detached run with no scope mutates: {scope}";
        }
        if (s.RunInProgress is { } r)
        {
            yield return $"  running  : {r.Id} ({r.Phase})";
        }
        if (s.LatestRun is { } l)
        {
            yield return $"  latest   : {l.Id} ({l.Phase}){(l.Outcome is { } o ? $": {o}" : "")}";
        }
    }
}

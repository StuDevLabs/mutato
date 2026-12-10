using System.Diagnostics;
using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;
using Mutato.Cli.Setup;
using Mutato.Cli.Tracing;

namespace Mutato.Cli.Build;

/// <summary>What the run's builds left (ADR 0002): the plan with any suite discovery found that didn't build or that no
/// host can run left out, each kept suite's plan, build and the host its gate settled, and the targets joined into one
/// catalog.</summary>
internal sealed record BuiltSuites(RunPlan Plan, IReadOnlyList<RunPlan> SuitePlans, IReadOnlyList<BuildOutput> Builds,
    IReadOnlyList<string?> Hosts, bool Droppable, RunBuild Build);

/// <summary>Building every suite of a run in turn, and the checks that their builds make one run.</summary>
internal static class SuiteBuilds
{
    /// <summary>Each suite builds in turn through the wrapper (ADR 0002), instrumenting the targets it reaches: a target
    /// compiles once, in the first suite that reaches it, and a later one finds it up to date. Null, with the exit code
    /// in <paramref name="stop"/> after saying why, when the run can't go on.</summary>
    public static BuiltSuites? Run(RunPlan plan, AbortSignal abort, Activity? buildPhase, out int stop)
    {
        stop = 0;
        var gui = GuiSession.Current;
        // One plan per suite, in the run's order (ADR 0002); a run's only suite runs the run's own. Each builds in turn
        // through the wrapper, instrumenting the targets it reaches: a target compiles once, in the first suite that
        // reaches it, and a later one finds it up to date.
        var suitePlans = plan.SuitePlans();
        // A run of several suites discovery found leaves out one that doesn't build or that no host can run, and scores
        // the rest: each suite's host is settled right after its build, so one left out never reaches the join.
        // A suite the user named stops the run.
        var droppable = plan.SuitesFound && suitePlans.Count > 1;
        var builds = new List<BuildOutput>();
        var hosts = new List<string?>();
        var left = new SortedDictionary<int, string>();
        // Where each suite that built put its tests, those left out by their host gate too: their builds ran.
        var builtDirs = new Dictionary<int, string>();
        plan.Bt.FailSoft = droppable;
        plan.Bt.Abort = abort.Token;
        try
        {
            for (var k = 0; k < suitePlans.Count; k++)
            {
                // A Ctrl-C a finished build survived starts no further one.
                if (k > 0 && abort.Aborted)
                {
                    buildPhase?.Stop();
                    SetupLog.Refuse($"aborted ({abort.Why}) — nothing was mutated or scored.");
                    stop = 130;
                    return null;
                }
                BuildOutput? built;
                try
                {
                    built = SuiteBuild.Run(suitePlans[k], k);
                }
                catch (BuildTooling.BuildFailedException failed)
                {
                    left[k] = $"its build failed — {failed.FirstError}"
                        + (failed.Log.Length > 0 ? $" (full log: {failed.Log})" : "");
                    continue;
                }
                // A refusal before or after the build (a framework-only suite, a target it can't name) stops the run, found
                // suite or not: only a failed build and a host gate leave one out.
                if (built is null)
                {
                    buildPhase?.Stop();
                    gui?.Phase("build", "failed");
                    stop = 1;
                    return null;
                }
                builtDirs[k] = PathCanon.Full(Path.GetDirectoryName(built.Tests)!);
                string? host = null;
                if (droppable)
                {
                    (host, var why) = SettleFoundHost(suitePlans[k], built.Tests, suitePlans.Count);
                    if (why is not null)
                    {
                        left[k] = why;
                        continue;
                    }
                }
                builds.Add(built);
                hosts.Add(host);
            }
        }
        finally
        {
            plan.Bt.FailSoft = false;
        }
        if (left.Count > 0)
        {
            foreach (var (k, why) in left)
            {
                SetupLog.Line($"  ! {Path.GetFileName(plan.TestsProjects![k])} left out: {why}. Discovery found it; a "
                    + "suite named with --test-project stops the run instead");
            }
            if (LeftOutOverlap(plan.TestsProjects!, builtDirs, left.Keys.ToHashSet()) is { } overlap)
            {
                buildPhase?.Stop();
                SetupLog.Refuse(overlap);
                gui?.Phase("build", "failed");
                stop = 1;
                return null;
            }
            if (RunPlan.Remaining(plan.Projects, plan.TestsProjects!, plan.Reaches!, left.Keys.ToHashSet(), plan.TargetsFound,
                    out var problem) is not { } kept)
            {
                buildPhase?.Stop();
                SetupLog.Refuse(problem!);
                gui?.Phase("build", "failed");
                stop = 1;
                return null;
            }
            if (kept.Targets.Count < plan.Projects.Count)
            {
                var gone = plan.Projects.Where((_, i) => !kept.Targets.Contains(i)).Select(Path.GetFileName).ToList();
                SetupLog.Line($"  ! {string.Join(", ", gone)} left out with {(left.Count == 1 ? "it" : "them")}: no other "
                    + $"suite reaches {(gone.Count == 1 ? "it" : "them")}");
            }
            plan = plan.Keeping(kept);
            suitePlans = plan.SuitePlans();
        }
        if (SuitesBuildProblem(suitePlans, builds) is { } mismatch)
        {
            buildPhase?.Stop();
            gui?.Phase("build", "failed");
            SetupLog.Refuse(mismatch);
            stop = 1;
            return null;
        }
        if (RunBuild.Join(plan.Projects, builds) is not { } build)
        {
            buildPhase?.Stop();
            gui?.Phase("build", "failed");
            stop = 1;
            return null;
        }

        buildPhase?.SetTag("mutants", build.Catalog.Count);
        buildPhase?.SetTag("reused", RunTrace.Build is { AnyInstrumented: false });
        buildPhase?.Stop();
        if (abort.Aborted)
        {
            SetupLog.Refuse($"aborted ({abort.Why}) — nothing was mutated or scored.");
            stop = 130;
            return null;
        }
        return new BuiltSuites(plan, suitePlans, builds, hosts, droppable, build);
    }

    /// <summary>The host a found suite of a run of several runs on, settled right after its build, or why none
    /// can, in a few words, which leaves the suite out. Neither for a suite the selection leaves nothing in: that takes
    /// it out of the run later, as for any suite.</summary>
    private static (string? Host, string? Why) SettleFoundHost(RunPlan plan, string tests, int suites)
    {
        if (Suite.UnselectedIn(plan.Selection, suites > 1, tests) is not null)
        {
            return (null, null);
        }
        var said = new StringWriter();
        if (HostGate.EvaluateDetailed(Path.GetDirectoryName(tests)!, plan.Host, said, tests).Host is { } host)
        {
            // A warning the gate gave about a suite it settled is still said.
            if (said.ToString().TrimEnd() is { Length: > 0 } warning)
            {
                Out.Warn(warning);
            }
            return (host, null);
        }
        var first = said.ToString().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        first = first.StartsWith("unsupported: ", StringComparison.Ordinal) ? first["unsupported: ".Length..] : first;
        var dash = first.IndexOf(" — ", StringComparison.Ordinal);
        return (null, dash > 0 ? first[..dash] : first.Length > 0 ? first : "no host mutato has can run it");
    }

    /// <summary>Why a run can't go on without the suites at <paramref name="left"/>; null when it can. A suite left
    /// out by its host gate was built: if it built into a kept suite's output directory, its build may have replaced what
    /// that suite's tests load, as <see cref="SuitesBuildProblem"/> refuses for two kept suites. <paramref name="builtDirs"/>:
    /// each built suite's output directory, by its index in <paramref name="suites"/>.</summary>
    internal static string? LeftOutOverlap(IReadOnlyList<string> suites, IReadOnlyDictionary<int, string> builtDirs,
        IReadOnlySet<int> left)
    {
        foreach (var (k, dir) in builtDirs.Where(d => left.Contains(d.Key)).OrderBy(d => d.Key))
        {
            if (builtDirs.Where(d => !left.Contains(d.Key) && PathCanon.Comparer.Equals(d.Value, dir))
                    .Select(d => d.Key).Order().FirstOrDefault(-1) is var kept and >= 0)
            {
                return $"{Path.GetFileName(suites[k])} and {Path.GetFileName(suites[kept])} both build into {dir}: "
                    + $"the build of {Path.GetFileName(suites[k])}, left out, may have replaced what "
                    + $"{Path.GetFileName(suites[kept])}'s tests load. Give them their own output paths, or name the "
                    + "suites to run with --test-project";
            }
        }
        return null;
    }

    /// <summary>Why the suites' builds can't make one run (ADR 0002); null when they can. Every suite that reaches a
    /// target must load the same build of it, one catalog compiled for one framework, since its mutants are scored once.
    /// </summary>
    public static string? SuitesBuildProblem(IReadOnlyList<RunPlan> plans, IReadOnlyList<BuildOutput> builds)
    {
        if (builds.Count < 2)
        {
            return null;
        }

        string Suite(int k) => Path.GetFileName(plans[k].TestsProject)!;

        string Dir(BuildOutput b) => PathCanon.Full(Path.GetDirectoryName(b.Tests)!);

        for (var k = 1; k < builds.Count; k++)
        {
            // Two test projects building into one directory: the later build replaced the earlier one's copy of the
            // target (and, with one assembly name, its tests), whatever the MVIDs read now.
            if (Enumerable.Range(0, k).FirstOrDefault(
                    j => PathCanon.Comparer.Equals(Dir(builds[j]), Dir(builds[k])),
                    -1)
                is var same and >= 0)
            {
                return $"{Suite(same)} and {Suite(k)} both build into {Dir(builds[k])}: the later build replaced what the "
                    + "earlier one's tests load. Give them their own output paths, or run them apart";
            }
        }

        // Each target, over the suites that reach it: the first of them is what the others must load.
        foreach (var project in builds.SelectMany(b => b.Parts).Select(p => p.Project).Distinct(PathCanon.Comparer))
        {
            var loading = builds
                .Select(
                    (b, k) => (K: k, Part: b.Parts.FirstOrDefault(p => PathCanon.Comparer.Equals(p.Project, project))))
                .Where(x => x.Part is not null)
                .ToList();
            if (loading.Count < 2)
            {
                continue;
            }

            var (j, firstPart) = loading[0];
            var first = firstPart!;
            var tf = RunHistory.TargetFrameworkOf(first.Loaded);
            var mvid = Mvid(first.Loaded);
            foreach (var (k, part) in loading.Skip(1))
            {
                var other = RunHistory.TargetFrameworkOf(part!.Loaded);
                if (!string.Equals(other, tf, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{Suite(j)} loads {first.TargetFileName} built for {tf}, but {Suite(k)} loads it built for "
                        + $"{other}: a run scores one build of each target, and each test project loads the one its own "
                        + "reference picks, whatever --target-framework says. Make their references agree, or run the test projects apart";
                }
                // The same build of the target, not only the same catalog: each suite loads MSBuild's copy of one compile.
                if (mvid is not null && Mvid(part.Loaded) is { } other2 && other2 != mvid)
                {
                    return $"{Suite(k)} loads another build of {first.TargetFileName} than {Suite(j)}: one run scores one "
                        + "build of each target. Rerun, or run the test projects apart";
                }
                if (!SameCatalog(first.Catalog, part.Catalog))
                {
                    return $"{Suite(k)}'s build left {first.TargetFileName} with another mutant catalog than {Suite(j)}'s "
                        + $"({part.Catalog.Count} mutants, not {first.Catalog.Count}): its ids would name other "
                        + "mutants. Rerun";
                }
            }
        }
        return null;
    }

    /// <summary>An assembly's module version id, which a recompile changes; null when it can't be read.</summary>
    private static Guid? Mvid(string dll)
    {
        try
        {
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(dll));
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            return md.GetGuid(md.GetModuleDefinition().Mvid);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool SameCatalog(IReadOnlyList<Mutant> a, IReadOnlyList<Mutant> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Id == p.Second.Id && p.First.Operator == p.Second.Operator
            && p.First.Location == p.Second.Location && p.First.Replacement == p.Second.Replacement
            && p.First.MemberHash == p.Second.MemberHash);
}

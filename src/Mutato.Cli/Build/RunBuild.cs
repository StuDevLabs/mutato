using Mutato.Cli.History;
using Mutato.Cli.Infra;
using Mutato.Cli.Model;
using Mutato.Cli.Presentation;

namespace Mutato.Cli.Build;

/// <summary>One suite's build: the tests it built, and each target it instrumented (ADR 0002).</summary>
/// <param name="Parts">The targets the build instrumented, in the run's order, each with its own catalog under its
/// local ids; <see cref="RunBuild.Join"/> makes the run's catalog of them.</param>
internal sealed record BuildOutput(string Tests, IReadOnlyList<BuiltPart> Parts);

/// <summary>One target as a suite's build left it: its project, the file the tests load and where they load it from,
/// its catalog numbered from 1, what its instrumentation kept of what it collected, what it skipped as generated, and
/// what its compile declared, for the run's selectors to be checked against (null when the compile left no record).
/// </summary>
internal sealed record BuiltPart(string Project, string TargetFileName, IReadOnlyList<Mutant> Catalog,
    string Loaded, InstrumentationRecovery? Recovery, GeneratedSkip Generated, DeclaredCode? Declared = null);

/// <summary>The run's catalog over every suite's build (ADR 0002).</summary>
/// <param name="Targets">Each target with its id base and how many mutants it has, in the run's order: target
/// <c>k</c>'s mutants are the <c>Count</c> ids after its <c>Base</c>.</param>
/// <param name="SuiteBases">Each suite's id map, by the assembly names of the targets its tests load; null when that
/// assembly couldn't be read.</param>
/// <param name="Recovery">What instrumentation kept of what it collected, over every target.</param>
internal sealed record RunBuild(IReadOnlyList<Mutant> Catalog, IReadOnlyList<BuiltTarget> Targets,
    IReadOnlyList<IdBases?> SuiteBases, InstrumentationRecovery? Recovery)
{
    /// <summary>The run's one catalog from its suites' builds (ADR 0002): each target's catalog from the first build
    /// that has it, its ids moved up by its base, the bases packed end to end in the run's order over every target of
    /// the run; and each suite's id map, naming the targets its tests load. A target's base is the same in every suite.
    /// Null, after saying why, when two targets' assemblies share a name or one can't be read: their ids couldn't be
    /// kept apart.</summary>
    public static RunBuild? Join(IReadOnlyList<string> projects, IReadOnlyList<BuildOutput> builds)
    {
        var parts = projects
            .Select(p => builds.SelectMany(b => b.Parts).First(x => PathCanon.Comparer.Equals(x.Project, p)))
            .ToList();
        if (parts.Count == 1)
        {
            // A run's only target owns every id from 1.
            var only = parts[0];
            var single = IdBases.AssemblyNameOf(only.Loaded) is { } assembly ? IdBases.Single(assembly) : null;
            return new RunBuild(only.Catalog, [
                new BuiltTarget(only.Project, only.TargetFileName, 0, only.Catalog.Count)
            ],
                builds.Select(_ => single).ToList(), only.Recovery);
        }

        var names = new List<string>();
        foreach (var part in parts)
        {
            if (IdBases.AssemblyNameOf(part.Loaded) is not { } name)
            {
                SetupLog.Refuse($"could not read the assembly name of {part.Loaded}, which its id base is keyed by");
                return null;
            }
            names.Add(name);
        }
        if (names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } same)
        {
            SetupLog.Refuse($"two targets build an assembly named {same.Key}: the tests could load only one of them");
            return null;
        }

        var bases = IdBases.Assign(
            names.Select((n, k) => (n, parts[k].Catalog.Count == 0 ? 0 : parts[k].Catalog.Max(m => m.Id))));
        var joined = new List<Mutant>();
        var built = new List<BuiltTarget>();
        for (var k = 0; k < parts.Count; k++)
        {
            var idBase = bases.Entries[k].Base;
            joined.AddRange(idBase == 0 ? parts[k].Catalog : parts[k].Catalog.Select(m => m.WithId(m.Id + idBase)));
            built.Add(new BuiltTarget(parts[k].Project, parts[k].TargetFileName, idBase, parts[k].Catalog.Count));
        }
        // Each suite's processes get the bases of the targets they load.
        var suiteBases = builds.Select(b => (IdBases?)bases.Only(b.Parts.Select(
            part => names[parts.FindIndex(x => PathCanon.Comparer.Equals(x.Project, part.Project))]))).ToList();
        return new RunBuild(joined, built, suiteBases,
            InstrumentationRecovery.Combine(parts.Select(p => p.Recovery).ToList()));
    }
}

/// <summary>One target of a run as built: its project, the file the tests load, its id base and its mutant count.
/// </summary>
internal sealed record BuiltTarget(string Project, string TargetFileName, int Base, int Count)
{
    /// <summary>Which of <paramref name="targets"/> (in the run's order) a global mutant id belongs to: the last whose base
    /// is below it, since each target's ids follow the one before's (ADR 0002).</summary>
    public static int IndexOf(IReadOnlyList<BuiltTarget> targets, int mutantId)
    {
        var k = 0;
        while (k + 1 < targets.Count && targets[k + 1].Base < mutantId)
        {
            k++;
        }
        return k;
    }
}

using System.Diagnostics;

namespace Mutato.Cli;

/// <summary>
/// The id base of each instrumented assembly a run's tests load (ADR 0002). Each front-end numbers a target's mutants
/// from 1, so its compiled output doesn't depend on which other targets share the run; the run gives each target a base
/// and a mutant's global id is its target's base plus its local id. Every copy of <see cref="MutantContext"/> shares
/// one active id and one coverage memo, so the bases keep the targets' ranges apart, and packing them end to end keeps
/// the ids as small as one catalog's would be. Every process that runs the suite gets the map
/// (<see cref="MutantContext.IdBasesVariable"/>), and a woven copy it doesn't name fails its tests: an assembly an
/// earlier run instrumented would otherwise score under this run's ids.
/// </summary>
internal sealed class IdBases
{
    readonly (string Assembly, int Base)[] entries;

    IdBases((string Assembly, int Base)[] entries) => this.entries = entries;

    public IReadOnlyList<(string Assembly, int Base)> Entries => entries;

    /// <summary>Bases for <paramref name="targets"/> in the order given (the run's stable order), each target's
    /// range starting after the last id of the one before it.</summary>
    public static IdBases Assign(IEnumerable<(string Assembly, int MaxId)> targets)
    {
        var next = 0;
        var entries = new List<(string, int)>();
        foreach (var (assembly, maxId) in targets)
        {
            entries.Add((assembly, next));
            next = checked(next + Math.Max(maxId, 0));
        }
        return new IdBases([.. entries]);
    }

    /// <summary>These bases for only the assemblies named: what a suite that loads some of the run's targets is given
    /// (ADR 0002). Each keeps its base, so a target's ids are the same in every suite.</summary>
    public IdBases Only(IEnumerable<string> assemblies)
    {
        var names = assemblies.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new IdBases([.. entries.Where(e => names.Contains(e.Assembly))]);
    }

    /// <summary>The bases of a single-target run: its only target at 0, so its ids are its catalog's.</summary>
    public static IdBases Single(string assembly) => new([(assembly, 0)]);

    /// <summary>The value of <see cref="MutantContext.IdBasesVariable"/>, as the runtime reads it.</summary>
    public string Variable => string.Join('|', entries.Select(e => $"{e.Assembly}:{e.Base}"));

    /// <summary>Hands <paramref name="bases"/> to a process that runs the suite; with none (an assembly that couldn't be
    /// read), clears any the caller's shell set, so every base is 0 as before ADR 0002.</summary>
    public static void ApplyTo(ProcessStartInfo psi, IdBases? bases)
    {
        if (bases is null)
        {
            psi.Environment.Remove(MutantContext.IdBasesVariable);
        }
        else
        {
            psi.Environment[MutantContext.IdBasesVariable] = bases.Variable;
        }
    }

    /// <summary>The name the runtime looks itself up by: the assembly's own name, which a project can set apart from
    /// its file name. Null when the file can't be read as an assembly.</summary>
    public static string? AssemblyNameOf(string dll)
    {
        try
        {
            return System.Reflection.AssemblyName.GetAssemblyName(dll).Name;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException
                                      or ArgumentException)
        {
            return null;
        }
    }
}

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Mutato.Cli;

/// <summary>A target source file the test assembly also compiles, and how many of the target's mutants it holds.</summary>
internal sealed record LinkedSource(string File, int Mutants);

/// <summary>
/// Target source files the test project compiles into itself (#572). FluentValidation's tests carry
/// <c>&lt;Compile Include="..\FluentValidation\Internal\ExtensionsInternal.cs"/&gt;</c>: the tests call their own
/// copy, never the target's, so a mutant in that file they check can read as untested. Mutato is right about the target
/// assembly, but a reader takes those survivors for false ones unless the run names the file.
/// </summary>
/// <remarks>The test assembly's own PDB is the record of what it was compiled from. It holds in both build modes,
/// in a build MSBuild skipped as up to date, and for a prebuilt <c>--tests</c> dll, none of which the csc wrapper
/// sees. A file with no method bodies has no PDB document, but it has no mutants worth naming either.</remarks>
internal static partial class LinkedSources
{
    /// <summary>The source files in <paramref name="assembly"/>'s portable PDB, beside it or embedded in it. Empty
    /// when there is none to read (no PDB, a Windows PDB, an unreadable file): the check is advice, never a
    /// failure.</summary>
    public static IReadOnlyList<string> DocumentsOf(string assembly)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(assembly));
            if (!pe.TryOpenAssociatedPortablePdb(
                    assembly, p => File.Exists(p) ? File.OpenRead(p) : null, out var provider, out _)
                || provider is null)
            {
                return [];
            }
            using (provider)
            {
                var md = provider.GetMetadataReader();
                return md.Documents.Select(h => md.GetString(md.GetDocument(h).Name)).ToList();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException
                                      or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>The <paramref name="catalog"/>'s files that are also among <paramref name="testDocuments"/>, most
    /// mutants first.</summary>
    public static IReadOnlyList<LinkedSource> Find(IEnumerable<Mutant> catalog, IEnumerable<string> testDocuments)
    {
        var exact = new HashSet<string>(PathComparer);
        var tails = new List<string>();
        foreach (var doc in testDocuments)
        {
            var slashed = doc.Replace('\\', '/');
            // ContinuousIntegrationBuild maps each source root to /_/ (then /_1/, …): what's left is repo-relative.
            if (SourceRootPrefix().Match(slashed) is { Success: true } m)
            {
                tails.Add("/" + slashed[m.Length..]);
            }
            else if (Path.IsPathRooted(doc))
            {
                exact.Add(Normal(doc));
            }
        }

        bool Linked(string file)
        {
            var normal = Normal(file);
            return exact.Contains(normal) || tails.Exists(t => normal.EndsWith(t, PathComparison));
        }

        return catalog
            .Where(m => m.Source is not null)
            .GroupBy(m => m.Source!.File, PathComparer)
            .Where(g => Linked(g.Key))
            .Select(g => new LinkedSource(g.Key, g.Count()))
            .OrderByDescending(l => l.Mutants)
            .ThenBy(l => l.File, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>One sentence for the console and the report's trust banner, naming each file relative to
    /// <paramref name="relativeTo"/>.</summary>
    public static string Describe(IReadOnlyList<LinkedSource> linked, string testsName, string relativeTo)
    {
        var files = string.Join(", ", linked.Select(l =>
            $"{Path.GetRelativePath(relativeTo, l.File)} ({l.Mutants} mutant{(l.Mutants == 1 ? "" : "s")})"));
        return $"{testsName} compiles its own copy of {linked.Count} target source file(s): {files}. Where its tests "
            + "call that code directly they run their copy, not the target's, so a survivor or an uncovered mutant in "
            + (linked.Count == 1 ? "it" : "them")
            + " may be tested after all. To score them, drop the <Compile Include> from the test project and let the "
            + "tests call the target (InternalsVisibleTo, if they need its internals).";
    }

    // Case only folds where the file system usually does: on Linux A.cs and a.cs are two files.
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer = StringComparer.FromComparison(PathComparison);

    private static string Normal(string path) => Path.GetFullPath(path).Replace('\\', '/');

    [GeneratedRegex(@"^/_\d*/")]
    private static partial Regex SourceRootPrefix();
}

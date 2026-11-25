using System.Text.RegularExpressions;

namespace Mutato;

/// <summary>One compile of the target that reached csc-mutato in a build: instrumented, or passed through
/// because it was built for another framework than <see cref="InstrumentationRequest.OnlyTargetFramework"/>.
/// <paramref name="Framework"/> is the compile's TargetFrameworkAttribute value ("" when it has none);
/// <paramref name="Output"/> is its output assembly.</summary>
internal sealed record TargetCompile(bool Instrumented, string Framework, string Output);

/// <summary>
/// The compiles of the target in one build, written by csc-mutato beside the catalog and read by the CLI
/// after the build (#605). A test project can reach a multi-targeted target twice, at two frameworks
/// (Parlot.Tests → a netstandard2.0 source generator → Parlot): both compiles used to be instrumented, both
/// wrote the one catalog, and the last to finish won — usually not the build the tests load, so the report
/// pinned every verdict past the first <c>#if</c> on another mutant. Nothing said so. The ledger is what lets
/// the CLI refuse a build where two instrumented compiles shared a catalog, and see which framework the build
/// really compiled when it skipped the one asked for.
///
/// Source-linked into Mutato.Cli and Mutato.CscWrapper, like <see cref="InstrumentationRequest"/>.
/// </summary>
internal static class TargetCompiles
{
    /// <summary>The ledger beside <paramref name="catalogPath"/>: a directory holding one file per compile. Each
    /// wrapper is its own process and two compiles of the target can finish together, so no two of them ever
    /// write the same file (an append to one shared file can land at the same offset and lose a record, and
    /// with it the competing compile the CLI is looking for). The CLI deletes it before each build.</summary>
    public static string PathFor(string catalogPath) => catalogPath + ".compiles";

    /// <summary>Record one compile. A failed write is swallowed like the other sidecars: the compile itself
    /// must never fail over its bookkeeping.</summary>
    public static void Record(string catalogPath, TargetCompile compile)
    {
        var line = $"{(compile.Instrumented ? "instrumented" : "passed")}\t{compile.Framework}\t{compile.Output}\n";
        try
        {
            var dir = Directory.CreateDirectory(PathFor(catalogPath)).FullName;
            File.WriteAllText(Path.Combine(dir, Guid.NewGuid().ToString("N")), line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The compiles recorded beside <paramref name="catalogPath"/>; empty when none wrote one (an
    /// up-to-date target, or a front-end that keeps no ledger).</summary>
    public static IReadOnlyList<TargetCompile> Read(string catalogPath)
    {
        var lines = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(PathFor(catalogPath)))
            {
                lines.AddRange(File.ReadAllLines(file));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return lines.Select(l => l.Split('\t'))
            .Where(f => f.Length == 3 && f[0] is "instrumented" or "passed")
            .Select(f => new TargetCompile(f[0] == "instrumented", f[1], f[2]))
            .ToList();
    }

    public static void Reset(string catalogPath)
    {
        try
        {
            Directory.Delete(PathFor(catalogPath), recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Beside the catalog, persisted with it: the framework of the compile that wrote it ("" when that
    /// compile had no TargetFrameworkAttribute). Unlike the ledger it outlives the build, so a run that reuses
    /// the catalog can still check it against the assembly the tests load.</summary>
    public static string FrameworkPathFor(string catalogPath) => catalogPath + ".framework";

    public static void WriteCatalogFramework(string catalogPath, string framework)
    {
        try
        {
            File.WriteAllText(FrameworkPathFor(catalogPath), framework);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The framework the catalog was written for; "" when unknown (no sidecar, or a compile without
    /// the attribute).</summary>
    public static string CatalogFramework(string catalogPath)
    {
        try
        {
            return File.ReadAllText(FrameworkPathFor(catalogPath)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>The framework a compile builds for, as its TargetFrameworkAttribute names it
    /// (<c>.NETCoreApp,Version=v10.0</c>): the SDK writes that attribute into a generated
    /// <c>&lt;moniker&gt;.AssemblyAttributes.cs</c> among the compile's own sources, and it is the value MSBuild's
    /// TargetFrameworkMoniker holds and the built assembly carries. That makes it a firmer key than the output
    /// path, whose TFM segment a custom OutputPath or the artifacts layout (<c>debug_net10.0</c>) moves or
    /// renames. "" when no such file declares one (GenerateTargetFrameworkAttribute=false).</summary>
    public static string FrameworkOf(IEnumerable<string> sourcePaths)
    {
        foreach (var path in sourcePaths.Where(p =>
                     p.EndsWith(".AssemblyAttributes.cs", StringComparison.OrdinalIgnoreCase)))
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (FrameworkAttribute.Match(text) is { Success: true } m)
            {
                return m.Groups[1].Value;
            }
        }

        return "";
    }

    static readonly Regex FrameworkAttribute =
        new(@"TargetFramework(?:Attribute)?\s*\(\s*""([^""]*)""", RegexOptions.CultureInvariant);

    /// <summary>The instrumented outputs of a build when more than one compile of the target was
    /// instrumented — each overwrote the one catalog, so it describes whichever finished last; empty when the
    /// catalog has one author.</summary>
    public static IReadOnlyList<string> CompetingOutputs(IReadOnlyList<TargetCompile> compiles)
    {
        var outputs = compiles.Where(c => c.Instrumented).Select(c => c.Output)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return outputs.Count > 1 ? outputs : [];
    }

    /// <summary>The framework to rebuild the target for, or null when this build's catalog can stand. The tests
    /// load <paramref name="loaded"/>; a compile of that framework that passed through means they would run an
    /// uninstrumented assembly against some other compile's catalog, or against none (an explicit --tf the tests
    /// don't load, #522's shape; or a source edit after such a run, when the reused stamp still names the --tf).
    /// When the loaded framework is unknown, a build that left no catalog and passed through compiles of exactly
    /// one framework names that one.</summary>
    public static string? RebuildFor(IReadOnlyList<TargetCompile> compiles, string loaded, bool hasCatalog)
    {
        if (loaded.Length > 0)
        {
            return compiles.Any(
                c => !c.Instrumented && string.Equals(c.Framework, loaded, StringComparison.OrdinalIgnoreCase))
                ? loaded
                : null;
        }

        if (hasCatalog || compiles.Count == 0 || compiles.Any(c => c.Instrumented))
        {
            return null;
        }

        var frameworks = compiles.Select(c => c.Framework).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return frameworks is [{ Length: > 0 } only] ? only : null;
    }
}

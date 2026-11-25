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
    /// <summary>The ledger beside <paramref name="catalogPath"/>. The CLI deletes it before each build.</summary>
    public static string PathFor(string catalogPath) => catalogPath + ".compiles";

    /// <summary>Append one compile. Each wrapper is its own process and two compiles can finish together, so
    /// a record is one line written in one append; a failed write is swallowed like the other sidecars (the
    /// compile itself must never fail over its bookkeeping).</summary>
    public static void Record(string catalogPath, TargetCompile compile)
    {
        var line = $"{(compile.Instrumented ? "instrumented" : "passed")}\t{compile.Framework}\t{compile.Output}\n";
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var fs = new FileStream(PathFor(catalogPath), FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite);
                var bytes = System.Text.Encoding.UTF8.GetBytes(line);
                fs.Write(bytes, 0, bytes.Length);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(20 * (attempt + 1)); // another compile holds it (Windows sharing)
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    /// <summary>The compiles recorded beside <paramref name="catalogPath"/>; empty when none wrote one (an
    /// up-to-date target, or a front-end that keeps no ledger).</summary>
    public static IReadOnlyList<TargetCompile> Read(string catalogPath)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(PathFor(catalogPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return lines.Select(l => l.Split('\t'))
            .Where(f => f.Length == 3 && f[0] is "instrumented" or "passed")
            .Select(f => new TargetCompile(f[0] == "instrumented", f[1], f[2]))
            .ToList();
    }

    public static void Reset(string catalogPath)
    {
        try
        {
            File.Delete(PathFor(catalogPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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

    /// <summary>The one framework the build compiled the target for when it compiled none for the framework
    /// asked: every compile of the target was passed through, all for this framework. Null otherwise.</summary>
    public static string? OnlyOtherFramework(IReadOnlyList<TargetCompile> compiles)
    {
        if (compiles.Count == 0 || compiles.Any(c => c.Instrumented))
        {
            return null;
        }

        var frameworks = compiles.Select(c => c.Framework).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return frameworks is [{ Length: > 0 } only] ? only : null;
    }
}

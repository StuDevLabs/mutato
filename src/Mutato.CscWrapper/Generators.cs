using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

/// <summary>
/// Runs the rsp's source generators over the analysis compilation. The real csc runs
/// generators during emit, so generated partial implementations (LoggerMessage stubs,
/// GeneratedRegex, JSON codegen, ...) exist in the produced assembly but NOT in the
/// wrapper's re-created compilation. Without them, every file that declares a
/// generator-backed partial carries phantom errors (CS8795 partial-lacks-implementation
/// and its cascade), the semantic model degrades there, and the backstop — which reverts
/// a file on any unattributable error — silently drops every mutant in those files
/// (first seen on Brighter's CommandProcessor: 0 of its mutants survived the prune).
/// Running the generators here makes the analysis compilation match what csc compiles.
/// </summary>
static class Generators
{
    public static CSharpCompilation Run(CSharpCompilation comp, CommandLineArguments parsed, string baseDir,
        CSharpParseOptions parseOptions, Action<string> log)
    {
        try
        {
            var loader = new PathLoader();
            var generators = new List<ISourceGenerator>();
            foreach (var ar in parsed.AnalyzerReferences)
            {
                try
                {
                    var path = Path.GetFullPath(ar.FilePath, baseDir);
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    generators.AddRange(new AnalyzerFileReference(path, loader).GetGenerators(LanguageNames.CSharp));
                }
                catch
                {
                    // diagnostics-only analyzer, or one built against an incompatible
                    // Roslyn — skip it; worst case is today's behavior for its files.
                }
            }
            if (generators.Count == 0)
            {
                return comp;
            }

            var driver = CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions);
            driver.RunGeneratorsAndUpdateCompilation(comp, out var updated, out _);
            int added = updated.SyntaxTrees.Count() - comp.SyntaxTrees.Count();
            if (added > 0)
            {
                log($"[csc-mutato] {generators.Count} source generator(s) contributed {added} tree(s)");
            }

            return (CSharpCompilation)updated;
        }
        catch (Exception e)
        {
            log($"[csc-mutato] generator pass skipped: {e.Message}");
            return comp;
        }
    }

    private sealed class PathLoader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
    }
}

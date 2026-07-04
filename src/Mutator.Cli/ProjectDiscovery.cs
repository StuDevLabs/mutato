using System.Xml.Linq;

namespace Mutator.Cli;

// Zero-config first-run UX: when the user runs `mutate` in a repo with no --project /
// --tests / --tests-project and no config, find the obvious (target, test) csproj pair.
//
// Heuristics, cheapest-signal-first:
//   * a project is a TEST project if it sets <IsTestProject>true</IsTestProject>, or
//     references a known test framework package, or its name ends in Test/Tests.
//   * the target is the test project's single non-test ProjectReference; failing that,
//     the single non-test project in the tree.
// Anything ambiguous → return null and print the candidates so the user can pick.
public static class ProjectDiscovery
{
    public sealed record Pair(string Project, string TestsProject);

    static readonly string[] TestPackagePrefixes =
        ["xunit", "TUnit", "MSTest", "NUnit", "Microsoft.NET.Test.Sdk"];

    public static Pair? Discover(string root, TextWriter err)
    {
        var csprojs = Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(p => !IsUnderDir(p, "bin") && !IsUnderDir(p, "obj"))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (csprojs.Count == 0)
        {
            err.WriteLine($"no .csproj found under {root}");
            return null;
        }

        var tests = csprojs.Where(IsTestProject).ToList();
        var targets = csprojs.Where(p => !IsTestProject(p)).ToList();
        if (tests.Count == 0)
        {
            err.WriteLine($"no test project found under {root}");
            return null;
        }

        // Prefer a test project that references exactly one non-test project.
        var pairs = tests
            .Select(t => (test: t, refs: ProjectRefs(t).Where(r => !IsTestProject(r)).ToList()))
            .Where(x => x.refs.Count == 1)
            .Select(x => new Pair(x.refs[0], x.test))
            .ToList();
        if (pairs.Count == 1)
        {
            return pairs[0];
        }

        // Several candidates: a test project that opted into the hooks package
        // (DotNetMutate.Testing) is the strongest signal the user means THAT one.
        if (pairs.Count > 1 && pairs.Where(p => HasHooksPackage(p.TestsProject)).ToList() is [var opted])
        {
            return opted;
        }

        // Otherwise the single-test / single-target shape.
        if (pairs.Count == 0 && tests.Count == 1 && targets.Count == 1)
        {
            return new Pair(targets[0], tests[0]);
        }

        err.WriteLine("could not auto-select a project/test pair — specify --project and --tests-project (or a config). Candidates:");
        foreach (var t in tests)
        {
            err.WriteLine($"    test  : {Rel(root, t)}");
        }

        foreach (var t in targets)
        {
            err.WriteLine($"    target: {Rel(root, t)}");
        }

        return null;
    }

    static bool IsTestProject(string csproj)
    {
        try
        {
            var doc = XDocument.Load(csproj);
            if (doc.Descendants().Any(e => e.Name.LocalName == "IsTestProject"
                    && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            var refs = doc.Descendants()
                .Where(e => e.Name.LocalName is "PackageReference")
                .Select(e => (string?)e.Attribute("Include") ?? "");
            if (refs.Any(r => TestPackagePrefixes.Any(p => r.StartsWith(p, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }
        catch { /* fall through to the name heuristic */ }
        var name = Path.GetFileNameWithoutExtension(csproj);
        return name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Test", StringComparison.OrdinalIgnoreCase);
    }

    // The target for a known test project: its single non-test ProjectReference.
    // (Used when only --tests-project is given, e.g. by the hooks package's
    // /t:Mutate target, which runs from the test project's own directory.)
    public static string? TargetForTests(string testsProject) =>
        ProjectRefs(testsProject).Where(r => !IsTestProject(r)).ToList() is [var only] ? only : null;

    // Opted into mutation testing: references the DotNetMutate.Testing hooks package
    // (whose buildTransitive props set DotNetMutateAttached=true; reading the
    // PackageReference from the XML avoids an MSBuild evaluation here).
    public static bool HasHooksPackage(string csproj)
    {
        try
        {
            return XDocument.Load(csproj).Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Any(e => string.Equals((string?)e.Attribute("Include"), "DotNetMutate.Testing",
                    StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    static IEnumerable<string> ProjectRefs(string csproj)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(csproj);
        }
        catch { yield break; }
        var dir = Path.GetDirectoryName(csproj)!;
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            if ((string?)e.Attribute("Include") is { } inc)
            {
                yield return Path.GetFullPath(Path.Combine(dir, inc.Replace('\\', Path.DirectorySeparatorChar)));
            }
        }
    }

    static bool IsUnderDir(string path, string dir) =>
        path.Contains($"{Path.DirectorySeparatorChar}{dir}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    static string Rel(string root, string p) => Path.GetRelativePath(root, p);
}

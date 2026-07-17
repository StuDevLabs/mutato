using System.Xml.Linq;

namespace Mutato.Cli;

// Zero-config first-run UX: when the user runs `mutato` in a repo with no --project /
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
        // (Mutato.Testing) is the strongest signal the user means THAT one.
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

    // Opted into mutation testing: references the Mutato.Testing hooks package
    // (whose buildTransitive props set MutatoAttached=true; reading the
    // PackageReference from the XML avoids an MSBuild evaluation here).
    public static bool HasHooksPackage(string csproj)
    {
        try
        {
            return XDocument.Load(csproj).Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Any(e => string.Equals((string?)e.Attribute("Include"), "Mutato.Testing",
                    StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    // A test project can pin which TFM of a multi-target ProjectReference it consumes, via
    // SetTargetFramework / AdditionalProperties / Properties metadata carrying
    // "TargetFramework=<tfm>" (e.g. AesExtra's UnitTests reference AdditionalProperties=
    // "TargetFramework=netstandard2.0" against a netstandard2.0;net8.0 lib). Return that
    // pinned TFM for the reference to <targetProject>, or null. mutato honours it over the
    // library's max so the instrumented obj path matches what the test actually builds — else
    // it derives a phantom obj/<max>/ path, leaves the real (pinned) assembly up-to-date, and
    // the target's Csc is skipped -> "no mutant catalog" (#78).
    public static string? PinnedTargetTf(string testsProject, string targetProject)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(testsProject);
        }
        catch { return null; }

        var dir = Path.GetDirectoryName(testsProject)!;
        var wanted = Path.GetFullPath(targetProject);
        foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            if ((string?)e.Attribute("Include") is not { } inc)
            {
                continue;
            }

            var refPath = Path.GetFullPath(Path.Combine(dir, inc.Replace('\\', Path.DirectorySeparatorChar)));
            if (!string.Equals(refPath, wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The TFM-carrying property can be an attribute or a child element.
            foreach (var meta in new[] { "SetTargetFramework", "AdditionalProperties", "Properties" })
            {
                var raw = (string?)e.Attribute(meta)
                    ?? (string?)e.Elements().FirstOrDefault(c => c.Name.LocalName == meta);
                if (TfmFromProps(raw) is { } tfm)
                {
                    return tfm;
                }
            }
        }

        return null;
    }

    // Pull "TargetFramework=<tfm>" out of a ';'-separated MSBuild property string.
    static string? TfmFromProps(string? props) =>
        props?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .Where(kv => kv.Length == 2 && kv[0].Trim().Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv[1].Trim())
            .FirstOrDefault(t => t.Length > 0);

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

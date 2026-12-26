using System.Xml.Linq;

namespace Cli.Tests;

/// <summary>
/// Since ADR 0003 the worker runs inside the suite's own process. Anything mutato loads there sits beside the
/// suite's own assemblies, and a package it carried could collide with the suite's copy, which is the bug class the
/// ADR retired. So the projects that load in a suite's process take no
/// packages, except each driver's test framework at the oldest version mutato supports; a driver binds the suite's
/// newer copy at run time. These tests read the project files, so a new reference fails here before it ships.
/// renovate.json keeps the driver versions out of updates; these tests also catch a hand edit.
/// </summary>
public class SuiteSideReferencesTests
{
    /// <summary>Every src/ project that loads in a suite's process, and the packages it may reference at exactly
    /// these versions. The driver versions are minimums: raising one drops every suite older than the new version.
    /// </summary>
    static readonly Dictionary<string, Dictionary<string, string>> SuiteSide = new(StringComparer.Ordinal)
    {
        ["Mutato.Agent"] = [],
        ["Mutato.Runtime"] = [],
        ["Mutato.HostContract"] = [],
        ["Mutato.Testing"] = [],
        ["Mutato.MtpDriver"] = new()
        {
            ["Microsoft.Testing.Platform"] = "2.3.1",
            ["Microsoft.Testing.Extensions.TrxReport.Abstractions"] = "2.3.1",
        },
        ["Mutato.XunitDriver"] = new()
        {
            ["xunit.v3.extensibility.core"] = "4.0.0",
            ["xunit.v3.runner.common"] = "4.0.0",
        },
        ["Mutato.Xunit3Driver"] = new()
        {
            ["xunit.v3.extensibility.core"] = "3.0.0",
            ["xunit.v3.runner.common"] = "3.0.0",
        },
        ["Mutato.Xunit2Driver"] = new() { ["xunit.abstractions"] = "2.0.3" },
        ["Mutato.VsTestDriver"] = new() { ["Microsoft.TestPlatform.ObjectModel"] = "17.0.0" },
    };

    /// <summary>Analyzers a suite-side project may reference: they run in the compiler and ship nothing, so long as
    /// the reference keeps them private.</summary>
    static readonly HashSet<string> BuildOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.CodeAnalysis.BannedApiAnalyzers",
    };

    [Test]
    public async Task Suite_side_projects_reference_only_their_minimum_framework_versions()
    {
        var problems = new List<string>();
        foreach (var (name, allowed) in SuiteSide)
        {
            var project = ProjectFile(name);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var reference in Items(project, "PackageReference"))
            {
                var id = (string?)reference.Attribute("Include") ?? (string?)reference.Attribute("Update") ?? "";
                var version = (string?)reference.Attribute("Version") ?? (string?)reference.Element("Version") ?? "";
                if (BuildOnly.Contains(id) && string.Equals((string?)reference.Attribute("PrivateAssets"), "all",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                seen.Add(id);
                if (!allowed.TryGetValue(id, out var expected))
                {
                    problems.Add($"{name} references {id} {version}: it would load in the suite's process.");
                }
                else if (version != expected)
                {
                    problems.Add(
                        $"{name} references {id} {version}, not {expected}: the driver binds the suite's own copy, so "
                            + "this version is the oldest suite mutato can run. Change it here and in the driver "
                            + "together, and only on purpose.");
                }
            }
            problems.AddRange(
                allowed.Keys.Where(id => !seen.Contains(id)).Select(id => $"{name} no longer references {id}."));
        }
        await Assert.That(problems).IsEmpty().Because(string.Join(Environment.NewLine, problems));
    }

    [Test]
    public async Task Suite_side_projects_reference_only_each_other()
    {
        var problems = new List<string>();
        foreach (var name in SuiteSide.Keys)
        {
            var project = ProjectFile(name);
            foreach (var reference in Items(project, "ProjectReference"))
            {
                // Project files write the path with backslashes, which Path doesn't split on outside Windows.
                var include = ((string?)reference.Attribute("Include") ?? "").Replace('\\', '/');
                var target = Path.GetFileNameWithoutExtension(include);
                if (!SuiteSide.ContainsKey(target))
                {
                    problems.Add(
                        $"{name} references the project {target}, which isn't suite-side: its packages would load in "
                            + "the suite's process.");
                }
            }
        }
        await Assert.That(problems).IsEmpty().Because(string.Join(Environment.NewLine, problems));
    }

    [Test]
    public async Task No_shared_build_file_adds_a_package_to_src()
    {
        // Directory.Build.props/.targets and Directory.Packages.props apply to every project below them, the agent and
        // the runtime included.
        string[] shared =
        [
            "Directory.Build.props",
            "Directory.Build.targets",
            "Directory.Packages.props",
            "src/Directory.Build.props",
            "src/Directory.Build.targets",
            "src/Directory.Packages.props",
        ];
        var problems = shared
            .Select(path => Path.Combine(VerdictSource.RepoRoot, path))
            .Where(File.Exists)
            .SelectMany(path =>
                Items(path, "PackageReference")
                    .Concat(Items(path, "GlobalPackageReference"))
                    .Concat(Items(path, "PackageVersion"))
                    .Select(item =>
                        $"{Path.GetRelativePath(VerdictSource.RepoRoot, path)} adds {(string?)item.Attribute("Include")}"))
            .ToList();
        await Assert.That(problems).IsEmpty().Because(string.Join(Environment.NewLine, problems));
    }

    static string ProjectFile(string name) => Path.Combine(VerdictSource.RepoRoot, "src", name, name + ".csproj");

    static IEnumerable<XElement> Items(string path, string itemType) =>
        XDocument.Load(path).Descendants().Where(e => e.Name.LocalName == itemType);
}

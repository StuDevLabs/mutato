using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Zero-config discovery's auto-pick: a lone sole-reference test project is committed to only
/// when nothing better-named is in the tree (#390: Kevlar's console stress harness, named
/// Kevlar.StressTests, was paired with the library over Kevlar.Tests).
/// </summary>
public class ProjectDiscoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mutato-discovery-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private string Project(string relDir, string name, string[]? packages = null, string[]? refs = null)
    {
        var p = Path.Combine(_root, relDir, $"{name}.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var items = string.Concat((packages ?? []).Select(x => $"<PackageReference Include=\"{x}\" />"))
            + string.Concat(
                (refs ?? []).Select(
                r => $"<ProjectReference Include=\"{Path.GetRelativePath(Path.GetDirectoryName(p)!, r)}\" />"));
        File.WriteAllText(p,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>{items}</ItemGroup>
            </Project>
            """);
        return p;
    }

    [Test]
    public async Task A_sole_reference_harness_does_not_beat_a_suite_named_for_the_target()
    {
        var lib = Project("src/Kevlar", "Kevlar");
        var analyzers = Project("src/Kevlar.Analyzers", "Kevlar.Analyzers");
        var suite = Project("tests/Kevlar.Tests", "Kevlar.Tests", ["TUnit"], [lib, analyzers]);
        Project("tests/Kevlar.IntegrationTests", "Kevlar.IntegrationTests", ["TUnit"], [lib, analyzers]);
        // A console app: no test framework, one reference, but its name still ends in Tests.
        Project("benchmarks/Kevlar.StressTests", "Kevlar.StressTests", ["Polly"], [lib]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates[0].Pair).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
    }

    [Test]
    public async Task A_sole_reference_suite_named_for_its_target_is_still_picked()
    {
        var lib = Project("src/Foo", "Foo");
        var other = Project("src/Foo.Extras", "Foo.Extras");
        var suite = Project("test/Foo.Tests", "Foo.Tests", ["xunit.v3"], [lib]);
        Project("test/Foo.Extras.Tests", "Foo.Extras.Tests", ["xunit.v3"], [lib, other]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
    }

    [Test]
    public async Task A_sole_reference_suite_is_picked_when_no_other_suite_is_named_for_a_target()
    {
        var lib = Project("src/Engine", "Engine");
        var other = Project("src/Engine.Io", "Engine.Io");
        var suite = Project("tests/UnitTests", "UnitTests", ["NUnit"], [lib]);
        Project("tests/Smoke", "Smoke", ["NUnit"], [lib, other]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
    }

    [Test]
    public async Task A_suite_named_for_its_target_ranks_first_even_with_no_project_reference()
    {
        // Foo.Tests consumes Foo as a package, so it has no ProjectReference; the harness has the
        // sole reference and a name prefix, which together must not outrank the exact name.
        var lib = Project("src/Foo", "Foo");
        var suite = Project("tests/Foo.Tests", "Foo.Tests", ["xunit.v3", "Foo"]);
        Project("bench/Foo.StressTests", "Foo.StressTests", ["Polly"], [lib]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates[0].Pair).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
    }

    [Test]
    public async Task Projects_in_nested_worktrees_and_dot_directories_are_not_discovered()
    {
        var lib = Project("src/Foo", "Foo");
        var suite = Project("tests/Foo.Tests", "Foo.Tests", ["xunit.v3"], [lib]);
        // A linked worktree marks its root with a .git FILE; a nested clone or submodule with a directory.
        foreach (var (dir, marker) in new[] { ("worktrees/feature", "file"), ("vendor/clone", "dir") })
        {
            var dupLib = Project($"{dir}/src/Foo", "Foo");
            Project($"{dir}/tests/Foo.Tests", "Foo.Tests", ["xunit.v3"], [dupLib]);
            if (marker == "file")
            {
                File.WriteAllText(Path.Combine(_root, dir, ".git"), "gitdir: /elsewhere/.git/worktrees/feature");
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(_root, dir, ".git"));
            }
        }
        var hiddenLib = Project(".claude/worktrees/agent/src/Foo", "Foo");
        Project(".claude/worktrees/agent/tests/Foo.Tests", "Foo.Tests", ["xunit.v3"], [hiddenLib]);
        Project("src/Foo/bin/Debug/Foo", "Copied");
        Project("web/node_modules/pkg", "Pkg");

        await Assert.That(ProjectDiscovery.FindProjects(_root).Order().ToList())
            .IsEquivalentTo(new[] { lib, suite }.Order().ToList());
        await Assert.That(ProjectDiscovery.Analyze(_root).Auto).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
        // Run from inside a worktree that itself sits under a dot-directory, discovery still sees that worktree.
        await Assert.That(ProjectDiscovery.FindProjects(Path.Combine(_root, ".claude/worktrees/agent")))
            .Contains(hiddenLib);
    }
}

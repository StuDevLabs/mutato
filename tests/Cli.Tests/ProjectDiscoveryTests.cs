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

    private string Write(string relPath, string content)
    {
        var p = Path.Combine(_root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    /// <summary>Tomlyn a7bb7a0's shape (#765): the suite takes the source generator as an analyzer that it also
    /// references, and Tomlyn.AotTests is a console app that AOT-publishes the library, named like a suite.</summary>
    private (string Lib, string Gen, string Suite, string Aot) TomlynRepo()
    {
        var lib = Project("src/Tomlyn", "Tomlyn");
        var gen = Project("src/Tomlyn.SourceGeneration", "Tomlyn.SourceGeneration");
        var suite = Write("src/Tomlyn.Tests/Tomlyn.Tests.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="nunit" />
                <PackageReference Include="NUnit3TestAdapter" />
                <PackageReference Include="Microsoft.NET.Test.Sdk" />
                <ProjectReference Include="..\Tomlyn\Tomlyn.csproj" />
                <ProjectReference Include="..\Tomlyn.SourceGeneration\Tomlyn.SourceGeneration.csproj"
                                  OutputItemType="Analyzer" ReferenceOutputAssembly="true" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """);
        var aot = Write("src/Tomlyn.AotTests/Tomlyn.AotTests.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><PublishAot>true</PublishAot></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Tomlyn\Tomlyn.csproj" />
                <ProjectReference Include="..\Tomlyn.SourceGeneration\Tomlyn.SourceGeneration.csproj"
                                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
              </ItemGroup>
            </Project>
            """);
        // The central package versions name nunit for every project: no project references it by being in this file.
        Write("src/Directory.Packages.props",
            """<Project><ItemGroup><PackageVersion Include="nunit" Version="4.6.1" /></ItemGroup></Project>""");
        Project("src/Tomlyn.Benchmarks", "Tomlyn.Benchmarks", ["BenchmarkDotNet"], [lib]);
        return (lib, gen, suite, aot);
    }

    [Test]
    public async Task A_project_only_named_like_a_suite_is_offered_as_neither_suite_nor_target()
    {
        var (lib, _, suite, aot) = TomlynRepo();

        var a = ProjectDiscovery.Analyze(_root);
        var picked = ProjectPicker.ForRun(_root, TextWriter.Null);

        await Assert.That(a.Tests).IsEquivalentTo(new[] { suite });
        await Assert.That(a.Targets).DoesNotContain(aot);
        await Assert.That(picked).IsNotNull();
        await Assert.That(picked!.Suites).IsEquivalentTo(new[] { suite });
        await Assert.That(picked.Targets).IsEquivalentTo(new[] { lib });
        await Assert.That(ProjectDiscovery.SuitesFor([lib], _root)).IsEquivalentTo(new[] { suite });
        await Assert.That(ProjectDiscovery.InitLists(_root).Suites.Select(s => s.Path)).IsEquivalentTo(new[] { suite });
    }

    /// <summary>#861 review: MSBuild splits a literal Include on ';', so each package of the list counts on its own: an
    /// assertion package listed beside another is still no framework, and a framework anywhere in the list still is.</summary>
    [Test]
    public async Task Each_package_of_a_literal_include_list_counts_on_its_own()
    {
        var lib = Project("src/Lib", "Lib");
        var snippets = Project("src/Snippets", "Snippets", ["xunit.assert;Shouldly"], [lib]);
        var suite = Project("test/Lib.Specs", "Lib.Specs", ["xunit.assert; xunit.v3"], [lib]);

        await Assert.That(ProjectDiscovery.IsTestProject(snippets)).IsFalse();
        await Assert.That(ProjectDiscovery.HasTestFramework(snippets)).IsFalse();
        await Assert.That(ProjectDiscovery.IsTestProject(suite)).IsTrue();
        await Assert.That(ProjectDiscovery.HasTestFramework(suite)).IsTrue();
    }

    /// <summary>#852 (Fences' docs snippets): an assertion library or a framework's analyzers run no test, so alone they
    /// make no suite; beside the framework they change nothing.</summary>
    [Test]
    [Arguments("xunit.assert")]
    [Arguments("xunit.v3.assert")]
    [Arguments("xunit.v3.assert.source")]
    [Arguments("xunit.analyzers")]
    [Arguments("TUnit.Assertions")]
    [Arguments("NUnit.Analyzers")]
    [Arguments("MSTest.Analyzers")]
    public async Task An_assertion_or_analyzer_package_alone_is_no_test_framework(string package)
    {
        var lib = Project("src/Lib", "Lib");
        var snippets = Project("src/Snippets", "Snippets", [package, "Shouldly", "FluentAssertions"], [lib]);
        var suite = Project("test/Lib.Specs", "Lib.Specs", [package, "xunit.v3"], [lib]);

        await Assert.That(ProjectDiscovery.IsTestProject(snippets)).IsFalse();
        await Assert.That(ProjectDiscovery.HasTestFramework(snippets)).IsFalse();
        await Assert.That(ProjectDiscovery.IsTestProject(suite)).IsTrue();
        await Assert.That(ProjectDiscovery.HasTestFramework(suite)).IsTrue();
    }

    [Test]
    public async Task A_suite_whose_framework_comes_from_elsewhere_in_its_build_is_still_a_suite()
    {
        // Cronos' shape: the test framework comes in through a Directory.Build.props above the suite.
        var lib = Project("src/Cronos", "Cronos");
        Write("tests/Directory.Build.props",
            """<Project><ItemGroup><PackageReference Include="xunit" /></ItemGroup></Project>""");
        var props = Project("tests/Cronos.Tests", "Cronos.Tests", refs: [lib]);
        // ... through a file its project imports.
        Write("build/Testing.props",
            """<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>""");
        var import = Write("other/Cronos.ImportTests/Cronos.ImportTests.csproj",
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(MSBuildThisFileDirectory)../../build/Testing.props" />
              <ItemGroup><ProjectReference Include="../../src/Cronos/Cronos.csproj" /></ItemGroup>
            </Project>
            """);
        // ... from the MSTest SDK.
        var sdk = Write("other/Cronos.SdkTests/Cronos.SdkTests.csproj",
            """
            <Project Sdk="MSTest.Sdk/3.6.1">
              <ItemGroup><ProjectReference Include="../../src/Cronos/Cronos.csproj" /></ItemGroup>
            </Project>
            """);
        // ... and through a test helper project it references.
        var helper = Project("other/Cronos.Testing", "Cronos.Testing", ["xunit.v3"], [lib]);
        var shared = Project("other/Cronos.SharedTests", "Cronos.SharedTests", refs: [lib, helper]);
        // ... through a helper whose framework comes from the build files above the helper, not above the suite.
        Write("helpers/Directory.Build.props",
            """<Project><ItemGroup><PackageReference Include="NUnit" /></ItemGroup></Project>""");
        var plainHelper = Project("helpers/Cronos.Fixtures", "Cronos.Fixtures");
        var viaHelper = Project("other/Cronos.HelperTests", "Cronos.HelperTests", refs: [lib, plainHelper]);
        // ... and through a file an import names by the importing project's directory, as MSBuild binds it.
        Write("build/Nested.props",
            """<Project><Import Project="$(MSBuildProjectDirectory)/Framework.props" /></Project>""");
        Write("other/Cronos.NestedTests/Framework.props",
            """<Project><ItemGroup><PackageReference Include="xunit" /></ItemGroup></Project>""");
        var nested = Write("other/Cronos.NestedTests/Cronos.NestedTests.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="../../build/Nested.props" />
              <ItemGroup><ProjectReference Include="../../src/Cronos/Cronos.csproj" /></ItemGroup>
            </Project>
            """);

        // The helper is no suite itself, framework or not: a *.Testing project is a library for writing tests (#824).
        await Assert.That(ProjectDiscovery.SuitesFor([lib], _root)).IsEquivalentTo(
            new[] { props, import, sdk, shared, viaHelper, nested }.Select(PathCanon.Full));
    }

    [Test]
    public async Task A_shared_import_is_read_again_for_each_project_that_imports_it()
    {
        // A Directory.Build.props both projects share imports a file beside the project being built: only the helper
        // has one, and that is where the suite's framework comes from. Reading the shared file once for the suite must
        // not leave the helper's own reading of it unread.
        var lib = Project("src/Foo", "Foo");
        Write("shared/Directory.Build.props",
            """<Project><Import Project="$(MSBuildProjectDirectory)/Framework.props" Condition="Exists('$(MSBuildProjectDirectory)/Framework.props')" /></Project>""");
        Write("shared/Foo.Support/Framework.props",
            """<Project><ItemGroup><PackageReference Include="xunit" /></ItemGroup></Project>""");
        var support = Project("shared/Foo.Support", "Foo.Support", refs: [lib]);
        var suite = Project("shared/Foo.Tests", "Foo.Tests", refs: [lib, support]);

        await Assert.That(ProjectDiscovery.SuitesFor([lib], _root)).Contains(PathCanon.Full(suite));
    }

    [Test]
    public async Task A_suite_alone_derives_its_target_past_a_generator_it_takes_as_an_analyzer()
    {
        // --test-project src/Tomlyn.Tests with no --project (#765): the generator is no candidate target.
        var (lib, gen, suite, _) = TomlynRepo();

        await Assert.That(ProjectDiscovery.TargetForTests(suite)).IsEqualTo(lib);

        // A suite whose only reference is the generator, taken as an analyzer, still tests the generator.
        var genSuite = Write("src/Tomlyn.SourceGeneration.Tests/Tomlyn.SourceGeneration.Tests.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="nunit" />
                <ProjectReference Include="..\Tomlyn.SourceGeneration\Tomlyn.SourceGeneration.csproj"
                                  OutputItemType="Analyzer" ReferenceOutputAssembly="true" />
              </ItemGroup>
            </Project>
            """);
        await Assert.That(ProjectDiscovery.TargetForTests(genSuite)).IsEqualTo(gen);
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
    public async Task Benchmark_and_sample_projects_rank_after_every_other_pair()
    {
        // #614, YamlDotNet's shape: a samples app that references xunit and the library alone
        // outscored a real suite that references the library among others.
        var lib = Project("YamlDotNet", "YamlDotNet");
        var gen = Project("YamlDotNet.Generator", "YamlDotNet.Generator");
        var suite = Project("YamlDotNet.Test", "YamlDotNet.Test", ["xunit"], [lib, gen]);
        var fsharp = Project("YamlDotNet.Fsharp.Test", "YamlDotNet.Fsharp.Test", ["xunit"], [lib, gen]);
        var samples = Project("YamlDotNet.Samples", "YamlDotNet.Samples", ["xunit"], [lib, suite]);
        // Parlot's shape: the suite references a benchmarks console app, which is no test project.
        var bench = Project("YamlDotNet.Benchmarks", "YamlDotNet.Benchmarks", ["BenchmarkDotNet"], [lib]);
        File.WriteAllText(suite, File.ReadAllText(suite).Replace(
            "</ItemGroup>", $"<ProjectReference Include=\"../YamlDotNet.Benchmarks/YamlDotNet.Benchmarks.csproj\" /></ItemGroup>"));
        // A library whose name merely ends in lower-case "sample" is no harness.
        var resample = Project("YamlDotNet.Resample", "YamlDotNet.Resample");
        Project("YamlDotNet.Resample.Tests", "YamlDotNet.Resample.Tests", ["xunit"], [resample, lib]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates[0].Pair).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
        var harness = a
            .Candidates
            .Where(c => c.Reason.Contains("benchmark/sample project"))
            .Select(c => c.Pair)
            .ToList();
        await Assert.That(harness).IsEquivalentTo(
            new[] { new ProjectDiscovery.Pair(lib, samples), new ProjectDiscovery.Pair(bench, suite) });
        await Assert.That(a.Candidates.TakeLast(harness.Count).Select(c => c.Pair)).IsEquivalentTo(harness);
        await Assert.That(a.Candidates.Select(c => c.Pair)).Contains(new ProjectDiscovery.Pair(lib, fsharp));
    }

    [Test]
    public async Task A_sole_reference_benchmarks_suite_does_not_block_the_auto_pick()
    {
        // #614, Superpower's shape: the benchmarks reference xunit and the library alone, as the suite does.
        var lib = Project("src/Superpower", "Superpower");
        var suite = Project("test/Superpower.Tests", "Superpower.Tests", ["xunit"], [lib]);
        Project("test/Superpower.Benchmarks", "Superpower.Benchmarks", ["xunit", "BenchmarkDotNet"], [lib]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
    }

    [Test]
    public async Task A_lone_benchmarks_suite_is_offered_not_auto_picked()
    {
        var lib = Project("src/Foo", "Foo");
        var bench = Project("bench/Foo.Benchmarks", "Foo.Benchmarks", ["xunit", "BenchmarkDotNet"], [lib]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates.Select(c => c.Pair)).IsEquivalentTo(new[]
        {
            new ProjectDiscovery.Pair(lib, bench)
        });
    }

    [Test]
    public async Task A_lone_suite_and_a_lone_library_are_still_auto_picked()
    {
        var lib = Project("src/Foo", "Foo");
        var suite = Project("test/Checks", "Checks", ["xunit"], [lib]);

        await Assert.That(ProjectDiscovery.Analyze(_root).Auto).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
    }

    /// <summary>#852: the same shape with a suite that references no project takes the library as a package, and its
    /// build compiles nothing to mutate: offered, never auto-picked.</summary>
    [Test]
    public async Task A_lone_suite_that_references_no_project_is_offered_but_not_auto_picked()
    {
        var lib = Project("src/Foo", "Foo");
        var suite = Project("test/Checks", "Checks", ["xunit"]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates.Single().Pair).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
        await Assert.That(a.Candidates.Single().NoReference).IsTrue();
    }

    /// <summary>#861 review: a suite that reaches its library only through a framework-free project named like a suite
    /// references a project all the same, so the one-suite, one-library repo still settles on it.</summary>
    [Test]
    public async Task A_suite_that_reaches_its_library_through_a_shared_test_project_is_no_package_suite()
    {
        var lib = Project("src/Lib", "Lib");
        var shared = Project("test/Shared.Tests", "Shared.Tests", refs: [lib]);
        var suite = Project("test/Lib.Tests", "Lib.Tests", ["xunit"], [shared]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
        await Assert.That(ProjectDiscovery.NoReferenceReason(a)).IsNull();
    }

    /// <summary>#861 review: a reference that only orders the build (ReferenceOutputAssembly="false") reaches nothing.
    /// </summary>
    [Test]
    public async Task A_build_order_reference_is_no_reach()
    {
        var lib = Project("src/Lib", "Lib");
        var suite = Project("test/Lib.Tests", "Lib.Tests", ["xunit"]);
        File.WriteAllText(suite, File.ReadAllText(suite).Replace("</Project>",
            $"""<ItemGroup><ProjectReference Include="{lib}" ReferenceOutputAssembly="false" /></ItemGroup></Project>"""));

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates.Single().NoReference).IsTrue();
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
    public async Task A_suite_named_for_its_target_outranks_a_sole_reference_harness()
    {
        // #390: the harness has the sole reference and a name prefix, which together must not
        // outrank the exact name.
        var lib = Project("src/Foo", "Foo");
        var other = Project("src/Foo.Io", "Foo.Io");
        var suite = Project("tests/Foo.Tests", "Foo.Tests", ["xunit.v3"], [lib, other]);
        // A harness with a test framework in it: one without is no suite at all (#765).
        var stress = Project("bench/Foo.StressTests", "Foo.StressTests", ["Polly", "xunit"], [lib]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates[0].Pair).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));

        // Taking Foo as a package instead, Foo.Tests can't be run against an instrumented build of it, as its build
        // never compiles Foo: it ranks after the harness that references Foo (#824).
        File.WriteAllText(suite, File.ReadAllText(suite).Replace("<ProjectReference", "<PackageReference"));

        var package = ProjectDiscovery.Analyze(_root);

        await Assert.That(package.Candidates[0].Pair).IsEqualTo(new ProjectDiscovery.Pair(lib, stress));
        await Assert.That(package.Candidates.Single(c => c.Pair.TestsProject == suite).Reason).Contains(
            "no project reference");
    }

    [Test]
    public async Task A_suite_named_for_a_target_it_reaches_through_a_sibling_picks_that_target()
    {
        // FluentValidation 5903fa6 (#570): the suite references only the DI extensions, which
        // reference the core library. The sole direct reference used to win and the extensions
        // were mutated; the suite's name, and what it compiles against, both say the core.
        var core = Project("src/FluentValidation", "FluentValidation");
        var di = Project(
            "src/FluentValidation.DependencyInjectionExtensions", "FluentValidation.DependencyInjectionExtensions",
            refs: [core]);
        var suite = Project(
            "src/FluentValidation.Tests",
            "FluentValidation.Tests",
            ["xunit", "Microsoft.NET.Test.Sdk"],
            [di]);
        // A console app with no test framework: a target, as far as discovery can tell.
        Project(
            "src/FluentValidation.Tests.Benchmarks",
            "FluentValidation.Tests.Benchmarks",
            ["BenchmarkDotNet"],
            [core]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsEqualTo(new ProjectDiscovery.Pair(core, suite));
        // --test-project alone (the hooks package's /t:Mutate) derives the same target.
        await Assert.That(ProjectDiscovery.TargetForTests(suite)).IsEqualTo(core);
    }

    [Test]
    public async Task A_suite_named_for_a_target_it_cannot_reach_asks_with_the_name_match_first()
    {
        // The name and the sole reference disagree and nothing links them (Foo may come in as a
        // package): neither is safe to commit to, so offer both, the name first.
        var lib = Project("src/Foo", "Foo");
        var plugin = Project("src/Foo.Plugin", "Foo.Plugin");
        var suite = Project("tests/Foo.Tests", "Foo.Tests", ["xunit.v3"], [plugin]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates.Select(c => c.Pair)).IsEquivalentTo(
            [new ProjectDiscovery.Pair(lib, suite), new ProjectDiscovery.Pair(plugin, suite)]);
        await Assert.That(a.Candidates[0].Pair).IsEqualTo(new ProjectDiscovery.Pair(lib, suite));
        await Assert.That(ProjectDiscovery.TargetForTests(suite)).IsEqualTo(plugin);
    }

    [Test]
    public async Task A_suite_with_several_references_also_offers_the_target_its_name_reaches_indirectly()
    {
        var core = Project("src/Foo", "Foo");
        var di = Project("src/Foo.DI", "Foo.DI", refs: [core]);
        var json = Project("src/Foo.Json", "Foo.Json", refs: [core]);
        var suite = Project("tests/Foo.Tests", "Foo.Tests", ["NUnit"], [di, json]);

        var a = ProjectDiscovery.Analyze(_root);

        await Assert.That(a.Auto).IsNull();
        await Assert.That(a.Candidates[0].Pair).IsEqualTo(new ProjectDiscovery.Pair(core, suite));
        await Assert.That(a.Candidates[0].Reason).IsEqualTo("name match · indirect reference");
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

    /// <summary>#821: a suite on an adapter that runs its tests in a child process (Fixie) is named before anything
    /// builds, from its own project file or one its build imports.</summary>
    [Test]
    public async Task An_out_of_process_adapter_is_found_in_the_suite_project()
    {
        var lib = Project("source/timewarp-state", "timewarp-state");
        var suite = Project("tests/timewarp-state-tests", "timewarp-state-tests",
            ["Fixie.TestAdapter", "TimeWarp.Fixie", "Shouldly"], [lib]);

        await Assert.That(ProjectDiscovery.OutOfProcessAdapter(suite)).IsEqualTo("Fixie.TestAdapter");
    }

    /// <summary>Only the suite's own unconditional reference is read before the build. One a build file above it, a
    /// <c>Condition</c> or a referenced helper brings in may not reach this suite's build (MSBuild imports only the
    /// nearest Directory.Build.props; a helper can keep its packages private), so it is left to the host gate, which
    /// sees the adapter beside the built tests.</summary>
    [Test]
    public async Task An_adapter_the_suite_may_not_build_with_is_left_to_the_host_gate()
    {
        Write("Directory.Build.props",
            """<Project><ItemGroup><PackageReference Include="Fixie.TestAdapter" /></ItemGroup></Project>""");
        var helper = Write("tests/Helper/Helper.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><PackageReference Include="Fixie.TestAdapter" PrivateAssets="all" /></ItemGroup>
            </Project>
            """);
        var suite = Write("tests/Foo.Tests/Foo.Tests.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="xunit.v3" />
                <PackageReference Include="Fixie.TestAdapter" Condition="'$(MSBuildProjectName)' == 'FixieTests'" />
              </ItemGroup>
              <ItemGroup Condition="'$(UseFixie)' == 'true'">
                <PackageReference Include="Fixie.TestAdapter" />
              </ItemGroup>
              <Choose>
                <When Condition="'$(UseXunit)' != 'false'"><ItemGroup><PackageReference Include="xunit.v3" /></ItemGroup></When>
                <Otherwise><ItemGroup><PackageReference Include="Fixie.TestAdapter" /></ItemGroup></Otherwise>
              </Choose>
              <ItemGroup><ProjectReference Include="../Helper/Helper.csproj" /></ItemGroup>
            </Project>
            """);

        await Assert.That(ProjectDiscovery.OutOfProcessAdapter(suite)).IsNull();
        await Assert.That(ProjectDiscovery.OutOfProcessAdapter(helper)).IsEqualTo("Fixie.TestAdapter");
    }

    [Test]
    public async Task An_in_process_suite_has_no_out_of_process_adapter()
    {
        var lib = Project("src/Foo", "Foo");
        var suite = Project("tests/Foo.Tests", "Foo.Tests",
            ["xunit", "xunit.runner.visualstudio", "Microsoft.NET.Test.Sdk"], [lib]);

        await Assert.That(ProjectDiscovery.OutOfProcessAdapter(suite)).IsNull();
    }
}

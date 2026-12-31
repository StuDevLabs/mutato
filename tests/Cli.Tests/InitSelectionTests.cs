using System.Text.Json;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// `mutato init` asks for targets, then suites (ADR 0002): the two lists and what they check by default, the
/// non-terminal and <c>--yes</c> answers, a Stryker config's test-projects as the second list's default, and the
/// config init writes (a plain string for one value, an array for several). The checklist itself is driven through
/// its state (<see cref="MultiSelect"/>), not a terminal.
/// </summary>
public class InitSelectionTests : IDisposable
{
    private readonly string _root = PathCanon.Full(Directory.CreateTempSubdirectory("mutato-init-select-").FullName);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>A project at <c>relDir/name.csproj</c> (or <c>relDir/name</c> for a name ending in .fsproj); a name ending
    /// in Tests makes it a test project, with a test
    /// framework in it, as discovery offers no suite without one.</summary>
    private string Project(string relDir, string name, params string[] refs)
    {
        var p = Path.Combine(
            _root,
            relDir,
            name.EndsWith(".fsproj", StringComparison.Ordinal) ? name : $"{name}.csproj");
        name = Path.GetFileNameWithoutExtension(p);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var items = string.Concat(refs.Select(r =>
            $"<ProjectReference Include=\"{Path.GetRelativePath(Path.GetDirectoryName(p)!, r)}\" />"))
            + (name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
                ? "<PackageReference Include=\"xunit\" />"
                : "");
        File.WriteAllText(p,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>{items}</ItemGroup>
            </Project>
            """);
        return p;
    }

    /// <summary>On a case-sensitive filesystem, two test projects whose paths differ only in case are two projects:
    /// analysing them, as init's agreement check does, must not fold them into one key.</summary>
    [Test]
    public async Task Test_projects_that_differ_only_in_case_are_analysed_as_two()
    {
        if (PathCanon.Comparer.Equals("a", "A"))
        {
            return; // Windows and macOS: one file.
        }

        var core = Project("src/Core", "Core");
        Project("test/Alpha.Tests", "Alpha.Tests", core);
        Project("test/alpha.tests", "alpha.tests", core);

        var analysis = ProjectDiscovery.Analyze(_root);

        await Assert.That(analysis.Tests.Count).IsEqualTo(2);
    }

    private static string Names(IEnumerable<string> paths) =>
        string.Join(", ", paths.Select(Path.GetFileNameWithoutExtension));

    private static string Names(IEnumerable<ProjectDiscovery.Suite> suites) => Names(suites.Select(s => s.Path));

    /// <summary>A relative path as the printed commands and tables show it: with the platform's separators (the JSON
    /// config keeps forward slashes).</summary>
    private static string Native(string relPath) => Path.Combine(relPath.Split('/'));

    /// <summary>As <see cref="Project"/>, with ReferenceOutputAssembly="false" on every reference: a build-order edge
    /// that never puts the referenced project's output in front of the referencing one.</summary>
    private string BuildOrderOnly(string relDir, string name, params string[] refs)
    {
        var p = Project(relDir, name, refs);
        File.WriteAllText(p, File.ReadAllText(p).Replace("\" />", "\" ReferenceOutputAssembly=\"false\" />"));
        return p;
    }

    // --- List 1 and list 2 defaults ---------------------------------------------------------------

    /// <summary>The plain shape: Foo.Tests is named for Foo, and reaches Foo.Abstractions only through it.</summary>
    [Test]
    public async Task A_suite_named_for_its_target_checks_that_target_and_itself()
    {
        var abstractions = Project("src/Foo.Abstractions", "Foo.Abstractions");
        var foo = Project("src/Foo", "Foo", abstractions);
        Project("test/Foo.Tests", "Foo.Tests", foo);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Foo, Foo.Abstractions");
        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("Foo");
        await Assert.That(Names(lists.DefaultSuites(lists.DefaultTargets))).IsEqualTo("Foo.Tests");
        // Choosing only the project it reaches indirectly still gets a suite: the one that reaches it.
        await Assert.That(Names(lists.DefaultSuites([abstractions]))).IsEqualTo("Foo.Tests");
    }

    /// <summary>The suite named for the library reaches it only through the DI
    /// extensions. Named for it, so checked; a suite that reaches it through the same sibling without the name is
    /// listed unchecked.</summary>
    [Test]
    public async Task A_suite_that_reaches_a_chosen_target_only_indirectly_is_listed_unchecked()
    {
        var fv = Project("src/FluentValidation", "FluentValidation");
        var di = Project(
            "src/FluentValidation.DependencyInjectionExtensions",
            "FluentValidation.DependencyInjectionExtensions",
            fv);
        Project("src/FluentValidation.Tests", "FluentValidation.Tests", di);
        Project("src/Web.Tests", "Web.Tests", di);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("FluentValidation");
        await Assert.That(Names(lists.SuitesFor([fv]))).IsEqualTo("FluentValidation.Tests, Web.Tests");
        await Assert.That(Names(lists.DefaultSuites([fv]))).IsEqualTo("FluentValidation.Tests");
        // Both reference the DI project directly: choosing it checks both.
        await Assert.That(Names(lists.DefaultSuites([di]))).IsEqualTo("FluentValidation.Tests, Web.Tests");
    }

    [Test]
    public async Task Two_suites_for_one_target_are_both_checked_plainest_first()
    {
        var foo = Project("src/Foo", "Foo");
        Project("test/Foo.IntegrationTests", "Foo.IntegrationTests", foo);
        Project("test/Foo.Tests", "Foo.Tests", foo);
        Project("test/Foo.Benchmarks.Tests", "Foo.Benchmarks.Tests", foo);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Foo");
        // The benchmark is offered, never checked.
        await Assert.That(Names(lists.SuitesFor([foo]))).IsEqualTo(
            "Foo.Benchmarks.Tests, Foo.IntegrationTests, Foo.Tests");
        await Assert.That(Names(lists.DefaultSuites([foo]))).IsEqualTo("Foo.Tests, Foo.IntegrationTests");
    }

    /// <summary>As <see cref="Project"/>, with a test framework whatever its name: a suite not named like one.</summary>
    private string Suite(string relDir, string name, params string[] refs)
    {
        var p = Project(relDir, name, refs);
        File.WriteAllText(
            p,
            File.ReadAllText(p).Replace("<ItemGroup>", "<ItemGroup><PackageReference Include=\"NUnit\" />"));
        return p;
    }

    /// <summary>Suites under samples/, playground/ and docs/ are offered, never checked,
    /// nor are the targets only they are named for; the folder counts from the repo root down, so a repo checked out
    /// under a docs folder still has its defaults.</summary>
    [Test]
    [Arguments("")]
    [Arguments("docs/checkout")]
    public async Task Suites_under_samples_playground_or_docs_are_offered_but_never_checked(string under)
    {
        var root = Path.Combine(_root, under);

        string At(string rel) => Path.Combine(under, rel);

        var foo = Project(At("src/Foo"), "Foo");
        var fooTests = Project(At("test/Foo.Tests"), "Foo.Tests", foo);
        var web = Project(At("samples/MinimalWeb"), "MinimalWeb", foo);
        Project(At("samples/MinimalWeb.Tests"), "MinimalWeb.Tests", web);
        Suite(At("docs/Foo.Docs"), "Foo.Docs", foo);
        Suite(At("playground/LoadTest"), "LoadTest", foo);

        var lists = ProjectDiscovery.InitLists(root);

        await Assert.That(Names(lists.Suites)).IsEqualTo("Foo.Docs, Foo.Tests, LoadTest, MinimalWeb.Tests");
        await Assert.That(Names(lists.Suites.Where(s => s.Harness))).IsEqualTo("Foo.Docs, LoadTest, MinimalWeb.Tests");
        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("Foo");
        await Assert.That(Names(lists.DefaultSuites(lists.DefaultTargets))).IsEqualTo("Foo.Tests");
        await Assert.That(Names(ProjectDiscovery.SuitesFor([foo], root))).IsEqualTo("Foo.Tests");
        var picked = ProjectPicker.ForRun(root, new StringWriter());
        await Assert.That(picked!.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([fooTests]);
    }

    /// <summary>A fixture deep under scripts/ is the only suite with one reference and a name match, but it builds only
    /// inside the outer folder's CPM, so the real suite with seven references must win. Either signal leaves it out: its folder (fixtures/, scripts/, testdata/), or
    /// the root solution, which lists the real suite and not the fixture.</summary>
    [Test]
    [Arguments("fixture folder", "scripts/lemmings/fixtures/demoenv")]
    [Arguments("solution only", "tools/lemmings/demoenv")]
    [Arguments("folder only, no solution", "scripts/lemmings/fixtures/demoenv")]
    public async Task A_fixture_outside_the_root_solution_or_under_a_fixture_folder_is_never_the_pick(
        string shape,
        string demoDir)
    {
        var core = Project("SageFs.Core", "SageFs.Core.fsproj");
        var simulation = Project("SageFs.Simulation", "SageFs.Simulation.fsproj", core);
        var host = Project("SageFs.Host", "SageFs.Host.fsproj", core);
        var sageFs = Project("SageFs", "SageFs.fsproj", core, host);
        var webApp = Project("SageFs.Tests/fixtures/WebAppFixture", "WebAppFixture.fsproj");
        var tests = Project("SageFs.Tests", "SageFs.Tests.fsproj", core, simulation, sageFs, host, webApp);
        var demo = Project($"{demoDir}/DemoEnv", "DemoEnv.fsproj");
        Project($"{demoDir}/DemoEnv.Tests", "DemoEnv.Tests.fsproj", demo);
        var score = Project("scripts/lemmings/LemScore", "LemScore.fsproj");
        Project("scripts/lemmings/LemScore.Tests", "LemScore.Tests.fsproj", score);
        if (shape != "folder only, no solution")
        {
            File.WriteAllText(Path.Combine(_root, "SageFs.slnx"), $"""
                <Solution>
                  <Project Path="SageFs.Core/SageFs.Core.fsproj" />
                  <Project Path="SageFs.Simulation/SageFs.Simulation.fsproj" />
                  <Project Path="SageFs/SageFs.fsproj" />
                  <Project Path="SageFs.Host/SageFs.Host.fsproj" />
                  <Project Path="SageFs.Tests/SageFs.Tests.fsproj" />
                </Solution>
                """);
        }

        var analysis = ProjectDiscovery.Analyze(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(analysis.Auto).IsNull();
        await Assert.That(picked!.Suites).IsEquivalentTo([tests]);
        await Assert.That(Names(picked.Targets)).IsEqualTo("SageFs");
    }

    /// <summary>A target the user names keeps its suites wherever it sits: under fixtures/ and outside the root solution
    /// (mutato's own engine fixtures, run with --project from the repo root), its suites are harnesses only beside a
    /// target that isn't one.</summary>
    [Test]
    public async Task A_named_target_under_a_harness_folder_still_gets_its_suites()
    {
        var helper = Project("tests/fixtures/Helper", "Helper");
        var foo = Project("src/Foo", "Foo", helper);
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        var lib = Project("tests/fixtures/LeftOut/Lib", "Lib");
        var libTests = Project("tests/fixtures/LeftOut/Lib.Tests", "Lib.Tests", lib);
        Project("tests/fixtures/LeftOut/Foo.Bench.Tests", "Foo.Bench.Tests", foo);
        File.WriteAllText(Path.Combine(_root, "Foo.slnx"), """
            <Solution>
              <Project Path="src/Foo/Foo.csproj" />
              <Project Path="test/Foo.Tests/Foo.Tests.csproj" />
            </Solution>
            """);

        await Assert.That(ProjectDiscovery.SuitesFor([lib], _root)).IsEquivalentTo([PathCanon.Full(libTests)]);
        await Assert.That(ProjectDiscovery.SuitesFor([foo], _root)).IsEquivalentTo([PathCanon.Full(fooTests)]);
        // The harness suite reaches the harness Helper only through Foo, which it isn't a harness for: still left out.
        await Assert.That(ProjectDiscovery.SuitesFor([foo, helper], _root)).IsEquivalentTo([PathCanon.Full(fooTests)]);
    }

    /// <summary>A solution's say needs a suite in it: a console app only named SmokeTests (no test framework) doesn't
    /// turn the projects it leaves out into harnesses.</summary>
    [Test]
    public async Task A_root_solution_that_lists_only_a_suite_by_name_marks_nothing()
    {
        var foo = Project("src/Foo", "Foo");
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        var smoke = Path.Combine(_root, "tools", "SmokeTests", "SmokeTests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(smoke)!);
        File.WriteAllText(smoke, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../../src/Foo/Foo.csproj" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "Foo.slnx"), """
            <Solution>
              <Project Path="tools/SmokeTests/SmokeTests.csproj" />
            </Solution>
            """);

        var analysis = ProjectDiscovery.Analyze(_root);

        await Assert.That(analysis.Auto).IsEqualTo(new ProjectDiscovery.Pair(foo, fooTests));
        await Assert.That(ProjectDiscovery.InitLists(_root).Suites.Single().Harness).IsFalse();
    }

    /// <summary>A suite whose sole reference is a *.Testing helper tests what the helper wraps: neither the automatic
    /// pair nor the defaults land on the helper.</summary>
    [Test]
    public async Task A_suite_whose_sole_reference_is_a_testing_helper_tests_what_it_wraps()
    {
        var foo = Project("src/Foo", "Foo");
        var helper = Project("src/Foo.Testing", "Foo.Testing", foo);
        var acceptance = Suite("test/Foo.Testing.Acceptance", "Foo.Testing.Acceptance", helper);

        var analysis = ProjectDiscovery.Analyze(_root);
        var lists = ProjectDiscovery.InitLists(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(analysis.Auto?.Project).IsNotEqualTo(helper);
        await Assert.That(lists.DefaultTargets).IsEquivalentTo([foo]);
        await Assert.That(picked!.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([acceptance]);

        // Beside a suite that brings a target of its own, Foo is still brought, not dropped with the helper.
        var bar = Project("src/Bar", "Bar");
        Project("test/Bar.Tests", "Bar.Tests", bar);

        await Assert.That(ProjectDiscovery.InitLists(_root).DefaultTargets).IsEquivalentTo([bar, foo]);
    }

    /// <summary>A root solution is a signal only when it lists a suite: one that lists the library alone says nothing
    /// about where the tests are. The classic .sln format is read too.</summary>
    [Test]
    public async Task A_root_solution_that_lists_no_suite_marks_nothing()
    {
        var foo = Project("src/Foo", "Foo");
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        File.WriteAllText(Path.Combine(_root, "Foo.sln"), """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Foo", "src\Foo\Foo.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            """);

        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(picked!.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([fooTests]);
    }

    /// <summary>A classic .sln that lists the suite leaves out a project it doesn't list, as a .slnx does.</summary>
    [Test]
    public async Task A_classic_sln_that_lists_the_suite_leaves_out_what_it_does_not_list()
    {
        var foo = Project("src/Foo", "Foo");
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        var scratch = Project("spike/Scratch", "Scratch");
        Project("spike/Scratch.Tests", "Scratch.Tests", scratch);
        File.WriteAllText(Path.Combine(_root, "Foo.sln"), """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Foo", "src\Foo\Foo.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Foo.Tests", "test\Foo.Tests\Foo.Tests.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            """);

        var lists = ProjectDiscovery.InitLists(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(Names(lists.Suites.Where(s => s.Harness))).IsEqualTo("Scratch.Tests");
        await Assert.That(picked!.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([fooTests]);
    }

    /// <summary>The one suite, GenHTTP.Testing.Acceptance, is named for no target, and the top-ranked pair's target by
    /// its name prefix would be GenHTTP.Testing, a helper for writing tests.
    /// A *.Testing project is a harness: offered, never checked.</summary>
    [Test]
    public async Task A_testing_helper_library_is_never_the_default_target()
    {
        // Real sizes: of the equal pairs, GenHTTP.Api has the most source, not the first by name.
        var api = Source(Project("API/General", "GenHTTP.Api"), 120_352);
        var shared = Source(Project("Engine/Shared", "GenHTTP.Engine.Shared", api), 83_117);
        var io = Source(Project("Modules/IO", "GenHTTP.Modules.IO", api), 108_202);
        var aspNet = Source(Project("Adapters/AspNetCore", "GenHTTP.Adapters.AspNetCore", api, shared, io), 32_546);
        var engine = Project("Engine/Internal", "GenHTTP.Engine.Internal", api, shared, io);
        var helper = Project("Testing/Testing", "GenHTTP.Testing", api, engine, io);
        Project("Playground", "GenHTTP.Playground", api, engine);
        var acceptance = Suite(
            "Testing/Acceptance",
            "GenHTTP.Testing.Acceptance",
            api,
            aspNet,
            engine,
            shared,
            io,
            helper);

        var lists = ProjectDiscovery.InitLists(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(lists.Targets).Contains(helper);
        await Assert.That(lists.DefaultTargets).DoesNotContain(helper);
        await Assert.That(picked!.Targets).IsEquivalentTo([api]);
        await Assert.That(picked.Suites).IsEquivalentTo([acceptance]);
    }

    /// <summary>A suite that takes the library as a package, named for it, must not outrank one that references it:
    /// its build never compiles the target. A pair whose suite references no project ranks after every pair whose suite does.</summary>
    [Test]
    public async Task A_suite_that_references_the_target_outranks_one_that_takes_it_as_a_package()
    {
        var state = Project("source/TimeWarp.State", "TimeWarp.State");
        Project("tests/TimeWarp.State.Tests", "TimeWarp.State.Tests"); // a package consumer: no ProjectReference
        var behaviour = Project("tests/TimeWarp.State.Behaviour.Tests", "TimeWarp.State.Behaviour.Tests", state);

        var analysis = ProjectDiscovery.Analyze(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(analysis.Candidates[0].Pair.TestsProject).IsEqualTo(behaviour);
        await Assert.That(picked!.Targets).IsEquivalentTo([state]);
        await Assert.That(picked.Suites).IsEquivalentTo([behaviour]);
    }

    /// <summary>The suites that reference the library run on Fixie, which discovery doesn't
    /// count as a test framework, so the packaging suite is the only one it finds. A run takes no default it can't build
    /// a catalog from and says why; named with flags, the build says the suite doesn't reference the target as a
    /// project, not that its compile was skipped.</summary>
    [Test]
    public async Task A_suite_that_takes_the_target_as_a_package_gets_its_own_no_catalog_reason()
    {
        var analyzer = Project("source/timewarp-state-analyzer", "timewarp-state-analyzer");
        var state = Project("source/timewarp-state", "timewarp-state", analyzer);
        var blazor = Project("source/timewarp-state-blazor", "timewarp-state-blazor", state);
        var packaging = Project("tests/timewarp-state-packaging-tests", "timewarp-state-packaging-tests");
        var fixie = Project("tests/timewarp-state-tests", "timewarp-state-tests", state, blazor);
        File.WriteAllText(fixie, File.ReadAllText(fixie).Replace("xunit", "Fixie.TestAdapter"));

        var err = new StringWriter();

        await Assert.That(ProjectPicker.ForRun(_root, err)).IsNull();
        await Assert.That(err.ToString()).StartsWith(
            "found no project reference from timewarp-state-packaging-tests to a target project here: it may take what it "
            + "tests as a package");
        await Assert.That(SuiteBuild.NoCatalogReason("TimeWarp.State.dll", state, packaging)).IsEqualTo(
            "single-pass build produced no mutant catalog for TimeWarp.State.dll: timewarp-state-packaging-tests.csproj "
            + "doesn't reference timewarp-state.csproj as a project, so its build never compiles it (a package "
            + "reference builds nothing to instrument); pass --test-project for a test project that references it");
        await Assert.That(SuiteBuild.NoCatalogReason("TimeWarp.State.dll", state, fixie)).StartsWith(
            "single-pass build produced no mutant catalog for TimeWarp.State.dll — the target's compile was skipped");
    }

    /// <summary>The core library's suite is Paramore.Darker.Core.Tests, named for no target, and the core must not be
    /// silently left out. A suite named for no target brings the one it derives, or its top-ranked pair's, when the
    /// suite's name starts with that target's, or that target's name with the suite's stem: Extensions.Tests brings the DI extensions it
    /// derives; SampleMinimalApi.Tests derives a sample, and All.Tests names neither of its targets, so they bring
    /// none.</summary>
    [Test]
    public async Task A_suite_named_for_no_target_brings_its_derived_or_top_ranked_target()
    {
        var darker = Project("src/Paramore.Darker", "Paramore.Darker");
        var di = Project(
            "src/Paramore.Darker.Extensions.DependencyInjection",
            "Paramore.Darker.Extensions.DependencyInjection",
            darker);
        var testing = Project("src/Paramore.Darker.Testing", "Paramore.Darker.Testing", darker);
        var caching = Project("src/Paramore.Darker.Caching", "Paramore.Darker.Caching", darker, di);
        var validation = Project("src/Paramore.Darker.Validation", "Paramore.Darker.Validation", darker);
        var minimalApi = Project("samples/SampleMinimalApi", "SampleMinimalApi", di);
        Project("test/Paramore.Darker.Benchmarks", "Paramore.Darker.Benchmarks", darker);
        Project("test/Paramore.Darker.Caching.Tests", "Paramore.Darker.Caching.Tests", caching, di);
        var core = Project("test/Paramore.Darker.Core.Tests", "Paramore.Darker.Core.Tests", di, testing, darker);
        Project("test/Paramore.Darker.Extensions.Tests", "Paramore.Darker.Extensions.Tests", di, core);
        Project("test/Paramore.Darker.SampleMinimalApi.Tests", "Paramore.Darker.SampleMinimalApi.Tests", minimalApi);
        Project("test/Paramore.Darker.Validation.Tests", "Paramore.Darker.Validation.Tests", validation);
        Project("test/Paramore.Darker.All.Tests", "Paramore.Darker.All.Tests", caching, validation); // no name: none

        var lists = ProjectDiscovery.InitLists(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo(
            "Paramore.Darker, Paramore.Darker.Caching, Paramore.Darker.Extensions.DependencyInjection, "
            + "Paramore.Darker.Validation");
        await Assert.That(picked!.Targets).Contains(darker);
        await Assert.That(picked.Suites).Contains(core);
        await Assert.That(picked.Targets).DoesNotContain(testing);
        await Assert.That(picked.Targets).DoesNotContain(minimalApi);
    }

    /// <summary>Gives <paramref name="project"/> <paramref name="bytes"/> of source beside it, in the project's own
    /// language, the measure a tie between targets or between suites goes by.</summary>
    private string Source(string project, int bytes)
    {
        var file = Path.Combine(
            Path.GetDirectoryName(project)!,
            Path.GetFileNameWithoutExtension(project) + (project.EndsWith(".fsproj", StringComparison.Ordinal)
                ? ".fs"
                : ".cs"));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new string('x', bytes));
        return project;
    }

    /// <summary>Kalk.Tests is named for no project (there is no Kalk), and must still bring Kalk.Core over the console
    /// helper Consolus. A suite's stem that its derived target's name extends (Kalk → Kalk.Core) names it as plainly as a target
    /// that the suite's name extends (Paramore.Darker → Paramore.Darker.Core.Tests).</summary>
    [Test]
    public async Task A_suite_whose_stem_its_target_extends_brings_that_target()
    {
        var consolus = Project("src/Consolus", "Consolus");
        var consolusTests = Project("src/Consolus.Tests", "Consolus.Tests", consolus);
        var core = Project("src/Kalk.Core", "Kalk.Core", consolus);
        var kalkTests = Project("src/Kalk.Tests", "Kalk.Tests", core);
        Project("src/Kalk.ConsoleApp", "Kalk.ConsoleApp", core);
        Project("src/Kalk.CodeGen", "Kalk.CodeGen");
        Project("src/Kalk.IntrinsicsGen", "Kalk.IntrinsicsGen");

        var lists = ProjectDiscovery.InitLists(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("Consolus, Kalk.Core");
        await Assert.That(picked!.Targets).IsEquivalentTo([consolus, core]);
        await Assert.That(picked.Suites).IsEquivalentTo([consolusTests, kalkTests]);
    }

    /// <summary>The one suite references no project (it takes the library as a package), so every pair is offered by
    /// name alone, and a build of any of them finds no catalog. A pair whose suite references no project is never a default: the run says why before building.</summary>
    [Test]
    public async Task A_suite_that_references_no_project_is_never_a_default()
    {
        Project("SharpPostgres.Benchmarks", "SharpPostgres.Benchmarks");
        var toolkit = Project("SharpPostgres.Toolkit", "SharpPostgres.Toolkit");
        var generator = Project("SharpPostgres.SourceGenerator", "SharpPostgres.SourceGenerator");
        Project("SharpPostgres.Demos", "SharpPostgres.Demos", toolkit, generator);
        Project("SharpPostgres.JsonSchemaCheck", "SharpPostgres.JsonSchemaCheck", toolkit, generator);
        Project("SharpPostgres.SchemaWriter", "SharpPostgres.SchemaWriter");
        Suite("SharpPostgres.IntegrationTests", "SharpPostgres.IntegrationTests");
        var err = new StringWriter();

        var picked = ProjectPicker.ForRun(_root, err);
        var setup = RunQueries.DescribeSetup(_root, TimeProvider.System);
        var yesErr = new StringWriter();
        var yes = ProjectPicker.ResolveSets(_root, null, null, plain: true, yesErr, yes: true);

        await Assert.That(picked).IsNull();
        await Assert.That(err.ToString()).IsEqualTo(
            "found no project reference from SharpPostgres.IntegrationTests to a target project here: it may take what it "
            + "tests as a package, and then its build compiles nothing to mutate. Pass --project and --test-project for a "
            + "test project that references the target" + Environment.NewLine);
        await Assert.That(setup.Problem).StartsWith("found no project reference from ");
        await Assert.That(yes).IsNull();
        await Assert.That(yesErr.ToString()).StartsWith("found no project reference from ");
        // Still offered, for a reference discovery can't read (one in a build file above the suite).
        await Assert.That(ProjectDiscovery.Analyze(_root).Candidates.Count).IsGreaterThan(0);
    }

    /// <summary>Two suites, each named for its library and each taking it as a package, and a one-library repo with
    /// one such suite. Neither is a
    /// default; a suite the user names still gets its pair by name.</summary>
    [Test]
    public async Task Suites_named_for_targets_they_take_as_packages_are_never_a_default()
    {
        var generators = Project("DuckDB.ExtensionKit.Generators", "DuckDB.ExtensionKit.Generators");
        var kit = Project("DuckDB.ExtensionKit", "DuckDB.ExtensionKit", generators);
        Project("DuckDB.ExtensionKit.TestExtension", "DuckDB.ExtensionKit.TestExtension", kit, generators);
        Project("DuckDB.ExtensionKit.Tests", "DuckDB.ExtensionKit.Tests");
        Project("DuckDB.JWT", "DuckDB.JWT", kit, generators);
        Project("DuckDB.JWT.Tests", "DuckDB.JWT.Tests");
        var err = new StringWriter();

        await Assert.That(ProjectPicker.ForRun(_root, err)).IsNull();
        await Assert.That(err.ToString()).StartsWith(
            "found no project reference from DuckDB.ExtensionKit.Tests or DuckDB.JWT.Tests to a target project here: they "
            + "may take what they test as packages");

        // One library, one such suite: no pair of its own either.
        foreach (var dir in Directory.GetDirectories(_root))
        {
            Directory.Delete(dir, recursive: true);
        }
        var lib = Project("src/Lib", "Lib");
        var libTests = Project("test/Lib.Tests", "Lib.Tests");

        await Assert.That(ProjectDiscovery.Analyze(_root).Auto).IsNull();
        await Assert.That(ProjectPicker.ForRun(_root, new StringWriter())).IsNull();
        var named = ProjectPicker.ResolveSets(_root, null, ["test/Lib.Tests/Lib.Tests.csproj"], plain: true,
            new StringWriter());
        await Assert.That((named!.Targets.Single(), named.Suites.Single())).IsEqualTo((lib, libTests));
    }

    /// <summary>Docs snippets that reference xunit.v3.assert (and set IsTestProject false) must not be the only
    /// "suite": they have no test runner. The real suites take
    /// xunit through eng/$(ProjectType).targets, which discovery can't follow. An assertion package alone is no test
    /// framework.</summary>
    [Test]
    public async Task An_assertion_package_alone_makes_no_suite()
    {
        var core = Project("src/Paramore.Fences.Core", "Paramore.Fences.Core");
        var fences = Project("src/Paramore.Fences", "Paramore.Fences", core);
        var extensions = Project("src/Paramore.Fences.Extensions", "Paramore.Fences.Extensions", core);
        var testing = Project("src/Paramore.Fences.Testing", "Paramore.Fences.Testing", core);
        var snippets = Project("src/Snippets", "Snippets", extensions, testing, fences);
        File.WriteAllText(snippets, File.ReadAllText(snippets).Replace(
            "<ItemGroup>",
            "<PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>"
            + "<ItemGroup><PackageReference Include=\"xunit.v3.assert\" /><PackageReference Include=\"Shouldly\" />"));
        var err = new StringWriter();

        var picked = ProjectPicker.ForRun(_root, err);

        await Assert.That(picked).IsNull();
        await Assert.That(err.ToString()).Contains("no test project found");
        await Assert.That(ProjectDiscovery.InitLists(_root).Suites).IsEmpty();
    }

    /// <summary>Lunet.Tests references four projects, none it is named for; the first by name,
    /// Lunet.Api.DotNet.Extractor, is an extractor tool whose build fails. It has the most
    /// source too (vendored DocFX code it compiles); a tie between targets goes first to the one the rest of the repo
    /// builds on most: Lunet.Core, under every plugin.</summary>
    [Test]
    public async Task A_tie_between_referenced_targets_goes_to_the_one_the_repo_builds_on_most()
    {
        var core = Source(Project("src/Lunet.Core", "Lunet.Core"), 196_890);
        var datas = Source(Project("src/Lunet.Datas", "Lunet.Datas", core), 3_000);
        var yaml = Source(Project("src/Lunet.Yaml", "Lunet.Yaml", core, datas), 10_242);
        var api = Source(Project("src/Lunet.Api", "Lunet.Api", core), 5_000);
        Project("src/Lunet.Cards", "Lunet.Cards", core);
        var application = Source(Project("src/Lunet.Application", "Lunet.Application", api, core, yaml), 2_848);
        var extractor = Source(Project("src/Lunet.Api.DotNet.Extractor", "Lunet.Api.DotNet.Extractor"), 71_921);
        // Vendored source in a folder of its own with no project: the extractor compiles it.
        Source(Path.Combine(_root, "src/Lunet.Api.DotNet.Extractor/Microsoft.DocAsCode.Common/Common.csproj"), 581_655);
        // A project nested under the extractor's folder is its own, not the extractor's source.
        Source(Project(
            "src/Lunet.Api.DotNet.Extractor/Microsoft.DocAsCode.Plugins",
            "Microsoft.DocAsCode.Plugins"), 500_000);
        Project("src/Lunet.Api.DotNet.Extractor.CodeGen", "Lunet.Api.DotNet.Extractor.CodeGen", extractor);
        Project("src/Lunet", "Lunet", application);
        Suite("src/Lunet.Tests", "Lunet.Tests", application, extractor, core, yaml);

        await Assert.That(ProjectDiscovery.SourceSize(extractor)).IsEqualTo(71_921 + 581_655);

        var lists = ProjectDiscovery.InitLists(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("Lunet.Core");
        await Assert.That(picked!.Targets).IsEquivalentTo([core]);
    }

    /// <summary>The one suite, Test, references the ADO.NET provider and the P/Invoke bindings under it; the bindings
    /// must not win by name. The provider has the most source.</summary>
    [Test]
    public async Task A_suite_named_for_nothing_tests_the_referenced_target_with_the_most_source()
    {
        var bindings = Source(Project("DuckDB.NET.Bindings", "Bindings"), 131_350);
        var data = Source(Project("DuckDB.NET.Data", "Data", bindings), 503_151);
        Project("DuckDB.NET.Benchmarks", "Benchmarks", data, bindings);
        Project("DuckDB.NET.Samples", "Samples", data, bindings);
        var test = Suite("DuckDB.NET.Test", "Test", data, bindings);

        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(picked!.Targets).IsEquivalentTo([data]);
        await Assert.That(picked.Suites).IsEquivalentTo([test]);
    }

    /// <summary>The container smoke suite (two tests that start Docker) is the one suite with a sole reference, and
    /// must not be paired with the library on its own over SageTUI.Tests, which references the library beside its
    /// samples. A sole reference settles no pair when a suite with more
    /// source references the target too: the run takes init's defaults, every suite that references the library, the
    /// bigger first.</summary>
    [Test]
    public async Task A_sole_reference_suite_settles_nothing_beside_a_bigger_suite_of_its_target()
    {
        var library = Source(Project("", "SageTUI.Library.fsproj"), 400_000);
        var smoke = Source(
            Project("SageTUI.LinuxContainerTests", "SageTUI.LinuxContainerTests.fsproj", library),
            4_822);
        var html = Source(Project("SageTUI.Html", "SageTUI.Html.fsproj", library), 20_000);
        var counter = Project("examples/Counter", "Counter.fsproj", library);
        var form = Project("samples/04-InteractiveForm", "InteractiveForm.fsproj", library);
        Project("SageTUI.Benchmarks", "SageTUI.Benchmarks.fsproj", library);
        Project("SageTUI.ContainerProbe", "SageTUI.ContainerProbe.fsproj", library);
        Project("", "SageTUI.Templates.fsproj");
        var tests = Source(
            Project("SageTUI.Tests", "SageTUI.Tests.fsproj", library, html, counter, form),
            1_106_653);

        var analysis = ProjectDiscovery.Analyze(_root);
        var lists = ProjectDiscovery.InitLists(_root);
        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(analysis.Auto).IsNull();
        await Assert.That(Names(lists.DefaultSuites([library]))).IsEqualTo(
            "SageTUI.Tests, SageTUI.LinuxContainerTests");
        await Assert.That(picked!.Targets).IsEquivalentTo([library]);
        await Assert.That(picked.Suites).IsEquivalentTo([tests, smoke]);
        await Assert.That(picked.Suites[0]).IsEqualTo(tests);

        // The same suites with no more source than the sole reference's: it still settles.
        Source(tests, 4_822);

        await Assert.That(ProjectDiscovery.Analyze(_root).Auto).IsEqualTo(new ProjectDiscovery.Pair(library, smoke));
    }

    /// <summary>A suite that references no project, in a repo with more targets than the name-blind
    /// fallback offers, has no pair at all; the run still says why rather than listing paths.</summary>
    [Test]
    public async Task A_package_suite_with_no_pair_to_offer_still_gets_its_reason()
    {
        for (var i = 0; i < 9; i++)
        {
            Project($"src/Part{i}", $"Part{i}");
        }
        Project("test/Checks.Tests", "Checks.Tests");
        var err = new StringWriter();

        await Assert.That(ProjectDiscovery.Analyze(_root).Candidates).IsEmpty();
        await Assert.That(ProjectPicker.ForRun(_root, err)).IsNull();
        await Assert.That(err.ToString()).StartsWith(
            "found no project reference from Checks.Tests to a target project here: it may take what it tests as a package");
    }

    /// <summary>A Stryker config naming the library settles nothing on a suite that takes it as a package;
    /// the run refuses as it does without the config.</summary>
    [Test]
    public async Task A_stryker_config_never_settles_a_suite_that_references_no_project()
    {
        Project("src/Lib", "Lib");
        Project("test/Lib.Tests", "Lib.Tests");
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"),
            """{ "stryker-config": { "project": "Lib.csproj", "test-projects": [ "test/Lib.Tests/Lib.Tests.csproj" ] } }""");
        var err = new StringWriter();

        await Assert.That(ProjectPicker.ForRun(_root, err)).IsNull();
        await Assert.That(err.ToString()).StartsWith("found no project reference from Lib.Tests ");
    }

    /// <summary>A test project named with --test-project breaks a tie between its references as a no-flag
    /// run does, by what the whole repo builds on, not only what the suite reaches.</summary>
    [Test]
    public async Task A_named_suite_breaks_a_tie_by_what_the_whole_repo_builds_on()
    {
        var core = Source(Project("src/Core", "Core"), 1_000);
        var provider = Source(Project("src/Provider", "Provider"), 9_000);
        Project("src/App", "App", core);
        Suite("test/Checks", "Checks", core, provider);

        var found = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter(), yes: true);
        var named = ProjectPicker.ResolveSets(_root, null, ["test/Checks/Checks.csproj"], plain: true,
            new StringWriter(), yes: true);

        await Assert.That(found!.Targets).IsEquivalentTo([core]);
        await Assert.That(named!.Targets).IsEquivalentTo([core]);
    }

    /// <summary>A suite's stem-named target is brought even when a bigger reference it isn't named for wins
    /// the tie between them.</summary>
    [Test]
    public async Task A_stem_named_target_is_brought_beside_a_bigger_unrelated_reference()
    {
        var core = Source(Project("src/Kalk.Core", "Kalk.Core"), 1_000);
        var maths = Source(Project("src/MathLib", "MathLib"), 90_000);
        Project("src/Kalk.Tests", "Kalk.Tests", core, maths);

        await Assert.That(ProjectDiscovery.InitLists(_root).DefaultTargets).Contains(core);
    }

    /// <summary>A pin is a path as the platform compares paths. On a case-sensitive filesystem a pin on
    /// test/lib.tests (no suite) doesn't settle test/Lib.Tests's pair.</summary>
    [Test]
    public async Task A_pin_settles_only_the_project_it_names_where_paths_are_case_sensitive()
    {
        if (PathCanon.Comparer.Equals("a", "A"))
        {
            return; // Windows and macOS: one file.
        }

        Project("src/Lib", "Lib");
        Project("test/Lib.Tests", "Lib.Tests");
        var lower = Path.Combine(_root, "test", "lib.tests", "lib.tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(lower)!);
        File.WriteAllText(lower, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var choice = ProjectPicker.Resolve(_root, null, lower, plain: true, new StringWriter());

        await Assert.That(choice?.Pair.TestsProject).IsNotEqualTo(
            Path.Combine(_root, "test", "Lib.Tests", "Lib.Tests.csproj"));
    }

    [Test]
    public async Task With_no_suite_named_for_a_target_the_top_ranked_pairs_target_is_checked()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar");
        Project("test/All.Tests", "All.Tests", foo, bar);
        Project("test/Bar.Unit", "Bar.Unit", bar); // no test name, no test package: not a suite

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Bar, Foo");
        await Assert.That(lists.DefaultTargets.Count).IsEqualTo(1);
        await Assert.That(Names(lists.DefaultSuites(lists.DefaultTargets))).IsEqualTo("All.Tests");
    }

    [Test]
    public async Task Named_test_projects_check_the_targets_they_are_named_for()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar", foo);
        var barTests = Project("test/Bar.Tests", "Bar.Tests", bar);
        Project("test/Foo.Tests", "Foo.Tests", foo);

        var lists = ProjectDiscovery.InitLists(_root, [barTests]);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Bar, Foo");
        await Assert.That(Names(lists.Suites)).IsEqualTo("Bar.Tests");
        await Assert.That(Names(lists.DefaultTargets)).IsEqualTo("Bar");
    }

    /// <summary>A reference with ReferenceOutputAssembly="false" orders the build and loads nothing: Core.Tests reaches
    /// Core only through such an edge from Adapter, so it can't test Core, and Core isn't offered.</summary>
    [Test]
    public async Task A_reference_that_takes_no_output_is_not_reach()
    {
        var core = Project("src/Core", "Core");
        var adapter = BuildOrderOnly("src/Adapter", "Adapter", core);
        Project("test/Core.Tests", "Core.Tests", adapter);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(Names(lists.Targets)).IsEqualTo("Adapter");
        await Assert.That(lists.Suites.Single().Reaches).IsEquivalentTo([adapter]);
    }

    /// <summary>Where paths are case-sensitive, two suites whose paths differ only in case are two suites, and ranking
    /// them for the default target keeps them apart.</summary>
    [Test]
    public async Task Suites_whose_paths_differ_only_in_case_are_two_where_paths_are_case_sensitive()
    {
        if (PathCanon.Comparer.Equals("a", "A"))
        {
            return;
        }
        var core = Project("src/Core", "Core");
        Project("test/Alpha.Tests", "Alpha.Tests", core);
        Project("test/Alpha.Tests", "alpha.tests", core);

        var lists = ProjectDiscovery.InitLists(_root);

        await Assert.That(lists.Suites.Count).IsEqualTo(2);
        await Assert.That(lists.DefaultTargets).IsEquivalentTo([core]);
    }

    // --- --yes, no terminal, Stryker --------------------------------------------------------------

    /// <summary>A target two suites test, and a second target one of them reaches: a real choice.</summary>
    private (string Foo, string Bar, string FooTests, string FooIntegration) TwoSuitesRepo()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar");
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        var integration = Project("test/Foo.IntegrationTests", "Foo.IntegrationTests", foo, bar);
        return (foo, bar, fooTests, integration);
    }

    [Test]
    public async Task Without_a_terminal_the_defaults_are_printed_as_one_command_with_the_table()
    {
        TwoSuitesRepo();
        var err = new StringWriter();

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, err, flags: " --hooks");

        await Assert.That(picked).IsNull();
        var text = err.ToString();
        await Assert.That(text).Contains(
            $"  mutato init --project {Native("src/Foo/Foo.csproj")} --test-project {Native("test/Foo.Tests/Foo.Tests.csproj")} "
            + $"--test-project {Native("test/Foo.IntegrationTests/Foo.IntegrationTests.csproj")} --hooks");
        // The table to edit it from: what each suite reaches, defaults starred, and the target left out.
        await Assert.That(text).Contains("Foo.IntegrationTests*, Foo.Tests*");
        await Assert.That(text).Contains("Bar, Foo*");
        await Assert.That(text).Contains("    " + Native("src/Bar/Bar.csproj"));
    }

    [Test]
    public async Task Yes_takes_the_defaults_without_asking()
    {
        var (foo, _, fooTests, integration) = TwoSuitesRepo();

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter(), yes: true);

        await Assert.That(picked!.How).IsEqualTo(ProjectPicker.How.TookDefaults);
        await Assert.That(picked.Targets).IsEquivalentTo([foo]);
        await Assert.That(string.Join(", ", picked.Suites)).IsEqualTo($"{fooTests}, {integration}");
    }

    // --- A run with nothing pinned ----------------------------------------------------------------

    /// <summary>A run with no --project, --test-project or config, where discovery pairs nothing on its own (two
    /// libraries, each with its suite, as Ulid has): it takes what <c>mutato init --yes</c> would set up and says how to
    /// pin it, rather than stopping at a list of paths.</summary>
    [Test]
    public async Task A_run_with_nothing_pinned_takes_inits_defaults_where_discovery_pairs_nothing()
    {
        var (foo, bar, fooTests, barTests) = TwoLibrariesRepo();
        await Assert.That(ProjectDiscovery.Analyze(_root).Auto).IsNull();
        var err = new StringWriter();

        var picked = ProjectPicker.ForRun(_root, err);

        await Assert.That(err.ToString()).IsEmpty();
        await Assert.That(string.Join(", ", picked!.Targets)).IsEqualTo($"{bar}, {foo}");
        await Assert.That(string.Join(", ", picked.Suites)).IsEqualTo($"{barTests}, {fooTests}");
        var pin = ProjectPicker.PinNote(_root, picked)!;
        await Assert.That(pin).Contains("`mutato init --yes`");
        await Assert.That(pin).EndsWith(
            $"mutato init --project {Native("src/Bar/Bar.csproj")} --project {Native("src/Foo/Foo.csproj")} "
            + $"--test-project {Native("test/Bar.Tests/Bar.Tests.csproj")} --test-project {Native("test/Foo.Tests/Foo.Tests.csproj")}");
    }

    /// <summary>`mutato setup` says what such a run would take, not that it would refuse.</summary>
    [Test]
    public async Task Setup_describes_inits_defaults_where_a_run_takes_them()
    {
        TwoLibrariesRepo();

        var setup = RunQueries.DescribeSetup(_root, TimeProvider.System);

        await Assert.That(setup.Source).IsEqualTo("defaults");
        await Assert.That(setup.Problem).IsNull();
        await Assert.That(setup.Targets.Count).IsEqualTo(2);
        await Assert.That(setup.Suites.Count).IsEqualTo(2);
    }

    /// <summary>A reference spelled in another case finds its project only where file names ignore case: the setup says
    /// where the path came from and names the file, and doesn't blame a config that isn't there.</summary>
    [Test]
    public async Task A_reference_in_the_wrong_case_is_named_with_the_file_it_means()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return;
        }
        var lib = Project("src/Pack.NETStandard", "Pack.NETStandard");
        var asked = Path.Combine(_root, "src", "Pack.NetStandard", "Pack.NetStandard.csproj");
        var tests = Project("test/Pack.Tests", "Pack.Tests", asked);

        string Rel(string p) => Path.GetRelativePath(_root, p);

        var why = ProjectDiscovery.WhyMissing(asked, [tests], Rel);
        var given = ProjectDiscovery.WhyMissing(asked, null, Rel);
        var setup = RunQueries.DescribeSetup(_root, TimeProvider.System);

        await Assert.That(why).IsEquivalentTo(new[]
        {
            $"the path comes from a ProjectReference in {Rel(tests)}",
            $"{Rel(lib)} exists and differs only in case, which matters on this file system: correct the ProjectReference",
        });
        await Assert.That(given).IsEquivalentTo(new[]
        {
            $"{Rel(lib)} exists and differs only in case, which matters on this file system: correct the path",
        });
        await Assert.That(setup.Problem!).IsEqualTo($"{Rel(asked)} doesn't exist: {string.Join("; ", why)}");

        Directory.CreateDirectory(Path.Combine(_root, MutatoDir.Name));
        File.WriteAllText(MutatoDir.ConfigPath(_root),
            $$"""{ "projects": ["{{Rel(asked)}}"], "test-projects": ["{{Rel(tests)}}"] }""");
        await Assert.That(RunQueries.DescribeSetup(_root, TimeProvider.System).Problem!)
            .IsEqualTo($"{Rel(asked)} doesn't exist: fix the path in the config; {given[0]}");
    }

    [Test]
    public async Task A_reference_to_no_project_at_all_names_only_where_it_is()
    {
        var gone = Path.Combine(_root, "src", "Gone", "Gone.csproj");
        var tests = Project("test/Gone.Tests", "Gone.Tests", gone);

        await Assert.That(ProjectDiscovery.WhyMissing(gone, [tests], p => Path.GetRelativePath(_root, p)))
            .IsEquivalentTo(new[]
            {
                $"the path comes from a ProjectReference in {Path.GetRelativePath(_root, tests)}",
                "correct the ProjectReference, or name the project to mutate with --project",
            });
    }

    private (string Foo, string Bar, string FooTests, string BarTests) TwoLibrariesRepo()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar");
        return (foo, bar, Project("test/Foo.Tests", "Foo.Tests", foo), Project("test/Bar.Tests", "Bar.Tests", bar));
    }

    /// <summary>Where init's lists settle nothing either, the pair shortlist's top pair is the one <c>--yes</c> takes,
    /// and the note says why it ranked first.</summary>
    [Test]
    public async Task A_run_with_nothing_pinned_takes_the_top_pair_and_says_why()
    {
        var foo = Project("src/Foo", "Foo");
        Project("src/Foo.Benchmarks", "Foo.Benchmarks", foo);
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo, Project("src/Helpers", "Helpers"));
        await Assert.That(ProjectDiscovery.Analyze(_root).Auto).IsNull();

        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(picked!.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([fooTests]);
        await Assert.That(ProjectPicker.PinNote(_root, picked)).IsNotNull();
    }

    [Test]
    public async Task A_run_where_discovery_pairs_one_needs_no_note()
    {
        var foo = Project("src/Foo", "Foo");
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);

        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(picked!.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([fooTests]);
        await Assert.That(ProjectPicker.PinNote(_root, picked)).IsNull();
    }

    [Test]
    public async Task A_run_with_no_test_project_still_says_so()
    {
        Project("src/Foo", "Foo");
        var err = new StringWriter();

        await Assert.That(ProjectPicker.ForRun(_root, err)).IsNull();
        await Assert.That(err.ToString()).Contains("no test project found");
    }

    /// <summary>A Stryker config beside the repo shapes the run's pick as it shapes init's.</summary>
    [Test]
    public async Task A_run_with_nothing_pinned_follows_a_stryker_config_as_init_does()
    {
        var (foo, _, fooTests, _) = TwoLibrariesRepo();
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"),
            """{ "stryker-config": { "project": "Foo.csproj", "test-projects": [ "test/Foo.Tests/Foo.Tests.csproj" ] } }""");

        var picked = ProjectPicker.ForRun(_root, new StringWriter());

        await Assert.That(picked!.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([fooTests]);
        await Assert.That(ProjectPicker.PinNote(_root, picked)).Contains("stryker-config.json");
    }

    /// <summary>A Stryker config that shapes init's defaults without settling them (one target, two of three suites)
    /// still gets the credit; one that changes nothing doesn't.</summary>
    [Test]
    public async Task The_note_credits_a_stryker_config_only_where_it_changed_the_pick()
    {
        var foo = Project("src/Foo", "Foo");
        var bar = Project("src/Bar", "Bar");
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        var slowTests = Project("test/Foo.Slow.Tests", "Foo.Slow.Tests", foo);
        Project("test/Foo.Bar.Tests", "Foo.Bar.Tests", foo, bar);
        Project("test/Bar.Tests", "Bar.Tests", bar);
        var config = Path.Combine(_root, "stryker-config.json");
        File.WriteAllText(config, """
            { "stryker-config": { "project": "Foo.csproj",
              "test-projects": [ "test/Foo.Tests/Foo.Tests.csproj", "test/Foo.Slow.Tests/Foo.Slow.Tests.csproj" ] } }
            """);

        var shaped = ProjectPicker.ForRun(_root, new StringWriter())!;
        await Assert.That(shaped.Targets).IsEquivalentTo([foo]);
        await Assert.That(string.Join(", ", shaped.Suites)).IsEqualTo($"{fooTests}, {slowTests}");
        await Assert.That(ProjectPicker.PinNote(_root, shaped)).Contains("stryker-config.json's project/test-projects");

        File.WriteAllText(config, """{ "stryker-config": { "project": "Nowhere.csproj" } }""");
        var unshaped = ProjectPicker.ForRun(_root, new StringWriter())!;
        await Assert.That(ProjectPicker.PinNote(_root, unshaped)).DoesNotContain("stryker");
    }

    [Test]
    public async Task One_target_and_one_suite_never_ask()
    {
        var abstractions = Project("src/Foo.Abstractions", "Foo.Abstractions");
        var foo = Project("src/Foo", "Foo", abstractions);
        var tests = Project("test/Foo.Tests", "Foo.Tests", foo);

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter());

        await Assert.That(picked!.How).IsEqualTo(ProjectPicker.How.Settled);
        await Assert.That(picked.Targets).IsEquivalentTo([foo]);
        await Assert.That(picked.Suites).IsEquivalentTo([tests]);
    }

    [Test]
    public async Task An_explicit_project_skips_the_first_list()
    {
        var (_, bar, _, integration) = TwoSuitesRepo();

        var picked = ProjectPicker.ResolveSets(_root, ["src/Bar/Bar.csproj"], null, plain: true, new StringWriter());

        await Assert.That(picked!.Targets).IsEquivalentTo([bar]);
        await Assert.That(picked.Suites).IsEquivalentTo([integration]);
    }

    [Test]
    public async Task A_project_no_suite_reaches_is_refused_when_several_are_given()
    {
        TwoSuitesRepo();
        Project("src/Lonely", "Lonely");
        var err = new StringWriter();

        var picked = ProjectPicker.ResolveSets(_root, ["src/Foo/Foo.csproj", "src/Lonely/Lonely.csproj"], null,
            plain: true, err);

        await Assert.That(picked).IsNull();
        await Assert.That(err.ToString()).Contains("references Lonely.csproj");
    }

    /// <summary>A flag stays a constraint when the pair shortlist answers: the pair discovery settles on is taken only
    /// when it agrees with the flag, as it does for a suite that consumes its target as a package.</summary>
    [Test]
    public async Task The_pair_fallback_honours_an_explicit_project()
    {
        var core = Project("src/Core", "Core");
        Project("src/Other", "Other");
        var coreTests = Project("test/Core.Tests", "Core.Tests", core);
        var err = new StringWriter();

        await Assert.That(
            ProjectPicker.ResolveSets(_root, ["src/Other/Other.csproj"], null, plain: true, err)).IsNull();
        await Assert.That(err.ToString()).Contains("Other.csproj");

        // Core.Tests takes Core as a package: no reference, and the pair by name honours the flag.
        File.WriteAllText(
            coreTests,
            File.ReadAllText(coreTests).Replace("<ProjectReference Include=", "<None Include="));
        File.Delete(Path.Combine(_root, "src", "Other", "Other.csproj"));
        var picked = ProjectPicker.ResolveSets(_root, null, ["test/Core.Tests/Core.Tests.csproj"], plain: true,
            new StringWriter());
        await Assert.That((picked!.Targets.Single(), picked.Suites.Single())).IsEqualTo((core, coreTests));
    }

    /// <summary>A Stryker project naming one of the targets doesn't narrow the first list past a --test-project that
    /// reaches only another: the defaults, which cover every given suite, stay.</summary>
    [Test]
    public async Task A_stryker_project_never_leaves_a_given_suite_with_nothing_to_test()
    {
        var a = Project("src/A", "A");
        var b = Project("src/B", "B");
        Project("test/A.Tests", "A.Tests", a);
        Project("test/B.Tests", "B.Tests", b);

        var picked = ProjectPicker.ResolveSets(_root, null,
            ["test/A.Tests/A.Tests.csproj", "test/B.Tests/B.Tests.csproj"], plain: true, new StringWriter(),
            new ProjectPicker.StrykerHint("A.csproj", []), yes: true);

        await Assert.That(picked!.Targets).IsEquivalentTo([a, b]);
        await Assert.That(picked.How).IsEqualTo(ProjectPicker.How.TookDefaults);
    }

    /// <summary>One target and one suite by reference, where discovery doesn't pair them: Core.Tests takes Core as a
    /// package, so only the pair shortlist offers it. That shortlist is asked (or printed, with init's options), not
    /// skipped.</summary>
    [Test]
    public async Task One_target_and_one_suite_discovery_does_not_pair_are_offered_as_pairs()
    {
        Project("src/Core", "Core");
        Project("test/Core.Tests", "Core.Tests");
        Project("test/Smoke.Tests", "Smoke.Tests", Path.Combine(_root, "src", "Core", "Core.csproj"));
        var err = new StringWriter();

        await Assert.That(ProjectPicker.ResolveSets(_root, null, null, plain: true, err, flags: " --hooks")).IsNull();

        var text = err.ToString();
        await Assert.That(text).Contains(
            $"--project {Native("src/Core/Core.csproj")} --test-project {Native("test/Core.Tests/Core.Tests.csproj")} --hooks");
        await Assert.That(text).Contains(
            $"--project {Native("src/Core/Core.csproj")} --test-project {Native("test/Smoke.Tests/Smoke.Tests.csproj")} --hooks");
    }

    /// <summary>The printed command is pasted into a shell: a path a shell would read anything into is one literal
    /// argument, and a plain one is left as it is.</summary>
    [Test]
    public async Task A_printed_path_is_one_literal_shell_argument()
    {
        await Assert.That(ProjectPicker.Quote("src/Foo/Foo.csproj", windows: false)).IsEqualTo("src/Foo/Foo.csproj");
        await Assert.That(ProjectPicker.Quote("My Repo/Foo.csproj", windows: false)).IsEqualTo("'My Repo/Foo.csproj'");
        await Assert.That(ProjectPicker.Quote("$(rm -rf ~)/`id`.csproj", windows: false))
            .IsEqualTo("'$(rm -rf ~)/`id`.csproj'");
        await Assert.That(ProjectPicker.Quote("it's/A.csproj", windows: false)).IsEqualTo("'it'\\''s/A.csproj'");
        await Assert.That(ProjectPicker.Quote(@"src\Foo\Foo.csproj", windows: true)).IsEqualTo(@"src\Foo\Foo.csproj");
        await Assert.That(ProjectPicker.Quote(@"My Repo\a&b.csproj", windows: true)).IsEqualTo(@"'My Repo\a&b.csproj'");
        // PowerShell single quotes expand nothing: $(…) stays text, and a quote inside is doubled.
        await Assert.That(ProjectPicker.Quote(@"src\$(hostname)\Foo.csproj", windows: true))
            .IsEqualTo(@"'src\$(hostname)\Foo.csproj'");
        await Assert.That(ProjectPicker.Quote(@"it's\A.csproj", windows: true)).IsEqualTo(@"'it''s\A.csproj'");
        // PowerShell also closes a single-quoted string on U+2018 to U+201B: each is doubled too.
        foreach (var q in new[] { '\u2018', '\u2019', '\u201A', '\u201B' })
        {
            await Assert.That(ProjectPicker.Quote($@"src\{q}; hostname; #\Foo.csproj", windows: true))
                .IsEqualTo($@"'src\{q}{q}; hostname; #\Foo.csproj'");
        }
    }

    /// <summary>A Stryker config's test-projects are never imported over init's own choice; each one init left out is
    /// named in the report, so a dropped suite is visible.</summary>
    [Test]
    public async Task Each_stryker_test_project_init_leaves_out_is_named()
    {
        var kept = Path.Combine(_root, "test", "Foo.Tests", "Foo.Tests.csproj");

        var dropped = InitCommand.SuitesNotImported(
            ["test/Foo.Tests/Foo.Tests.csproj", "test/Foo.Slow.Tests/Foo.Slow.Tests.csproj"], [kept], _root,
            testsGiven: false, shapedDefaults: true);
        await Assert.That(dropped.Select(d => d.Key)).IsEquivalentTo([
            "test-projects test/Foo.Slow.Tests/Foo.Slow.Tests.csproj"
        ]);

        var none = InitCommand.SuitesNotImported(["test/Foo.Tests/Foo.Tests.csproj"], [kept], _root, testsGiven: true,
            shapedDefaults: false);
        await Assert.That(none.Select(d => d.Key)).IsEquivalentTo(["test-projects"]);
    }

    /// <summary>The issue's Stryker case: several test-projects that all reach the target are the second list's
    /// default, taken under --yes and printed without a terminal.</summary>
    [Test]
    public async Task A_stryker_configs_test_projects_are_the_second_lists_default()
    {
        var foo = Project("src/Foo", "Foo");
        var web = Project("src/Foo.Web", "Foo.Web", foo);
        var fooTests = Project("test/Foo.Tests", "Foo.Tests", foo);
        Project("test/Foo.Slow.Tests", "Foo.Slow.Tests", foo);
        var webTests = Project("test/Foo.Web.Tests", "Foo.Web.Tests", web);
        // Foo.Web.Tests is named for Foo.Web, so Stryker's project keeps the first list to Foo.
        var hint = new ProjectPicker.StrykerHint("Foo.csproj", [webTests, fooTests]);

        var err = new StringWriter();
        await Assert.That(ProjectPicker.ResolveSets(_root, null, null, plain: true, err, hint)).IsNull();
        await Assert.That(err.ToString()).Contains(
            $"mutato init --project {Native("src/Foo/Foo.csproj")} --test-project {Native("test/Foo.Tests/Foo.Tests.csproj")} "
            + $"--test-project {Native("test/Foo.Web.Tests/Foo.Web.Tests.csproj")}");

        var picked = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter(), hint, yes: true);
        await Assert.That(string.Join(", ", picked!.Suites)).IsEqualTo($"{fooTests}, {webTests}");

        // Without its test-projects the direct reference is checked and the indirect one isn't.
        var plainDefaults = ProjectPicker.ResolveSets(_root, null, null, plain: true, new StringWriter(),
            new ProjectPicker.StrykerHint("Foo.csproj", []), yes: true);
        await Assert.That(Names(plainDefaults!.Suites)).IsEqualTo("Foo.Tests, Foo.Slow.Tests");
    }

    [Test]
    public async Task Init_with_a_stryker_config_naming_several_suites_writes_them_under_yes_and_refuses_without()
    {
        var foo = Project("src/Foo", "Foo");
        var web = Project("src/Foo.Web", "Foo.Web", foo);
        Project("test/Foo.Tests", "Foo.Tests", foo);
        Project("test/Foo.Slow.Tests", "Foo.Slow.Tests", foo);
        Project("test/Foo.Web.Tests", "Foo.Web.Tests", web);
        File.WriteAllText(Path.Combine(_root, "stryker-config.json"),
            """
            { "stryker-config": { "project": "Foo.csproj", "test-projects": [
                "test/Foo.Web.Tests/Foo.Web.Tests.csproj", "test/Foo.Tests/Foo.Tests.csproj" ] } }
            """);

        var refused = InitCommand.Run(
            null,
            null,
            null,
            false,
            plain: true,
            cwd: _root,
            stryker: InitCommand.StrykerMode.Import);
        await Assert.That(refused).IsEqualTo(1);
        await Assert.That(File.Exists(ConfigPath)).IsFalse();

        var exit = InitCommand.Run(null, null, null, false, plain: true, cwd: _root, stryker: InitCommand.StrykerMode.Import,
            yes: true);

        await Assert.That(exit).IsEqualTo(0);
        var (project, tests) = Written();
        await Assert.That(project).IsEqualTo("[\"src/Foo/Foo.csproj\"]");
        await Assert.That(tests).IsEqualTo(
            "[\"test/Foo.Tests/Foo.Tests.csproj\",\"test/Foo.Web.Tests/Foo.Web.Tests.csproj\"]");
    }

    [Test]
    /// <summary>Stryker's globs are relative to its one project's folder, and files scopes every target of a run: with
    /// several targets, globs anchored on one would leave the others with no mutants, so they aren't mapped at all.
    /// </summary>
    public async Task With_several_targets_the_stryker_globs_are_not_mapped()
    {
        TwoSuitesRepo();

        int Init(string strykerJson)
        {
            File.WriteAllText(Path.Combine(_root, "stryker-config.json"), strykerJson);
            if (File.Exists(ConfigPath))
            {
                File.Delete(ConfigPath);
            }
            return InitCommand.Run(["src/Foo/Foo.csproj", "src/Bar/Bar.csproj"], null, null, false, plain: true, cwd: _root,
                stryker: InitCommand.StrykerMode.Import, yes: true);
        }

        await Assert.That(
            Init("""{ "stryker-config": { "project": "Bar.csproj", "mutate": ["Retry/*.cs"] } }""")).IsEqualTo(0);
        await Assert.That(MutationConfig.Load(null, _root, out _).Files).IsNull();

        await Assert.That(Init("""{ "stryker-config": { "mutate": ["Retry/*.cs"] } }""")).IsEqualTo(0);
        await Assert.That(MutationConfig.Load(null, _root, out _).Files).IsNull();
    }

    // --- What init writes -------------------------------------------------------------------------

    private string ConfigPath => Path.Combine(_root, ".mutato", "config.json");

    // The projects and test-projects values as written, compact JSON.
    private (string Project, string Tests) Written()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return (Compact(doc.RootElement.GetProperty("projects")), Compact(
            doc.RootElement.GetProperty("test-projects")));

        static string Compact(JsonElement e) => JsonSerializer.Serialize(e);
    }

    [Test]
    public async Task Init_writes_an_array_for_one_value()
    {
        var foo = Project("src/Foo", "Foo");
        Project("test/Foo.Tests", "Foo.Tests", foo);

        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root)).IsEqualTo(0);

        await Assert.That(Written()).IsEqualTo(("[\"src/Foo/Foo.csproj\"]", "[\"test/Foo.Tests/Foo.Tests.csproj\"]"));
    }

    [Test]
    public async Task Init_writes_an_array_for_several_values()
    {
        TwoSuitesRepo();
        await Assert.That(InitCommand.Run(null, null, null, false, plain: true, cwd: _root)).IsEqualTo(1)
            .Because("without --yes or a terminal the suggestion is printed, not taken");

        await Assert.That(InitCommand.Run(["src/Foo/Foo.csproj", "src/Bar/Bar.csproj"], null, null, false, plain: true,
            cwd: _root, yes: true)).IsEqualTo(0);

        var (project, tests) = Written();
        await Assert.That(project).IsEqualTo("[\"src/Foo/Foo.csproj\",\"src/Bar/Bar.csproj\"]");
        await Assert.That(tests).IsEqualTo(
            "[\"test/Foo.Tests/Foo.Tests.csproj\",\"test/Foo.IntegrationTests/Foo.IntegrationTests.csproj\"]");
    }

    // --- The checklist ----------------------------------------------------------------------------

    private static MultiSelect Checklist(params int[] initially) => new(
        [new("Alpha", "", "a"), new("Beta", "", "b"), new("Nova", "", "n")], initially);

    [Test]
    public async Task Space_toggles_and_a_and_n_check_all_and_none()
    {
        var select = Checklist(0);

        select.Move(1);
        select.Char(' ');
        await Assert.That(select.Checked).IsEquivalentTo([0, 1]);
        select.Char('n');
        await Assert.That(select.Checked).IsEmpty();
        select.Char('a');
        await Assert.That(select.Checked).IsEquivalentTo([0, 1, 2]);
    }

    [Test]
    public async Task Typing_filters_and_slash_lets_a_filter_start_with_a_or_n()
    {
        var select = Checklist();

        select.Char('b');
        await Assert.That(select.View).IsEquivalentTo([1]);
        select.Char('a'); // inside a filter, a letter is the filter's
        await Assert.That(select.Filter).IsEqualTo("ba");
        await Assert.That(select.Checked).IsEmpty();
        select.Backspace();
        select.Backspace();
        await Assert.That(select.Filtering).IsFalse();

        select.Char('/');
        select.Char('n');
        await Assert.That(select.View).IsEquivalentTo([2]);
        select.Char(' ');
        await Assert.That(select.Checked).IsEquivalentTo([2]);
    }

    [Test]
    public async Task Enter_is_refused_with_nothing_checked()
    {
        var select = Checklist();

        await Assert.That(select.Accept()).IsFalse();
        await Assert.That(select.Problem).IsNotNull();
        select.Char(' ');
        await Assert.That(select.Problem).IsNull();
        await Assert.That(select.Accept()).IsTrue();
    }
}

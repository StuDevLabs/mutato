using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Several targets in one run, the config and plan side (ADR 0002, #630). <c>project</c> takes a string or an array
/// and a one-target config writes back as the string it always was; a run's targets must all be reached by its one
/// suite, built in one pass, and told apart by file name; each keeps its own history file; and their histories read as
/// one, with the suite named alike for every target.
/// </summary>
public class SeveralTargetsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mutato-targets-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private string Write(string relPath, string content)
    {
        var p = Path.Combine(_root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    private string Project(string relPath, params string[] references) => Write(relPath,
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
        + string.Concat(references.Select(r => $"<ProjectReference Include=\"{r}\" />"))
        + "</ItemGroup></Project>");

    [Test]
    public async Task Project_takes_an_array_and_resolves_each_path()
    {
        Write(".mutato/config.json", """{ "project": ["src/A/A.csproj", "src/B/B.csproj"] }""");

        var cfg = MutationConfig.Load(null, _root, out _);

        await Assert.That(cfg.Project).IsEquivalentTo(
            [Path.Combine(_root, "src", "A", "A.csproj"), Path.Combine(_root, "src", "B", "B.csproj")]);
    }

    [Test]
    public async Task One_target_writes_back_as_a_string_and_several_as_an_array()
    {
        var one = new MutationConfig { Project = ["src/A/A.csproj"] }.ToJson();
        var two = new MutationConfig { Project = ["src/A/A.csproj", "src/B/B.csproj"] }.ToJson();

        await Assert.That(one).Contains("\"project\": \"src/A/A.csproj\"");
        await Assert.That(two.Replace(" ", "").Replace("\n", "").Replace("\r", ""))
            .Contains("\"project\":[\"src/A/A.csproj\",\"src/B/B.csproj\"]");
    }

    [Test]
    public async Task A_project_that_is_neither_string_nor_array_is_a_config_error()
    {
        // Through the raw reader: Load exits the process on a malformed config. A JsonException is what it reports as
        // "invalid config"; anything else would escape as a crash.
        var bad = Write("mutation-config.json", """{ "project": 3 }""");
        var mixed = Write("mixed/mutation-config.json", """{ "project": ["a.csproj", 3] }""");
        var good = Write("good/mutation-config.json", """{ "project": ["a.csproj", "b.csproj"] }""");

        await Assert.That(MutationConfig.TryLoadLegacyRaw(bad)).IsNull();
        await Assert.That(MutationConfig.TryLoadLegacyRaw(mixed)).IsNull();
        await Assert.That(MutationConfig.TryLoadLegacyRaw(good)!.Project).IsEquivalentTo(["a.csproj", "b.csproj"]);
    }

    [Test]
    public async Task Several_targets_need_one_suite_that_reaches_each_of_them()
    {
        var core = Project("Core/Core.csproj");
        var extras = Project("Extras/Extras.csproj", "../Core/Core.csproj");
        var stray = Project("Stray/Stray.csproj");
        var tests = Project("Tests/Tests.csproj", "../Extras/Extras.csproj");

        // Core only through Extras: reached all the same.
        await Assert.That(Orchestrator.SeveralTargetsProblem([core, extras], null, tests, null)).IsNull();
        await Assert.That(Orchestrator.SeveralTargetsProblem([core, stray], null, tests, null))
            .Contains("doesn't reference Stray.csproj");
        await Assert.That(Orchestrator.SeveralTargetsProblem([core, extras], "tests.dll", null, null))
            .Contains("--tests-project");
        await Assert.That(Orchestrator.SeveralTargetsProblem([core, extras], null, tests, "Core.dll"))
            .Contains("--tests-project");
    }

    [Test]
    public async Task Two_targets_with_one_file_name_are_refused()
    {
        var a = Project("a/Lib/Lib.csproj");
        var b = Project("b/Lib/Lib.csproj");
        var tests = Project("Tests/Tests.csproj", "../a/Lib/Lib.csproj", "../b/Lib/Lib.csproj");

        await Assert.That(Orchestrator.SeveralTargetsProblem([a, b], null, tests, null)).Contains("both named Lib");
    }

    [Test]
    public async Task Each_target_keeps_its_own_history_file()
    {
        var core = Path.Combine(_root, "Core", "Core.csproj");
        var explicitPath = Path.Combine(_root, "h");

        await Assert.That(Orchestrator.HistoryPathFor(core, 1, explicitPath)).IsEqualTo(explicitPath);
        await Assert.That(Orchestrator.HistoryPathFor(core, 2, explicitPath)).IsEqualTo(explicitPath + ".Core.bin");
        await Assert.That(Orchestrator.HistoryPathFor(core, 2, null)).IsEqualTo(HistoryStore.DefaultPath(core));
    }

    [Test]
    public async Task The_run_names_its_targets_by_the_first_and_how_many_more()
    {
        await Assert.That(Orchestrator.DisplayName(["Core.dll"])).IsEqualTo("Core.dll");
        await Assert.That(Orchestrator.DisplayName(["Core.dll", "Extras.dll", "More.dll"])).IsEqualTo("Core.dll + 2");
    }

    [Test]
    public async Task Histories_read_as_one_keep_every_entry_and_the_first_files_run_count()
    {
        var a = new RunHistory { Runs = 7 };
        a.Entries[1] = new HistoryEntry(HistoryVerdict.Killed);
        a.Entries[2] = new HistoryEntry(HistoryVerdict.Survived);
        var b = new RunHistory { Runs = 3 };
        b.Entries[2] = new HistoryEntry(HistoryVerdict.Killed);
        b.Entries[3] = new HistoryEntry(HistoryVerdict.Survived);

        var union = RunHistory.Union([a, b]);

        await Assert.That(union.Runs).IsEqualTo(7u);
        await Assert.That(union.Entries.Keys.Order().ToList()).IsEquivalentTo(new List<ulong> { 1, 2, 3 });
        await Assert.That(union.Entries[2].Verdict).IsEqualTo(HistoryVerdict.Survived);
        await Assert.That(RunHistory.Union([a])).IsSameReferenceAs(a);
    }

    [Test]
    public async Task The_suite_is_named_within_the_checkout_whichever_target_asks()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        var tests = Project("test/Lib.Tests/Lib.Tests.csproj");

        await Assert.That(HistoryStore.SuiteId(tests)).IsEqualTo("test/Lib.Tests/Lib.Tests.csproj");
    }
}

namespace Engine.Tests;

/// <summary>
/// `mutato init` in a repo where discovery can't pick a (target, tests) pair on its own.
/// Interactively that's the inline picker (ProjectPicker); these runs are redirected, which is
/// the picker's other half — the same RANKED shortlist printed as ready-to-paste command lines.
/// Ranking is what both halves share, so asserting the printed order pins the picker's order too.
/// </summary>
public class ProjectPickerTests
{
    [Test]
    public async Task Ambiguous_repo_gets_a_ranked_shortlist_not_two_flat_lists()
    {
        using var repo = new ScratchRepo();
        repo.Library("Widgets.Core");
        repo.Library("Widgets.Http");
        // Two test projects each owning one library: nothing for discovery to break the tie with.
        repo.Tests("Widgets.Core.Tests", "Widgets.Core");
        repo.Tests("Widgets.Http.Tests", "Widgets.Http");
        // Spans both libraries and names neither: the weakest signals, so it must rank last.
        repo.Tests("Widgets.Data.Tests", "Widgets.Core", "Widgets.Http");

        var init = repo.Init();

        await Assert.That(init.ExitCode).IsEqualTo(1).Because(
            "nothing was set up, so init must fail:\n" + init.Merged);
        // Every candidate is offered as a command you can paste, not as a path to reassemble.
        await Assert.That(init.Merged).Contains(
            "--project src/Widgets.Core/Widgets.Core.csproj --tests-project test/Widgets.Core.Tests/Widgets.Core.Tests.csproj");
        await Assert.That(init.Merged).Contains("sole reference · name match");

        // Ranked: both sole-reference + name-match pairs beat anything Widgets.Data.Tests offers.
        var sole = init.Merged.IndexOf("test/Widgets.Http.Tests/Widgets.Http.Tests.csproj", StringComparison.Ordinal);
        var weak = init.Merged.IndexOf("test/Widgets.Data.Tests/Widgets.Data.Tests.csproj", StringComparison.Ordinal);
        await Assert.That(sole).IsGreaterThanOrEqualTo(0);
        await Assert.That(weak).IsGreaterThan(sole).Because(
            "'sole reference · name match' must outrank a bare 'referenced':\n" + init.Merged);
    }

    [Test]
    public async Task A_pinned_project_flag_narrows_the_shortlist_to_pairs_that_honour_it()
    {
        using var repo = new ScratchRepo();
        repo.Library("Widgets.Core");
        repo.Library("Widgets.Http");
        repo.Tests("Widgets.Core.Tests", "Widgets.Core");
        repo.Tests("Widgets.Http.Tests", "Widgets.Http");

        var init = repo.Init("--project", "src/Widgets.Core/Widgets.Core.csproj");

        // --project is a constraint, not a hint: Widgets.Http must not be offered at all.
        await Assert.That(init.Merged).Contains("src/Widgets.Core/Widgets.Core.csproj");
        await Assert.That(init.Merged).DoesNotContain("src/Widgets.Http/Widgets.Http.csproj");
    }

    [Test]
    public async Task An_unambiguous_repo_still_resolves_without_a_prompt()
    {
        using var repo = new ScratchRepo();
        repo.Library("Widgets.Core");
        repo.Tests("Widgets.Core.Tests", "Widgets.Core");

        var init = repo.Init();

        await Assert.That(init.ExitCode).IsEqualTo(0).Because(init.Merged);
        await Assert.That(init.StdOut).Contains("target: src/Widgets.Core/Widgets.Core.csproj");
        await Assert.That(init.StdOut).Contains($"wrote {Path.Combine(".mutato", "config.json")}");
        // Nothing was chosen, so nothing to teach: the flags line belongs to the picker only.
        await Assert.That(init.StdOut).DoesNotContain("flags :");
    }

    /// <summary>A throwaway src/ + test/ tree. The projects never build — discovery reads the
    /// csproj XML, and init stops before touching MSBuild.</summary>
    private sealed class ScratchRepo : IDisposable
    {
        public string Root
        {
            get;
        } = Directory.CreateTempSubdirectory("mutato-picker-").FullName;

        public void Library(string name) => Write(
            Path.Combine(Root, "src", name, $"{name}.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);

        public void Tests(string name, params string[] references) => Write(
            Path.Combine(Root, "test", name, $"{name}.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="xunit.v3" Version="3.0.0" /></ItemGroup>
              <ItemGroup>
            {string.Join(Environment.NewLine, references.Select(r =>
                $"""    <ProjectReference Include="../../src/{r}/{r}.csproj" />"""))}
              </ItemGroup>
            </Project>
            """);

        public ProcResult Init(params string[] args) =>
            Harness.Run("dotnet", ["exec", Harness.MutateDll, "init", .. args], Root, timeoutSec: 60);

        private static void Write(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch { /* best effort: a temp dir left behind is not a test failure */ }
        }
    }
}

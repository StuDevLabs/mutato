namespace Engine.Tests;

/// <summary>
/// `mutato init` in a repo where the targets or suites need choosing (ADR 0002, #633). Interactively that's two
/// checklists, targets then suites (ProjectPicker.ResolveSets); these runs are redirected, which is the other half —
/// the suggestion printed as one ready-to-paste command, with the suite → target table to edit it from.
/// </summary>
public class ProjectPickerTests
{
    [Test]
    public async Task An_ambiguous_repo_gets_the_suggestion_as_one_command()
    {
        using var repo = new ScratchRepo();
        repo.Library("Widgets.Core");
        repo.Library("Widgets.Http");
        repo.Tests("Widgets.Core.Tests", "Widgets.Core");
        repo.Tests("Widgets.Http.Tests", "Widgets.Http");
        // Spans both libraries and names neither: checked for referencing them, and swept after the named suites.
        repo.Tests("Widgets.Data.Tests", "Widgets.Core", "Widgets.Http");

        var init = repo.Init();

        await Assert.That(init.ExitCode).IsEqualTo(1).Because(
            "nothing was set up, so init must fail:\n" + init.Merged);
        await Assert.That(init.Merged).Contains(
            "mutato init --project src/Widgets.Core/Widgets.Core.csproj --project src/Widgets.Http/Widgets.Http.csproj"
            + " --tests-project test/Widgets.Core.Tests/Widgets.Core.Tests.csproj"
            + " --tests-project test/Widgets.Http.Tests/Widgets.Http.Tests.csproj"
            + " --tests-project test/Widgets.Data.Tests/Widgets.Data.Tests.csproj");
        // The table: each suite with the targets it reaches.
        await Assert.That(init.Merged).Contains("Widgets.Core*, Widgets.Http*");
        await Assert.That(File.Exists(Path.Combine(repo.Root, ".mutato", "config.json"))).IsFalse();
    }

    [Test]
    public async Task A_pinned_project_flag_skips_the_first_list()
    {
        using var repo = new ScratchRepo();
        repo.Library("Widgets.Core");
        repo.Library("Widgets.Http");
        repo.Tests("Widgets.Core.Tests", "Widgets.Core");
        repo.Tests("Widgets.Http.Tests", "Widgets.Http");

        var init = repo.Init("--project", "src/Widgets.Core/Widgets.Core.csproj");

        // --project is a constraint, not a hint: Widgets.Http must not be offered at all, and the one suite that
        // reaches Widgets.Core is taken without asking.
        await Assert.That(init.ExitCode).IsEqualTo(0).Because(init.Merged);
        await Assert.That(init.StdOut).Contains("tests : test/Widgets.Core.Tests/Widgets.Core.Tests.csproj");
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

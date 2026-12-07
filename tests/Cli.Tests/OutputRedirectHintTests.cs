using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #571: mutato builds every project into bin/mutato-&lt;config&gt;, so a custom target that
/// hardcodes bin/$(Configuration) (Markdig's SpecFileGen step runs
/// <c>dotnet ../SpecFileGen/bin/$(Configuration)/$(TargetFramework)/SpecFileGen.dll</c>) fails
/// on a fresh clone. The failed build says so only when the path it missed is under
/// bin/&lt;config&gt; while mutato's copy exists under bin/mutato-&lt;config&gt;.
/// </summary>
public class OutputRedirectHintTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-redirect-hint-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    string Touch(string relative)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    // Markdig df722d0's error, verbatim apart from the clone root.
    string MarkdigError(string configuration = "Debug") =>
        $"{dir}/src/Markdig.Tests/Markdig.Tests.csproj(49,5): error MSB3073: The command \"dotnet "
        + $"{dir}/src/Markdig.Tests/../SpecFileGen/bin/{configuration}/net10.0/SpecFileGen.dll\" exited with code 1. "
        + "[TargetFramework=net10.0]";

    static readonly string SpecFileGenProject = Path.Combine("src", "SpecFileGen", "SpecFileGen.csproj");

    [Test]
    public async Task A_hardcoded_bin_config_path_names_the_redirect_and_the_project_to_build()
    {
        Touch("src/SpecFileGen/SpecFileGen.csproj");
        Touch("src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");

        var hint = BuildTooling.OutputRedirectHint(MarkdigError(), "Debug", dir);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(
            Path.Combine("src", "SpecFileGen", "bin", "Debug", "net10.0", "SpecFileGen.dll"));
        await Assert.That(hint).Contains("bin/mutato-Debug/");
        await Assert.That(hint).Contains("dotnet build " + SpecFileGenProject + " -c Debug");
    }

    [Test]
    public async Task The_command_builds_the_project_mutato_built_once_for_every_missing_path()
    {
        // #614: Parlot's test build reads two hardcoded outputs. Naming each owner took two rounds,
        // since MSBuild reports one before it gets to the other; a plain build of the test
        // project writes both.
        Touch("src/Parlot/Parlot.csproj");
        Touch("src/Parlot/bin/mutato-Debug/netstandard2.0/Parlot.dll");
        Touch("src/Samples/Samples.csproj");
        Touch("src/Samples/bin/mutato-Debug/net10.0/Samples.dll");
        var tests = Touch("test/Parlot.Tests/Parlot.Tests.csproj");
        File.WriteAllText(tests, """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../../src/Parlot/Parlot.csproj" />
                <ProjectReference Include="../../src/Samples/Samples.csproj" />
              </ItemGroup>
            </Project>
            """);
        var error = $"error MSB3030: Could not copy the file \"{dir}/src/Parlot/bin/Debug/netstandard2.0/Parlot.dll\" "
            + "because it was not found.\n"
            + $"error MSB3030: Could not copy the file \"{dir}/src/Samples/bin/Debug/net10.0/Samples.dll\" "
            + "because it was not found.";

        var hint = BuildTooling.OutputRedirectHint(error, "Debug", dir, builtProject: tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(Path.Combine("src", "Samples", "bin", "Debug", "net10.0", "Samples.dll"));
        await Assert.That(hint).Contains(
            "Build Parlot.Tests.csproj normally once, which writes the bin/Debug/ output of every project it references, "
            + "then rerun mutato:");
        await Assert.That(hint.Split('\n').Count(l => l.TrimStart().StartsWith("dotnet build"))).IsEqualTo(1);
        await Assert.That(hint).Contains(
            "dotnet build " + Path.Combine("test", "Parlot.Tests", "Parlot.Tests.csproj") + " -c Debug");
    }

    [Test]
    public async Task An_owner_the_built_project_does_not_reference_keeps_its_own_build()
    {
        // Markdig's shape: the test build runs SpecFileGen's output by path, with no reference to it.
        Touch("src/SpecFileGen/SpecFileGen.csproj");
        Touch("src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");
        var tests = Touch("src/Markdig.Tests/Markdig.Tests.csproj");

        var hint = BuildTooling.OutputRedirectHint(MarkdigError(), "Debug", dir, builtProject: tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains("Build these normally once, in order (Markdig.Tests.csproj, last,");
        var builds = hint
            .Split('\n')
            .Where(l => l.TrimStart().StartsWith("dotnet build"))
            .Select(l => l.Trim())
            .ToList();
        // SpecFileGen first: the test project's build step runs its output.
        await Assert.That(string.Join(" | ", builds)).IsEqualTo(
            "dotnet build " + SpecFileGenProject + " -c Debug | "
            + "dotnet build " + Path.Combine("src", "Markdig.Tests", "Markdig.Tests.csproj") + " -c Debug");
    }

    [Test]
    public async Task A_copied_build_time_input_says_a_plain_build_brings_it_unmutated()
    {
        // lunet b828d95 (#857): Lunet.Api.DotNet copies the extractor's output as Content from a hardcoded
        // ..\Lunet.Api.DotNet.Extractor\bin\$(Configuration)\… path. A plain build of the tests writes it, but what the
        // build copies is then the plain build: a test that runs the copy runs no mutant of the extractor.
        Touch("src/Lunet.Api.DotNet.Extractor/Lunet.Api.DotNet.Extractor.csproj");
        Touch("src/Lunet.Api.DotNet.Extractor/bin/mutato-Debug/netstandard2.0/Lunet.Api.DotNet.Extractor.dll");
        Touch("src/Lunet.Api.DotNet/Lunet.Api.DotNet.csproj");
        var tests = Touch("src/Lunet.Tests/Lunet.Tests.csproj");
        File.WriteAllText(tests, """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="..\Lunet.Api.DotNet\Lunet.Api.DotNet.csproj" />
                <ProjectReference Include="..\Lunet.Api.DotNet.Extractor\Lunet.Api.DotNet.Extractor.csproj" />
              </ItemGroup>
            </Project>
            """);
        var error = "2>/sdk/Microsoft.Common.CurrentVersion.targets(5455,5): error MSB3030: Could not copy the file "
            + $"\"{dir}/src/Lunet.Api.DotNet.Extractor/bin/Debug/netstandard2.0/Lunet.Api.DotNet.Extractor.dll\" "
            + $"because it was not found. [{dir}/src/Lunet.Api.DotNet/Lunet.Api.DotNet.csproj::TargetFramework=net10.0]";

        var hint = BuildTooling.OutputRedirectHint(error, "Debug", dir, builtProject: tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(
            "dotnet build " + Path.Combine("src", "Lunet.Tests", "Lunet.Tests.csproj") + " -c Debug");
        await Assert.That(hint).Contains(
            "What the build takes from bin/Debug/ is then your own, unmutated build: a test that runs that copy");
    }

    [Test]
    public async Task The_configuration_is_the_one_mutato_built()
    {
        Touch("src/SpecFileGen/SpecFileGen.csproj");
        Touch("src/SpecFileGen/bin/mutato-Release/net10.0/SpecFileGen.dll");

        await Assert.That(BuildTooling.OutputRedirectHint(MarkdigError("Release"), "Release", dir))
            .Contains("dotnet build " + SpecFileGenProject + " -c Release");
        await Assert.That(BuildTooling.OutputRedirectHint(MarkdigError("Debug"), "Release", dir)).IsNull();
    }

    [Test]
    public async Task No_hint_when_mutato_built_no_copy_either()
    {
        Touch("src/SpecFileGen/SpecFileGen.csproj");

        await Assert.That(BuildTooling.OutputRedirectHint(MarkdigError(), "Debug", dir)).IsNull();
    }

    [Test]
    public async Task No_hint_when_the_named_path_exists()
    {
        // A plain build already ran, so the missing output isn't why this build failed.
        Touch("src/SpecFileGen/SpecFileGen.csproj");
        Touch("src/SpecFileGen/bin/Debug/net10.0/SpecFileGen.dll");
        Touch("src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");

        await Assert.That(BuildTooling.OutputRedirectHint(MarkdigError(), "Debug", dir)).IsNull();
    }

    [Test]
    public async Task No_hint_for_an_error_that_names_no_path()
    {
        await Assert.That(BuildTooling.OutputRedirectHint("Foo.cs(3,1): error CS1002: ; expected", "Debug", dir))
            .IsNull();
    }

    [Test]
    public async Task Backslashed_paths_and_a_quoted_copy_error_are_read_too()
    {
        Touch("tools/Gen/Gen.csproj");
        Touch("tools/Gen/bin/mutato-Debug/net8.0/Gen.dll");
        var error = $"error MSB3030: Could not copy the file \"{dir}\\tools\\Gen\\bin\\Debug\\net8.0\\Gen.dll\" "
            + "because it was not found.";

        await Assert.That(BuildTooling.OutputRedirectHint(error.Replace(dir, dir.Replace('/', '\\')), "Debug", dir))
            .Contains("dotnet build " + Path.Combine("tools", "Gen", "Gen.csproj") + " -c Debug");
    }

    [Test]
    public async Task With_several_project_files_the_hint_names_the_folder_and_them()
    {
        // A bare `dotnet build -c Debug` from wherever the user stands builds the wrong thing, or nothing.
        Touch("src/SpecFileGen/A.csproj");
        Touch("src/SpecFileGen/B.csproj");
        Touch("src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");

        var hint = BuildTooling.OutputRedirectHint(MarkdigError(), "Debug", dir);

        await Assert.That(hint).Contains(
            "dotnet build " + Path.Combine(
                "src",
                "SpecFileGen",
                "<project>") + " -c Debug   (one of: A.csproj, B.csproj)");
    }

    [Test]
    public async Task Without_a_project_file_the_hint_suggests_a_plain_build()
    {
        Touch("src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");

        var hint = BuildTooling.OutputRedirectHint(MarkdigError(), "Debug", dir);

        await Assert.That(hint).Contains("dotnet build -c Debug");
    }

    [Test]
    public async Task A_path_with_spaces_is_read_whole_and_quoted_in_the_command()
    {
        Touch("My Repo/tools/Code Gen/Code Gen.csproj");
        Touch("My Repo/tools/Code Gen/bin/mutato-Debug/net10.0/Code Gen.dll");
        var error = $"error MSB3073: The command \"dotnet {dir}/My Repo/tools/Code Gen/bin/Debug/net10.0/Code Gen.dll\" "
            + "exited with code 1.";

        var hint = BuildTooling.OutputRedirectHint(error, "Debug", dir);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(
            Path.Combine("My Repo", "tools", "Code Gen", "bin", "Debug", "net10.0", "Code Gen.dll"));
        await Assert.That(hint).Contains(
            "dotnet build \"" + Path.Combine("My Repo", "tools", "Code Gen", "Code Gen.csproj") + "\" -c Debug");
    }

    [Test]
    public async Task Of_two_paths_in_one_command_only_the_redirected_one_is_named()
    {
        Touch("tools/Gen/Gen.csproj");
        Touch("tools/Gen/bin/mutato-Debug/net10.0/Gen.dll");
        var error = $"error MSB3073: The command \"dotnet {dir}/other/Tool.dll {dir}/tools/Gen/bin/Debug/net10.0/Gen.dll\" "
            + "exited with code 1.";

        await Assert.That(BuildTooling.OutputRedirectHint(error, "Debug", dir))
            .Contains("dotnet build " + Path.Combine("tools", "Gen", "Gen.csproj") + " -c Debug");
    }

    [Test]
    public async Task A_quoted_path_ends_only_at_its_closing_quote()
    {
        // mutato's net10.0 directory exists, but not the file the quotes name.
        Touch("tools/Gen/Gen.csproj");
        Touch("tools/Gen/bin/mutato-Debug/net10.0/Other.dll");
        var error = $"error MSB3030: Could not copy the file \"{dir}/tools/Gen/bin/Debug/net10.0 extra/Gen.dll\" "
            + "because it was not found.";

        await Assert.That(BuildTooling.OutputRedirectHint(error, "Debug", dir)).IsNull();
    }

    [Test]
    public async Task A_relative_path_resolves_against_the_file_that_reported_it()
    {
        Touch("src/SpecFileGen/SpecFileGen.csproj");
        Touch("src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");
        var error = $"{dir}/src/Markdig.Tests/Markdig.Tests.csproj(30,5): error MSB3030: Could not copy the file "
            + "\"../SpecFileGen/bin/Debug/net10.0/SpecFileGen.dll\" because it was not found. [TargetFramework=net10.0]";

        var hint = BuildTooling.OutputRedirectHint(error, "Debug", dir);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(
            Path.Combine("src", "SpecFileGen", "bin", "Debug", "net10.0", "SpecFileGen.dll"));
        await Assert.That(hint).Contains("dotnet build " + SpecFileGenProject + " -c Debug");
    }

    [Test]
    public async Task The_reporting_file_may_hold_parentheses()
    {
        Touch("repo (copy)/src/SpecFileGen/SpecFileGen.csproj");
        Touch("repo (copy)/src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");
        var error = $"{dir}/repo (copy)/src/Markdig.Tests/Markdig.Tests.csproj(30,5): error MSB3030: Could not copy the file "
            + "\"../SpecFileGen/bin/Debug/net10.0/SpecFileGen.dll\" because it was not found.";

        await Assert.That(BuildTooling.OutputRedirectHint(error, "Debug", dir))
            .Contains(Path.Combine("repo (copy)", "src", "SpecFileGen", "SpecFileGen.csproj"));
    }

    [Test]
    public async Task A_relative_path_from_an_imported_targets_file_resolves_against_the_project()
    {
        // A task resolves relative items against the project directory, not the .targets file
        // that holds it; MSBuild's console line names the project in its trailing brackets.
        Touch("src/SpecFileGen/SpecFileGen.csproj");
        Touch("src/SpecFileGen/bin/mutato-Debug/net10.0/SpecFileGen.dll");
        var error = $"{dir}/build/Copy.targets(10,5): error MSB3030: Could not copy the file "
            + "\"../SpecFileGen/bin/Debug/net10.0/SpecFileGen.dll\" because it was not found. "
            + $"[{dir}/src/Markdig.Tests/Markdig.Tests.csproj::TargetFramework=net10.0]";

        await Assert.That(BuildTooling.OutputRedirectHint(error, "Debug", dir))
            .Contains("dotnet build " + SpecFileGenProject + " -c Debug");
    }

    [Test]
    public async Task A_path_that_starts_at_bin_resolves_against_its_project()
    {
        Touch("App/App.csproj");
        Touch("App/bin/mutato-Debug/net10.0/Gen.dll");
        var error = $"{dir}/App/App.csproj(10,5): error MSB3030: Could not copy the file "
            + "\"bin/Debug/net10.0/Gen.dll\" because it was not found.";

        await Assert.That(BuildTooling.OutputRedirectHint(error, "Debug", dir))
            .Contains("dotnet build " + Path.Combine("App", "App.csproj") + " -c Debug");
    }

    [Test]
    public async Task A_bin_directory_at_the_filesystem_root_is_no_crash()
    {
        await Assert.That(
                BuildTooling.OutputRedirectHint(
                    "error MSB3030: Could not copy the file \"/bin/Debug/x.dll\".",
                    "Debug",
                    dir))
            .IsNull();
    }

    [Test]
    public async Task Bin_casing_matches_only_where_the_filesystem_ignores_case()
    {
        // Windows and macOS: BIN\Debug is bin\Debug. Linux: a different directory.
        Touch("Tool/Tool.csproj");
        Touch("Tool/bin/mutato-Debug/net10.0/Tool.dll");
        var error = $"error MSB3030: Could not copy the file \"{dir}/Tool/BIN/Debug/net10.0/Tool.dll\" because it was not found.";

        await Assert.That(BuildTooling.OutputRedirectHint(error, "Debug", dir, ignoreCase: true))
            .Contains("dotnet build " + Path.Combine("Tool", "Tool.csproj") + " -c Debug");
        await Assert.That(BuildTooling.OutputRedirectHint(error, "Debug", dir, ignoreCase: false)).IsNull();
    }
}

namespace Engine.Tests;

/// <summary>
/// #571 end to end: a build step that hardcodes bin/$(Configuration) can't see the output mutato
/// redirected into bin/mutato-&lt;config&gt;, so the build fails, and the failure has to say why.
/// The awkward shape is pinned here through real MSBuild logs: a Copy task in an imported
/// .targets file, two levels away from the project, naming a path relative to the project
/// (tasks resolve relative items against the project directory, not the file that declares
/// them). Resolved against the .targets file's own directory, the path points nowhere and no hint
/// prints. The errors-only log mutato shows names the project in trailing brackets whenever the
/// error comes from a file other than the project, and that is the base the hint resolves from.
/// </summary>
public class OutputRedirectHintTests
{
    [Test]
    public async Task An_imported_copy_of_hardcoded_bin_config_output_gets_the_redirect_hint()
    {
        var root = Harness.CopyFixture("KnownVerdicts", "output-redirect-hint");
        var targets = Path.Combine(root, "build", "targets", "CopyTool.targets");
        Directory.CreateDirectory(Path.GetDirectoryName(targets)!);
        File.WriteAllText(targets, """
            <Project>
              <Target Name="CopyToolOutput" AfterTargets="ResolveProjectReferences">
                <Copy SourceFiles="..\KnownVerdicts\bin\$(Configuration)\$(TargetFramework)\KnownVerdicts.dll"
                      DestinationFolder="$(IntermediateOutputPath)tool" />
              </Target>
            </Project>
            """);
        var testsProj = Path.Combine(root, "KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj");
        File.WriteAllText(testsProj, File.ReadAllText(testsProj)
            .Replace("</Project>", """  <Import Project="..\build\targets\CopyTool.targets" />""" + "\n</Project>"));

        var r = Harness.MutateIn(root,
            "--project", Path.Combine(root, "KnownVerdicts", "KnownVerdicts.csproj"),
            "--tests-project", testsProj,
            "--baseline-only",
            "--no-html");

        await Assert.That(r.TimedOut).IsFalse().Because("mutato timed out:\n" + r.Merged);
        await Assert.That(r.ExitCode).IsEqualTo(1).Because("the copy must fail the build:\n" + r.Merged);
        await Assert.That(r.Merged).Contains("CopyTool.targets").Because(r.Merged);
        await Assert.That(r.Merged).Contains("MSB3030").Because(r.Merged);
        await Assert.That(r.Merged).Contains("mutato builds every project into bin/mutato-Debug/").Because(r.Merged);
        await Assert.That(r.Merged)
            .Contains("dotnet build " + Path.Combine("KnownVerdicts.Tests", "KnownVerdicts.Tests.csproj") + " -c Debug")
            .Because(r.Merged);
        await Assert.That(
                File.Exists(Path.Combine(root, "KnownVerdicts", "bin", "Debug", "net10.0", "KnownVerdicts.dll")))
            .IsFalse().Because("mutato must not build the user's real output to get past the failure");
    }
}

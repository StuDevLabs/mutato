using System.Collections.Concurrent;
using Mutato.Cli;
using Mutato.Cli.Build;

namespace Cli.Tests;

/// <summary>
/// How few MSBuild evaluations the build's set-up costs, and how many it makes at once. Each is a process of about a
/// second, so a single-framework project's frameworks and its other properties come from one evaluation, and
/// independent reads run side by side; a read that fails ahead still fails where the caller reads it.
/// </summary>
public class PropertyReadsTests
{
    sealed class Msbuild
    {
        public readonly ConcurrentQueue<(string Proj, string? Tf, string Names)> Evaluations = new();
        public Func<string, string?, string[], PropertyRead>? Answer;

        public PropertyRead Evaluate(string proj, string? tf, string[] names)
        {
            Evaluations.Enqueue((Path.GetFileName(proj), tf, string.Join(',', names)));
            return Answer?.Invoke(proj, tf, names) ?? Declared(proj, tf, names);
        }

        // Single.csproj targets net10.0; Multi.csproj targets net8.0 and net10.0. Every other property reads as
        // "<name>@<framework>".
        static PropertyRead Declared(string proj, string? tf, string[] names)
        {
            var multi = Path.GetFileName(proj) == "Multi.csproj";
            var values = names.Select(n => n switch
            {
                "TargetFramework" => tf ?? (multi ? "" : "net10.0"),
                "TargetFrameworks" => multi ? "net8.0;net10.0" : "",
                _ => $"{n}@{tf ?? (multi ? "" : "net10.0")}",
            }).ToArray();
            return new PropertyRead(true, values, 0, "", "");
        }
    }

    static readonly string[] Target = ["TargetFileName", "IntermediateOutputPath"];

    [Test]
    public async Task A_single_framework_project_reads_its_framework_and_properties_in_one_evaluation()
    {
        var msbuild = new Msbuild();
        var reads = new PropertyReads(msbuild.Evaluate);

        var tfms = reads.Tfms("Single.csproj", Target);
        var props = reads.Props("Single.csproj", "net10.0", Target);

        await Assert.That(tfms.Tfms).IsEquivalentTo(new[] { "net10.0" });
        await Assert.That(props.Values).IsEquivalentTo(new[]
        {
            "TargetFileName@net10.0",
            "IntermediateOutputPath@net10.0"
        });
        await Assert.That(msbuild.Evaluations.Select(e => e.Names))
            .IsEquivalentTo(new[] { "TargetFramework,TargetFrameworks,TargetFileName,IntermediateOutputPath" });

        // Taken once: a later read evaluates afresh.
        reads.Props("Single.csproj", "net10.0", Target);
        await Assert.That(msbuild.Evaluations.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_multi_framework_project_or_another_framework_reads_its_properties_for_that_framework()
    {
        var msbuild = new Msbuild();
        var reads = new PropertyReads(msbuild.Evaluate);

        reads.Tfms("Multi.csproj", Target);
        var multi = reads.Props("Multi.csproj", "net8.0", Target);
        reads.Tfms("Single.csproj", Target);
        var other = reads.Props("Single.csproj", "net8.0", Target);
        var fewer = reads.Props("Single.csproj", "net10.0", ["TargetFileName", "TargetPath"]);

        await Assert.That(multi.Values![0]).IsEqualTo("TargetFileName@net8.0");
        await Assert.That(other.Values![0]).IsEqualTo("TargetFileName@net8.0");
        await Assert.That(fewer.Values![1]).IsEqualTo("TargetPath@net10.0");
        await Assert.That(msbuild.Evaluations.Where(e => e.Tf is not null).Select(e => (e.Proj, e.Tf)))
            .IsEquivalentTo(new[]
            {
                ("Multi.csproj", (string?)"net8.0"),
                ("Single.csproj", "net8.0"),
                ("Single.csproj", "net10.0"),
            });
    }

    [Test]
    public async Task Frameworks_read_ahead_are_read_at_once_and_only_once()
    {
        var msbuild = new Msbuild();
        using var together = new Barrier(3);
        var met = 0;
        msbuild.Answer = (proj, tf, names) =>
        {
            if (together.SignalAndWait(TimeSpan.FromSeconds(10)))
            {
                Interlocked.Increment(ref met);
            }
            return new PropertyRead(true, [.. names.Select(_ => "net10.0")], 0, "", "");
        };
        var reads = new PropertyReads(msbuild.Evaluate);

        reads.TfmsAhead([("A.csproj", Target), ("B.csproj", Target), ("C.csproj", [])]);
        msbuild.Answer = null;
        reads.Tfms("A.csproj");
        reads.Tfms("C.csproj");

        await Assert.That(met).IsEqualTo(3);
        await Assert.That(msbuild.Evaluations.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Properties_read_ahead_are_read_at_once_and_taken_once()
    {
        var msbuild = new Msbuild();
        using var together = new Barrier(2);
        var met = 0;
        msbuild.Answer = (proj, tf, names) =>
        {
            if (together.SignalAndWait(TimeSpan.FromSeconds(10)))
            {
                Interlocked.Increment(ref met);
            }
            return new PropertyRead(true, [.. names.Select(n => $"{n}@{tf}")], 0, "", "");
        };
        var reads = new PropertyReads(msbuild.Evaluate);

        reads.PropsAhead([("Multi.csproj", "net8.0", Target), ("Multi.csproj", "net10.0", Target)]);
        msbuild.Answer = null;
        var net10 = reads.Props("Multi.csproj", "net10.0", Target);
        var net8 = reads.Props("Multi.csproj", "net8.0", Target);

        await Assert.That(met).IsEqualTo(2);
        await Assert.That((net8.Values![0], net10.Values![0]))
            .IsEqualTo(("TargetFileName@net8.0", "TargetFileName@net10.0"));
        await Assert.That(msbuild.Evaluations.Count).IsEqualTo(2);

        reads.Props("Multi.csproj", "net8.0", Target);
        await Assert.That(msbuild.Evaluations.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Starting_the_same_ahead_read_twice_evaluates_only_once()
    {
        var msbuild = new Msbuild();
        var reads = new PropertyReads(msbuild.Evaluate);

        reads.PropsAhead([("Multi.csproj", "net10.0", Target)]);
        reads.PropsAhead([("Multi.csproj", "net10.0", Target)]);

        await Assert.That(msbuild.Evaluations.Count).IsEqualTo(1);
        await Assert.That(reads.Props("Multi.csproj", "net10.0", Target).Values![0])
            .IsEqualTo("TargetFileName@net10.0");
    }

    [Test]
    public async Task Wrap_assemblies_property_formats_lowercase_pipe_delimited_names()
    {
        await Assert.That(BuildTooling.WrapAssembliesProp(["Polly.dll"]))
            .IsEqualTo("|polly.dll|");
        await Assert.That(BuildTooling.WrapAssembliesProp(["Core.dll", "Extras.DLL"]))
            .IsEqualTo("|core.dll|extras.dll|");
    }

    [Test]
    public async Task A_read_beside_the_framework_is_not_read_ahead_again()
    {
        var msbuild = new Msbuild();
        var reads = new PropertyReads(msbuild.Evaluate);

        reads.Tfms("Single.csproj", Target);
        reads.PropsAhead([("Single.csproj", "net10.0", Target)]);

        await Assert.That(msbuild.Evaluations.Count).IsEqualTo(1);
        await Assert.That(reads.Props("Single.csproj", "net10.0", Target).Values![0])
            .IsEqualTo("TargetFileName@net10.0");
    }

    [Test]
    public async Task A_read_that_fails_ahead_fails_when_it_is_taken()
    {
        var msbuild = new Msbuild
        {
            Answer = (proj, tf, names) => Path.GetFileName(proj) == "Broken.csproj"
                ? throw new InvalidOperationException("no dotnet")
                : new PropertyRead(false, null, 1, "MSBUILD : error MSB4025: The project file could not be loaded.", ""),
        };
        var reads = new PropertyReads(msbuild.Evaluate);

        reads.TfmsAhead([("Broken.csproj", []), ("Bad.csproj", [])]);
        reads.PropsAhead([("Broken.csproj", "net10.0", Target)]);

        await Assert.That(() => reads.Tfms("Broken.csproj")).Throws<InvalidOperationException>();
        await Assert.That(() => reads.Props("Broken.csproj", "net10.0", Target)).Throws<InvalidOperationException>();
        var bad = reads.Tfms("Bad.csproj");
        await Assert.That(bad.Evaluated).IsFalse();
        await Assert.That(bad.Stdout).Contains("MSB4025");
        await Assert.That(msbuild.Evaluations.Count).IsEqualTo(3);
    }

    /// <summary>A target the tests' reference pins to a framework builds with that framework set, so its properties
    /// aren't taken from the framework read, which has none set: a Directory.Build.props can name its output by it.
    /// </summary>
    [Test]
    [Arguments("""<ProjectReference Include="../Lib/Lib.csproj" />""", true)]
    [Arguments("""<ProjectReference Include="../Lib/Lib.csproj" SetTargetFramework="TargetFramework=net8.0" />""", false)]
    [Arguments("""<ProjectReference Include="../Lib/Lib.csproj"><AdditionalProperties>TargetFramework=net8.0</AdditionalProperties></ProjectReference>""", false)]
    public async Task A_target_the_tests_pin_to_a_framework_reads_nothing_beside_its_frameworks(string reference,
        bool beside)
    {
        var root = Directory.CreateTempSubdirectory("mutato-pinned-");
        try
        {
            var tests = Path.Combine(root.FullName, "Lib.Tests", "Lib.Tests.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(tests)!);
            File.WriteAllText(
                tests,
                $"""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{reference}</ItemGroup></Project>""");
            var lib = Path.Combine(root.FullName, "Lib", "Lib.csproj");

            await Assert.That(SuiteBuild.ReadBesideFrameworks(tests, lib).Length > 0).IsEqualTo(beside);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}

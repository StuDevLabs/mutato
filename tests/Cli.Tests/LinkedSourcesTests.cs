using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A target source file the test project also compiles (#572: FluentValidation's test project has
/// <c>&lt;Compile Include="..\FluentValidation\Internal\ExtensionsInternal.cs"/&gt;</c>). Its tests exercise
/// their own copy, so a target mutant in that file they check reads as untested. The test assembly's PDB lists
/// every file it was compiled from; a target file among them is the warning.
/// </summary>
public class LinkedSourcesTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";

    private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

    private static Mutant Mut(int id, string file) => new()
    {
        Id = id,
        DeclaringType = "T",
        MethodName = "M",
        Operator = "Arithmetic",
        Symbol = "+ -> -",
        Source = new SourceInfo(file, 1, 1, 1, 2, "x"),
    };

    [Test]
    public async Task A_target_file_the_tests_also_compile_is_found_with_its_mutant_count()
    {
        var linked = P("src", "Lib", "Internal", "Extensions.cs");
        var catalog = new[] { Mut(1, linked), Mut(2, linked), Mut(3, P("src", "Lib", "Validator.cs")) };
        var docs = new[] { P("tests", "Lib.Tests", "ValidatorTests.cs"), linked };

        var found = LinkedSources.Find(catalog, docs);

        await Assert.That(found).Count().IsEqualTo(1);
        await Assert.That(found[0].File).IsEqualTo(linked);
        await Assert.That(found[0].Mutants).IsEqualTo(2);
    }

    [Test]
    public async Task No_shared_file_finds_nothing()
    {
        var catalog = new[] { Mut(1, P("src", "Lib", "Validator.cs")) };
        var docs = new[] { P("tests", "Lib.Tests", "Validator.cs") };

        await Assert.That(LinkedSources.Find(catalog, docs)).IsEmpty();
    }

    [Test]
    public async Task A_relative_include_resolves_before_it_is_compared()
    {
        // MSBuild hands csc the item as written: ..\Lib\Internal\Extensions.cs from the tests' directory.
        var linked = P("src", "Lib", "Internal", "Extensions.cs");
        var doc = P("src", "Lib.Tests") + "/../Lib/Internal/Extensions.cs";

        var found = LinkedSources.Find([Mut(1, linked)], [doc]);

        await Assert.That(found).Count().IsEqualTo(1);
    }

    [Test]
    public async Task A_deterministic_source_root_path_matches_by_its_repo_relative_tail()
    {
        // ContinuousIntegrationBuild maps the repo root to /_/ in the PDB; the target's catalog keeps real paths.
        var linked = P("src", "Lib", "Internal", "Extensions.cs");

        var found = LinkedSources.Find([Mut(1, linked)], ["/_/src/Lib/Internal/Extensions.cs"]);

        await Assert.That(found).Count().IsEqualTo(1);
        // The tail must match whole segments: /_/Extensions.cs is not .../Internal/MyExtensions.cs.
        await Assert.That(LinkedSources.Find([Mut(1, P("src", "MyExtensions.cs"))], ["/_/Extensions.cs"])).IsEmpty();
    }

    [Test]
    public async Task Paths_differing_only_in_case_are_different_files_on_linux()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var upper = P("src", "A.cs");
        var lower = P("src", "a.cs");

        var found = LinkedSources.Find([Mut(1, upper), Mut(2, lower)], [lower, "/_/src/a.cs"]);

        await Assert.That(found).Count().IsEqualTo(1);
        await Assert.That(found[0].File).IsEqualTo(lower);
        await Assert.That(found[0].Mutants).IsEqualTo(1);
    }

    [Test]
    public async Task Files_are_listed_most_mutants_first()
    {
        var a = P("src", "A.cs");
        var b = P("src", "B.cs");
        var found = LinkedSources.Find([Mut(1, a), Mut(2, b), Mut(3, b)], [a, b]);

        await Assert.That(found.Select(f => f.File)).IsEquivalentTo([b, a]);
    }

    [Test]
    [Arguments(DebugInformationFormat.PortablePdb)]
    [Arguments(DebugInformationFormat.Embedded)]
    public async Task Documents_are_read_from_the_tests_pdb_beside_or_inside_the_assembly(DebugInformationFormat format)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "linked-sources", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var own = Path.Combine(dir, "tests", "SuiteTests.cs");
            var linked = Path.Combine(dir, "src", "Lib", "Internal", "Extensions.cs");
            var dll = Emit(dir, format,
                (own, "public class SuiteTests { public int Run() => Extensions.Twice(2); }"),
                (linked, "static class Extensions { public static int Twice(int x) => x * 2; }"));

            var docs = LinkedSources.DocumentsOf(dll);

            await Assert.That(docs).Contains(own);
            await Assert.That(docs).Contains(linked);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task An_assembly_with_no_pdb_yields_no_documents()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "linked-sources", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dll = Emit(dir, DebugInformationFormat.PortablePdb,
                (Path.Combine(dir, "A.cs"), "public class A { public int B() => 1; }"));
            File.Delete(Path.ChangeExtension(dll, ".pdb"));

            await Assert.That(LinkedSources.DocumentsOf(dll)).IsEmpty();
            await Assert.That(LinkedSources.DocumentsOf(Path.Combine(dir, "missing.dll"))).IsEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task The_warning_names_each_file_relative_to_the_repo_and_says_why_it_matters()
    {
        var found = new[]
        {
            new LinkedSource(P("src", "Lib", "Internal", "Extensions.cs"), 12),
            new LinkedSource(P("src", "Lib", "Internal", "Tracking.cs"), 1),
        };

        var text = LinkedSources.Describe(found, "Lib.Tests.dll", relativeTo: Root);

        await Assert.That(text).Contains(Path.Combine("src", "Lib", "Internal", "Extensions.cs") + " (12 mutants)");
        await Assert.That(text).Contains(Path.Combine("src", "Lib", "Internal", "Tracking.cs") + " (1 mutant)");
        await Assert.That(text).Contains("Lib.Tests.dll compiles its own copy");
        await Assert.That(text).Contains("may be tested after all");
    }

    [Test]
    public async Task The_trust_banner_carries_the_warning()
    {
        var scan = new FirstTouchScan(
            new BaselineOutcomeView(
                Passed: 1,
                new RecheckResult(MutantsCovered: 0, Passed: 1, Failed: 0),
                RecheckFile: null),
            pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);

        var notes = TrustNotes.For(audit: null, scan, linked: "Lib.Tests.dll compiles its own copy of …");

        await Assert.That(notes).Count().IsEqualTo(1);
        await Assert.That(notes[0]).Contains("compiles its own copy");
    }

    private static string Emit(string dir, DebugInformationFormat format, params (string Path, string Source)[] files)
    {
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
        var compilation = CSharpCompilation.Create("Suite",
            files.Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.Path, encoding: System.Text.Encoding.UTF8)), refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var dll = Path.Combine(dir, "Suite.dll");
        var pdb = Path.ChangeExtension(dll, ".pdb");
        using (var pe = File.Create(dll))
        using (var pdbStream = format == DebugInformationFormat.Embedded ? null : File.Create(pdb))
        {
            var result = compilation.Emit(pe, pdbStream,
                options: new EmitOptions(debugInformationFormat: format, pdbFilePath: pdb));
            if (!result.Success)
            {
                throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
            }
        }
        if (format == DebugInformationFormat.Embedded)
        {
            File.Delete(pdb);
        }
        return dll;
    }
}

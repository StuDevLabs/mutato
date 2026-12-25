using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A test project that downloads the native library in a build target and copies it into its output with a wildcard
/// item over the folder that target fills. MSBuild reads the wildcard before the target runs, so the first build of a
/// fresh clone copies nothing, and a baseline on that build goes red on <c>DllNotFoundException</c>s. A red baseline
/// that can't load a native library says which, whether the test output holds a copy, and where else one is.
/// </summary>
public class NativeLibraryHintTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-native-hint-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    string Touch(string relative, string content = "")
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // A real failure detail of that shape, cut short, apart from the clone root.
    string DuckDbFailure(string test = "ReadMapTwoRows") =>
        $"DuckDB.NET.Test.DuckDBDataReaderMapTests.{test} — Class fixture type 'DuckDB.NET.Test.DuckDBDatabaseFixture' "
        + "threw in its constructor ¶ ---- System.TypeInitializationException : The type initializer for "
        + "'DuckDB.NET.Data.DuckDBConnectionStringBuilder' threw an exception. ¶ -------- System.DllNotFoundException : "
        + "Unable to load shared library 'duckdb' or one of its dependencies. In order to help diagnose loading problems, "
        + "consider using a tool like strace. ¶ "
        + $"{TestOutput}/libduckdb.so: cannot open shared object file: No such file or directory ¶ ";

    string TestOutput => Path.Combine(dir, "DuckDB.NET.Test", "bin", "mutato-Debug", "net8.0");

    // The test project references Bindings, whose own build target downloads into its obj/runtimes/.
    string DuckDbLayout()
    {
        Touch("DuckDB.NET.Bindings/Bindings.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Touch("DuckDB.NET.Test/bin/mutato-Debug/net8.0/DuckDB.NET.Test.dll");
        return Touch("DuckDB.NET.Test/Test.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../DuckDB.NET.Bindings/Bindings.csproj" />
              </ItemGroup>
            </Project>
            """);
    }

    [Test]
    public async Task A_library_the_build_fetched_but_did_not_copy_names_where_it_is_and_says_to_rerun()
    {
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Bindings/obj/runtimes/linux-x64/libduckdb.so");

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains("'duckdb'");
        await Assert.That(hint).Contains(Path.Combine("DuckDB.NET.Test", "bin", "mutato-Debug", "net8.0"));
        await Assert.That(hint).Contains(Path.Combine("DuckDB.NET.Bindings", "obj", "runtimes", "linux-x64",
            "libduckdb.so"));
        await Assert.That(hint).Contains("fresh clone");
        await Assert.That(hint).Contains("rerun mutato");
    }

    [Test]
    public async Task The_copy_for_the_running_rid_is_named_before_the_others()
    {
        // The target fetches every platform's library: linux-arm64 sorts before linux-x64.
        var tests = DuckDbLayout();
        var rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        foreach (var other in new[] { "aaa-x64", "linux-arm64", "osx", "win-arm64", "zzz-x64" })
        {
            Touch($"DuckDB.NET.Bindings/obj/runtimes/{other}/native/libduckdb.so");
        }
        Touch($"DuckDB.NET.Bindings/obj/runtimes/{rid}/native/libduckdb.so");

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(Path.Combine("runtimes", rid, "native", "libduckdb.so"));
    }

    [Test]
    public async Task A_copy_in_a_build_output_is_named_without_the_first_build_explanation()
    {
        // A referenced project's bin/Release/ copy shows no fetch step racing a wildcard, and nothing says
        // another build deploys it.
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Bindings/bin/Release/net8.0/libduckdb.so");

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(Path.Combine("DuckDB.NET.Bindings", "bin", "Release", "net8.0",
            "libduckdb.so"));
        await Assert.That(hint).DoesNotContain("fresh clone");
        await Assert.That(hint).DoesNotContain("next build");
        await Assert.That(hint).Contains("dotnet test");
    }

    [Test]
    public async Task A_Bin_folder_is_a_build_output_where_paths_ignore_case()
    {
        // Windows and macOS: Bin/ and bin/ are one folder.
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Bindings/Bin/Release/net8.0/libduckdb.so");

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], TestOutput, dir, tests,
            StringComparer.OrdinalIgnoreCase);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(Path.Combine("DuckDB.NET.Bindings", "Bin", "Release", "net8.0",
            "libduckdb.so"));
        await Assert.That(hint).Contains("doesn't deploy it");
        await Assert.That(hint).DoesNotContain("fresh clone");
    }

    [Test]
    public async Task A_Bin_folder_is_not_a_build_output_where_paths_keep_case()
    {
        // Linux: Bin/ is a folder of its own, which a build step may have fetched into.
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Bindings/Bin/Release/net8.0/libduckdb.so");

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], TestOutput, dir, tests,
            StringComparer.Ordinal);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains("fresh clone");
        await Assert.That(hint).DoesNotContain("doesn't deploy it");
    }

    [Test]
    public async Task A_bin_folder_above_the_project_does_not_make_a_fetched_copy_a_build_output()
    {
        // A checkout at ~/bin/repo puts "bin" in every path; only a bin/ below the project counts.
        Touch("bin/repo/DuckDB.NET.Bindings/Bindings.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        var tests = Touch("bin/repo/DuckDB.NET.Test/Test.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../DuckDB.NET.Bindings/Bindings.csproj" />
              </ItemGroup>
            </Project>
            """);
        Touch("bin/repo/DuckDB.NET.Bindings/obj/runtimes/linux-x64/libduckdb.so");
        Touch("bin/repo/DuckDB.NET.Bindings/bin/Release/net8.0/libduckdb.so");
        var root = Path.Combine(dir, "bin", "repo");
        var output = Path.Combine(root, "DuckDB.NET.Test", "bin", "mutato-Debug", "net8.0");
        Directory.CreateDirectory(output);

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], output, root, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(Path.Combine("DuckDB.NET.Bindings", "obj", "runtimes", "linux-x64",
            "libduckdb.so"));
        await Assert.That(hint).Contains("fresh clone");
    }

    [Test]
    public async Task A_versioned_so_import_matches_its_copy()
    {
        // DllImport("libduckdb.so.1") is a valid name, and its copy is libduckdb.so.1.
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Test/bin/mutato-Debug/net8.0/libduckdb.so.1");
        var failure = DuckDbFailure().Replace("'duckdb'", "'libduckdb.so.1'");

        var hint = BaselineFailures.NativeLibraryHint([failure], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains("'duckdb'");
        await Assert.That(hint).Contains("though the test output has libduckdb.so.1");
    }

    [Test]
    public async Task No_copy_anywhere_still_names_the_library_and_the_empty_output()
    {
        var tests = DuckDbLayout();

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains("'duckdb'");
        await Assert.That(hint).Contains("no copy");
        await Assert.That(hint).Contains("dotnet test");
        await Assert.That(hint).DoesNotContain("obj");
    }

    [Test]
    public async Task A_copy_in_the_test_output_that_did_not_load_is_named_as_such()
    {
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Test/bin/mutato-Debug/net8.0/runtimes/linux-x64/native/libduckdb.so");
        Touch("DuckDB.NET.Bindings/obj/runtimes/linux-x64/libduckdb.so");

        var hint = BaselineFailures.NativeLibraryHint([DuckDbFailure()], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(Path.Combine("runtimes", "linux-x64", "native", "libduckdb.so"));
        await Assert.That(hint).Contains("bug report");
        await Assert.That(hint).DoesNotContain("fresh clone");
    }

    [Test]
    public async Task Each_library_is_named_once_however_many_tests_fail_on_it()
    {
        var tests = DuckDbLayout();

        var hint = BaselineFailures.NativeLibraryHint(
            [DuckDbFailure("one"), DuckDbFailure("two"), DuckDbFailure("three")], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!.Split("'duckdb'").Length - 1).IsEqualTo(1).Because(hint);
    }

    [Test]
    public async Task The_windows_message_is_read_too()
    {
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Bindings/obj/runtimes/win-x64/duckdb.dll");
        var failure = "OpenTests.OpenWithFile — System.DllNotFoundException : Unable to load DLL 'duckdb' or one of its "
            + "dependencies: The specified module could not be found. (0x8007007E)";

        var hint = BaselineFailures.NativeLibraryHint([failure], TestOutput, dir, tests);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(Path.Combine("DuckDB.NET.Bindings", "obj", "runtimes", "win-x64",
            "duckdb.dll"));
    }

    [Test]
    public async Task No_hint_when_no_failure_is_a_native_load()
    {
        var tests = DuckDbLayout();

        await Assert.That(BaselineFailures.NativeLibraryHint(
            ["Add_pins_sum — Expected 5 but found 6"], TestOutput, dir, tests)).IsNull();
    }

    [Test]
    public async Task The_report_says_it_under_shared_output_too()
    {
        // Unlike the bin/<config>/ redirect, a native library missing from the output is no matter of where mutato
        // builds: the hint holds under --shared-output.
        var tests = DuckDbLayout();
        Touch("DuckDB.NET.Bindings/obj/runtimes/linux-x64/libduckdb.so");
        var cov = Path.Combine(dir, "cov", "cov.tsv");
        Directory.CreateDirectory(Path.GetDirectoryName(cov)!);
        File.WriteAllText(cov, "");
        File.WriteAllLines(cov + ".fail", [DuckDbFailure("one"), DuckDbFailure("two")]);

        foreach (var isolated in new[] { true, false })
        {
            var lines = BaselineFailures.Explain(cov, failedCount: 2, named: 10, "Debug", dir, tests, isolated,
                TestOutput);

            await Assert.That(string.Join('\n', lines)).Contains("'duckdb'");
        }
    }

    [Test]
    public async Task A_worker_the_missing_library_took_down_gets_the_same_hint()
    {
        // SkiaSharp's finalizer throws on the library its initializer couldn't load, which ends the process.
        Touch("App.Tests/bin/mutato-Debug/net9.0/App.Tests.dll");
        var output = Path.Combine(dir, "App.Tests", "bin", "mutato-Debug", "net9.0");
        const string stderr = """
            Unhandled exception. System.TypeInitializationException: The type initializer for 'SkiaSharp.SKObject' threw an exception.
             ---> System.DllNotFoundException: Unable to load shared library 'libSkiaSharp' or one of its dependencies.
               at SkiaSharp.SKNativeObject.Finalize()
            """;

        var said = BaselineFailures.CrashMessage(stderr, output, dir, null);

        await Assert.That(said).StartsWith("coverage pass crashed");
        await Assert.That(said).Contains(stderr);
        await Assert.That(said).Contains("hint: the test process couldn't load the native library 'SkiaSharp', and the "
            + $"test output ({Path.Combine("App.Tests", "bin", "mutato-Debug", "net9.0")}) holds no copy of it.");
    }

    [Test]
    public async Task A_managed_assembly_or_another_platforms_library_is_no_copy_of_it()
    {
        // SkiaSharp brings its managed SkiaSharp.dll, and the native library of Windows and macOS only.
        const string failure = "T.Draws — System.DllNotFoundException : Unable to load shared library 'libSkiaSharp' or";
        var managed = Touch("App.Tests/bin/net9.0/SkiaSharp.dll");
        File.Copy(typeof(BaselineFailures).Assembly.Location, managed, overwrite: true);
        var output = Path.GetDirectoryName(managed)!;

        await Assert.That(BaselineFailures.NativeLibraryHint([failure], output, dir, null)!)
            .Contains("holds no copy of it.").And.DoesNotContain("another platform");

        Touch("App.Tests/bin/net9.0/runtimes/win-x64/native/libSkiaSharp.dll");

        await Assert.That(BaselineFailures.NativeLibraryHint([failure], output, dir, null)!)
            .Contains("holds no copy of it.").And.Contains("it has one for another platform ("
                + Path.Combine("runtimes", "win-x64", "native", "libSkiaSharp.dll") + ")");
    }

    [Test]
    public async Task A_dll_the_import_names_is_a_copy_unless_it_is_a_windows_one()
    {
        // Off Windows the runtime tries an import's name as written, so foo.dll may hold an ELF library.
        const string failure = "T.Calls — System.DllNotFoundException : Unable to load shared library 'foo.dll' or one";
        var library = Touch("App.Tests/bin/net9.0/foo.dll", "\u007fELF");
        var output = Path.GetDirectoryName(library)!;

        await Assert.That(BaselineFailures.NativeLibraryHint([failure], output, dir, null)!)
            .Contains("though the test output has foo.dll");
        await Assert.That(BaselineFailures.NativeLibraryHint([failure.Replace("foo.dll", "foo")], output, dir, null)!)
            .Contains("it has one for another platform (foo.dll)");

        File.WriteAllText(library, "MZ");

        await Assert.That(BaselineFailures.NativeLibraryHint([failure], output, dir, null)!)
            .Contains("it has one for another platform (foo.dll)");
    }

    [Test]
    public async Task A_crash_with_another_cause_gets_no_native_library_hint()
    {
        await Assert.That(BaselineFailures.CrashMessage("Stack overflow.", TestOutput, dir, null))
            .IsEqualTo("coverage pass crashed — the warm host died running the suite. Worker stderr:"
                + Environment.NewLine + "Stack overflow.");
        await Assert.That(BaselineFailures.CrashMessage(null, TestOutput, dir, null)).EndsWith("(no stderr captured)");
    }
}

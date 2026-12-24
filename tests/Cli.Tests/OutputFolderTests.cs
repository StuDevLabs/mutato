using System.Diagnostics;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The copies of the tests' output folder the run's test processes start in, and how the coverage pass tells a suite
/// that writes into its folder from one that doesn't.
/// </summary>
public class OutputFolderTests
{
    /// <summary>A build output to copy: <c>&lt;root&gt;/bin/mutato-Debug/net8.0/Tests.dll</c> and a subfolder.</summary>
    private static string Output()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "output-folder", Guid.NewGuid().ToString("N"), "bin",
            "mutato-Debug", "net8.0");
        Directory.CreateDirectory(Path.Combine(dir, "TestData"));
        File.WriteAllText(Path.Combine(dir, "Tests.dll"), "tests");
        File.WriteAllText(Path.Combine(dir, "TestData", "input.txt"), "input");
        return dir;
    }

    [Test]
    public async Task A_fresh_copy_sits_beside_the_folder_holds_what_it_holds_and_goes_when_disposed()
    {
        var dir = Output();
        File.CreateSymbolicLink(Path.Combine(dir, "link.txt"), "TestData/input.txt");
        using var folder = new OutputFolder(Path.Combine(dir, "Tests.dll"));

        var copy = folder.Fresh();
        await Assert.That(Path.GetDirectoryName(copy.Dir)).IsEqualTo(Path.GetDirectoryName(dir));
        await Assert.That(copy.Dir).IsNotEqualTo(dir);
        await Assert.That(copy.Tests).IsEqualTo(Path.Combine(copy.Dir, "Tests.dll"));
        await Assert.That(File.ReadAllText(Path.Combine(copy.Dir, "TestData", "input.txt"))).IsEqualTo("input");
        // A link stays a link, to the same target.
        await Assert.That(new FileInfo(Path.Combine(copy.Dir, "link.txt")).LinkTarget).IsEqualTo("TestData/input.txt");

        // What a process writes into its copy stays there.
        File.WriteAllText(Path.Combine(copy.Dir, "written.txt"), "x");
        await Assert.That(File.Exists(Path.Combine(dir, "written.txt"))).IsFalse();

        copy.Dispose();
        await Assert.That(Directory.Exists(copy.Dir)).IsFalse();
        await Assert.That(Directory.Exists(dir)).IsTrue();
    }

    [Test]
    public async Task Lanes_share_one_copy_until_the_suite_is_seen_writing_then_each_gets_its_own()
    {
        var dir = Output();
        using var folder = new OutputFolder(Path.Combine(dir, "Tests.dll"));

        var a = folder.For(lane: true);
        var b = folder.For(lane: true);
        var fresh = folder.For(lane: false);
        await Assert.That(b.Dir).IsEqualTo(a.Dir);
        await Assert.That(fresh.Dir).IsNotEqualTo(a.Dir);
        // The shared copy outlives a lane worker's handle.
        a.Dispose();
        await Assert.That(Directory.Exists(b.Dir)).IsTrue();

        folder.Writes = new OutputFolderWrites([('+', "out.txt")]);
        var c = folder.For(lane: true);
        var d = folder.For(lane: true);
        await Assert.That(c.Dir).IsNotEqualTo(d.Dir);
        await Assert.That(c.Dir).IsNotEqualTo(b.Dir);

        // The run's end removes every copy it made.
        folder.Dispose();
        await Assert.That(Directory.EnumerateDirectories(Path.GetDirectoryName(dir)!).ToList())
            .IsEquivalentTo([dir]);
    }

    [Test]
    public async Task A_run_removes_copies_a_run_that_has_ended_left_and_keeps_a_running_ones()
    {
        var dir = Output();
        var parent = Path.GetDirectoryName(dir)!;
        var ended = Path.Combine(parent, $"net8.0~mutato{EndedPid()}.1");
        var running = Path.Combine(parent, $"net8.0~mutato{Process.GetCurrentProcess().Id}.99");
        var unrelated = Path.Combine(parent, "net8.0~other");
        foreach (var d in new[] { ended, running, unrelated })
        {
            Directory.CreateDirectory(d);
        }

        using var _ = new OutputFolder(Path.Combine(dir, "Tests.dll"));

        await Assert.That(Directory.Exists(ended)).IsFalse();
        await Assert.That(Directory.Exists(running)).IsTrue();
        await Assert.That(Directory.Exists(unrelated)).IsTrue();
    }

    // A pid no process has: one that has just exited.
    private static int EndedPid()
    {
        using var p = Process.Start(new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true })!;
        p.WaitForExit();
        return p.Id;
    }

    [Test]
    public async Task A_folder_nothing_touched_reads_clean()
    {
        var dir = Output();
        var before = OutputFolderPrint.Take(dir);
        File.ReadAllText(Path.Combine(dir, "TestData", "input.txt"));

        await Assert.That(OutputFolderPrint.Diff(before, OutputFolderPrint.Take(dir))).IsNull();
    }

    [Test]
    public async Task Files_added_removed_and_rewritten_each_show()
    {
        var dir = Output();
        var before = OutputFolderPrint.Take(dir);
        File.WriteAllText(Path.Combine(dir, "TestData", "out.txt"), "new");
        File.Delete(Path.Combine(dir, "TestData", "input.txt"));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "Tests.dll"), DateTime.UtcNow.AddMinutes(1));

        var writes = OutputFolderPrint.Diff(before, OutputFolderPrint.Take(dir));

        await Assert.That(writes).IsNotNull();
        await Assert.That(writes!.Changes).Contains(('+', "TestData/out.txt"));
        await Assert.That(writes.Changes).Contains(('-', "TestData/input.txt"));
        await Assert.That(writes.Changes).Contains(('~', "Tests.dll"));
        await Assert.That(writes.Describe()).IsEqualTo(
            "1 added, 1 removed, 1 rewritten: TestData/input.txt, TestData/out.txt, Tests.dll");
    }

    [Test]
    public async Task A_file_made_and_deleted_again_shows_as_its_folder()
    {
        var dir = Output();
        // A directory's time has the file system's resolution, which can be coarse: step past it.
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddMinutes(-5));
        var before = OutputFolderPrint.Take(dir);
        File.WriteAllText(Path.Combine(dir, "scratch.tmp"), "x");
        File.Delete(Path.Combine(dir, "scratch.tmp"));

        var writes = OutputFolderPrint.Diff(before, OutputFolderPrint.Take(dir));

        await Assert.That(writes?.Changes).IsEquivalentTo([('d', "./")]);
        await Assert.That(writes!.Describe()).IsEqualTo("files made and removed again in the top folder");
    }

    [Test]
    public async Task What_the_test_platforms_write_themselves_is_left_out()
    {
        var dir = Output();
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddMinutes(-5));
        var before = OutputFolderPrint.Take(dir);
        // The NUnit VSTest adapter's seed file, and the MTP host's results folder.
        File.WriteAllText(Path.Combine(dir, "nunit_random_seed.tmp"), "1234");
        Directory.CreateDirectory(Path.Combine(dir, "TestResults", "run"));
        File.WriteAllText(Path.Combine(dir, "TestResults", "run", "log.txt"), "log");

        await Assert.That(OutputFolderPrint.Diff(before, OutputFolderPrint.Take(dir))).IsNull();

        // A file of the suite's own beside them still counts.
        File.WriteAllText(Path.Combine(dir, "mine.txt"), "x");
        await Assert.That(OutputFolderPrint.Diff(before, OutputFolderPrint.Take(dir))?.Changes)
            .IsEquivalentTo([('+', "mine.txt")]);
    }

    [Test]
    public async Task A_platform_file_deeper_down_doesnt_hide_a_file_the_suite_made_and_removed_at_the_top()
    {
        var dir = Output();
        Directory.CreateDirectory(Path.Combine(dir, "TestResults", "run"));
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddMinutes(-5));
        var before = OutputFolderPrint.Take(dir);
        // The platform logs under the results folder that was already there; the suite makes and removes a file.
        File.WriteAllText(Path.Combine(dir, "TestResults", "run", "log.txt"), "log");
        File.WriteAllText(Path.Combine(dir, "scratch.tmp"), "x");
        File.Delete(Path.Combine(dir, "scratch.tmp"));

        await Assert.That(OutputFolderPrint.Diff(before, OutputFolderPrint.Take(dir))?.Changes)
            .IsEquivalentTo([('d', "./")]);
    }

    [Test]
    public async Task CopyTree_hard_links_deps_binaries_and_copies_fixtures_and_windows_readonly()
    {
        var dir = Output();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", "linux-x64", "native"));
            Directory.CreateDirectory(Path.Combine(dir, "fr"));
            File.WriteAllText(Path.Combine(dir, "Tests.pdb"), "pdb");
            File.WriteAllText(Path.Combine(dir, "Tests.xml"), "<doc/>");
            File.WriteAllText(Path.Combine(dir, "Dep.dll"), "dep");
            File.WriteAllText(Path.Combine(dir, "Dep.pdb"), "deppdb");
            File.WriteAllText(Path.Combine(dir, "Dep.xml"), "<depdoc/>");
            File.WriteAllText(Path.Combine(dir, "runtimes", "linux-x64", "native", "libfoo.so"), "so");
            File.WriteAllText(Path.Combine(dir, "libroot.so"), "root-so");
            File.WriteAllText(Path.Combine(dir, "fr", "Dep.resources.dll"), "res");
            File.WriteAllText(Path.Combine(dir, "Tests.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "Tests.deps.json"), """
                {
                  "targets": {
                    ".NETCoreApp,Version=v10.0": {
                      "Tests/1.0.0": {
                        "runtime": { "Tests.dll": {} }
                      },
                      "Dep/1.0.0": {
                        "runtime": { "lib/net10.0/Dep.dll": {} },
                        "resources": { "lib/net10.0/fr/Dep.resources.dll": { "locale": "fr" } },
                        "native": { "runtimes/linux-x64/native/libroot.so": {} },
                        "runtimeTargets": {
                          "runtimes/linux-x64/native/libfoo.so": { "rid": "linux-x64", "assetType": "native" }
                        }
                      }
                    }
                  }
                }
                """);
            // Writable fixtures — including binaries in subdirectories and undeclared top-level binaries.
            File.WriteAllText(Path.Combine(dir, "TestData", "Sample.dll"), "fixture-dll");
            File.WriteAllText(Path.Combine(dir, "TestData", "Sample.xml"), "<fixture-doc/>");
            File.WriteAllText(Path.Combine(dir, "Undeclared.dll"), "undeclared");
            File.WriteAllText(Path.Combine(dir, "appsettings.json"), "{\"k\":1}");
            File.WriteAllText(Path.Combine(dir, "fixture.xml"), "<fixture/>");

            using var folder = new OutputFolder(Path.Combine(dir, "Tests.dll"));
            var copy = folder.Fresh();

            // Writable fixtures (including .dll/.xml under TestData and undeclared top-level .dll) stay isolated.
            File.WriteAllText(Path.Combine(copy.Dir, "TestData", "Sample.dll"), "mutated-dll");
            File.WriteAllText(Path.Combine(copy.Dir, "TestData", "Sample.xml"), "<mutated/>");
            File.WriteAllText(Path.Combine(copy.Dir, "Undeclared.dll"), "mutated-undeclared");
            File.WriteAllText(Path.Combine(copy.Dir, "appsettings.json"), "{\"k\":2}");
            File.WriteAllText(Path.Combine(copy.Dir, "fixture.xml"), "<changed/>");
            File.WriteAllText(Path.Combine(copy.Dir, "TestData", "input.txt"), "changed");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "TestData", "Sample.dll"))).IsEqualTo("fixture-dll");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "TestData", "Sample.xml"))).IsEqualTo(
                "<fixture-doc/>");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "Undeclared.dll"))).IsEqualTo("undeclared");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "appsettings.json"))).IsEqualTo("{\"k\":1}");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "fixture.xml"))).IsEqualTo("<fixture/>");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "TestData", "input.txt"))).IsEqualTo("input");

            // Linkable classification and Windows read-only attribute guard.
            var linkable = OutputFolder.LinkableFiles(dir, "Tests.dll");
            await Assert.That(linkable).IsNotNull();
            await Assert.That(OutputFolder.CanHardLink(FileAttributes.Normal, "Tests.dll", linkable, isWindows: true))
                .IsTrue();
            await Assert.That(OutputFolder.CanHardLink(FileAttributes.ReadOnly, "Tests.dll", linkable, isWindows: true))
                .IsFalse();
            await Assert.That(
                    OutputFolder.CanHardLink(FileAttributes.ReadOnly, "Tests.dll", linkable, isWindows: false))
                .IsTrue();
            await Assert.That(OutputFolder.CanHardLink(FileAttributes.Normal, "TestData/Sample.dll", linkable,
                isWindows: false)).IsFalse();
            await Assert.That(OutputFolder.CanHardLink(FileAttributes.Normal, "Undeclared.dll", linkable,
                isWindows: false)).IsFalse();

            // On Unix, declared binaries share an inode (hard-linked) while fixtures and data files do not.
            if (!OperatingSystem.IsWindows())
            {
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "Tests.dll")))
                    .IsEqualTo(InodeOf(Path.Combine(dir, "Tests.dll")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "Dep.dll")))
                    .IsEqualTo(InodeOf(Path.Combine(dir, "Dep.dll")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "Dep.xml")))
                    .IsEqualTo(InodeOf(Path.Combine(dir, "Dep.xml")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "fr", "Dep.resources.dll")))
                    .IsEqualTo(InodeOf(Path.Combine(dir, "fr", "Dep.resources.dll")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "runtimes", "linux-x64", "native", "libfoo.so")))
                    .IsEqualTo(InodeOf(Path.Combine(dir, "runtimes", "linux-x64", "native", "libfoo.so")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "libroot.so")))
                    .IsEqualTo(InodeOf(Path.Combine(dir, "libroot.so")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "Tests.deps.json")))
                    .IsEqualTo(InodeOf(Path.Combine(dir, "Tests.deps.json")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "TestData", "Sample.dll")))
                    .IsNotEqualTo(InodeOf(Path.Combine(dir, "TestData", "Sample.dll")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "Undeclared.dll")))
                    .IsNotEqualTo(InodeOf(Path.Combine(dir, "Undeclared.dll")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "fixture.xml")))
                    .IsNotEqualTo(InodeOf(Path.Combine(dir, "fixture.xml")));
                await Assert.That(InodeOf(Path.Combine(copy.Dir, "appsettings.json")))
                    .IsNotEqualTo(InodeOf(Path.Combine(dir, "appsettings.json")));
            }

            // Removing the copy unlinks hard links without removing the build output's files.
            copy.Dispose();
            await Assert.That(Directory.Exists(copy.Dir)).IsFalse();
            await Assert.That(File.ReadAllText(Path.Combine(dir, "Tests.dll"))).IsEqualTo("tests");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "Tests.pdb"))).IsEqualTo("pdb");

            // Missing, unreadable, or non-object .deps.json falls back cleanly to copying everything.
            File.Delete(Path.Combine(dir, "Tests.deps.json"));
            await Assert.That(OutputFolder.LinkableFiles(dir, "Tests.dll")).IsNull();
            File.WriteAllText(Path.Combine(dir, "Tests.deps.json"), "{not-json");
            await Assert.That(OutputFolder.LinkableFiles(dir, "Tests.dll")).IsNull();
            File.WriteAllText(Path.Combine(dir, "Tests.deps.json"), "[]");
            await Assert.That(OutputFolder.LinkableFiles(dir, "Tests.dll")).IsNull();
            File.WriteAllText(Path.Combine(dir, "Tests.deps.json"), "null");
            await Assert.That(OutputFolder.LinkableFiles(dir, "Tests.dll")).IsNull();
        }
        finally
        {
            OutputFolder.DeleteTree(Path.GetFullPath(Path.Combine(dir, "..", "..", "..")));
        }
    }

    private static string InodeOf(string path)
    {
        var psi = new ProcessStartInfo("stat") { RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add(OperatingSystem.IsMacOS() ? "-f" : "-c");
        psi.ArgumentList.Add("%i");
        psi.ArgumentList.Add(path);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return output;
    }

    [Test]
    public async Task A_copy_holding_a_read_only_file_is_still_removed()
    {
        var dir = Output();
        var file = Path.Combine(dir, "TestData", "input.txt");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(dir, "TestData"), FileAttributes.Directory | FileAttributes.ReadOnly);

        await Assert.That(OutputFolder.DeleteTree(dir)).IsTrue();
        await Assert.That(Directory.Exists(dir)).IsFalse();
    }

    [Test]
    public async Task A_key_that_ends_like_an_ordinal_gets_a_uid_of_its_own()
    {
        var uids = new Mutato.HostContract.StableUids();
        // A display name can end in what a second case's suffix would look like.
        List<string> found = [uids.Next("K"), uids.Next("K"), uids.Next("K\n#2"), uids.Next("2\nK")];

        await Assert.That(found.Distinct().Count()).IsEqualTo(4);
        await Assert.That(found[0]).IsEqualTo(Mutato.HostContract.StableUids.Of("K"));
    }

    [Test]
    public async Task A_vstest_uid_names_the_same_case_from_any_copy_of_the_folder()
    {
        var executor = new Uri("executor://xunit/VsTestRunner2/netcoreapp");
        // An adapter that sets its own ids, from ids that hash the assembly's path (xUnit's), and can name two cases
        // alike.
        static Guid IdOf(string s) =>
            new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(s)));

        List<TestCase> Found(string source) =>
        [
            new("Ns.C.Adds", executor, source) { DisplayName = "Adds(a: 1, b: 2)", Id = IdOf(source + "#0") },
            new("Ns.C.Twice", executor, source) { DisplayName = "Twice", Id = IdOf(source + "#1") },
            new("Ns.C.Twice", executor, source) { DisplayName = "Twice", Id = IdOf(source + "#2") },
        ];

        var here = Found("/repo/bin/mutato-Debug/net8.0/Tests.dll");
        var there = Found("/repo/bin/mutato-Debug/net8.0~mutato42.3/Tests.dll");

        var uidsHere = Mutato.VsTestDriver.VsTestDriver.UidsOf(here);
        var uidsThere = Mutato.VsTestDriver.VsTestDriver.UidsOf(there);

        await Assert.That(here.Select(c => uidsHere[c.Id]).ToList())
            .IsEquivalentTo(
                there.Select(c => uidsThere[c.Id]).ToList(),
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Two cases with the same name apart by their order.
        await Assert.That(uidsHere.Values.Distinct().Count()).IsEqualTo(3);
    }
}

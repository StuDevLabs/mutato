using Mutato;

namespace Cli.Tests;

/// <summary>
/// Source files that came out of a NuGet package: csc-mutato compiles them but leaves them unmutated. A
/// source-only package's contentFiles reach the compile as plain paths into the package folder, so a file is known
/// by the marker NuGet leaves in each extracted package.
/// </summary>
public class PackageSourcesTests
{
    readonly string root = Directory.CreateTempSubdirectory("mutato-package-sources-test").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(root, recursive: true);

    string File(string relative, string text = "")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    /// <summary>A package as the global packages folder extracts it: lowercased id and version folders, the
    /// nuspec with the id as the author spelled it, and the <c>.nupkg.metadata</c> marker.</summary>
    void GlobalFolderPackage(string folder, string id, string version)
    {
        var dir = Path.Combine(folder, id.ToLowerInvariant(), version);
        File(
            Path.Combine(dir, ".nupkg.metadata"),
            """{"version":2,"contentHash":"x","source":"https://api.nuget.org/v3/index.json"}""");
        File(Path.Combine(dir, id.ToLowerInvariant() + ".nuspec"),
            $"""<?xml version="1.0"?><package><metadata><id>{id}</id><version>{version}</version></metadata></package>""");
    }

    [Test]
    public async Task Content_files_of_a_package_are_found_with_its_id()
    {
        var packages = Path.Combine(root, "home", ".nuget", "packages");
        GlobalFolderPackage(packages, "ExpressionShortcuts", "1.0.4.39");
        var vendored = File(
            "home/.nuget/packages/expressionshortcuts/1.0.4.39/contentFiles/cs/netstandard2.0/ExpressionShortcuts/ExpressionUtils.cs");
        var own = File("repo/src/Handlebars/Compiler.cs");

        var found = PackageSources.Find([own, vendored]);

        await Assert.That(found).IsEquivalentTo([new PackageSource(vendored, "ExpressionShortcuts")]);
    }

    [Test]
    public async Task A_fallback_folder_package_is_marked_by_its_sha512()
    {
        // Older and fallback-folder layouts carry no .nupkg.metadata, only <id>.<version>.nupkg.sha512; with a nuspec
        // that names no id, the id is the folder above the version.
        File("fallback/vendored.helpers/2.0.0/vendored.helpers.2.0.0.nupkg.sha512", "abc");
        File("fallback/vendored.helpers/2.0.0/vendored.helpers.nuspec", "<package><metadata /></package>");
        var vendored = File("fallback/vendored.helpers/2.0.0/contentFiles/cs/any/Helpers.cs");

        await Assert.That(PackageSources.Find([vendored]))
            .IsEquivalentTo([new PackageSource(vendored, "vendored.helpers")]);
    }

    [Test]
    public async Task Linked_files_from_inside_or_outside_the_repo_stay()
    {
        // A file linked in from a sibling folder or another checkout is still the user's code: no package marker sits
        // above it, whatever its path looks like.
        var sibling = File("repo/shared/Linked.cs");
        var outside = File("elsewhere/packages/contentFiles/cs/any/NotAPackage.cs");

        await Assert.That(PackageSources.Find([sibling, outside])).IsEmpty();
    }

    [Test]
    public async Task A_stray_marker_above_the_repo_takes_nothing_out()
    {
        // Only a version folder holding a nuspec beside the marker is a package: a marker left in some ancestor of the
        // checkout must not drop the repo's own sources.
        File("work/.nupkg.metadata", "{}");
        File("work/stray.nupkg.sha512", "abc");
        File("work/1.0.0/.nupkg.metadata", "{}");
        var own = File("work/repo/src/Calc.cs");
        var noNuspec = File("work/1.0.0/repo/src/Calc.cs");

        await Assert.That(PackageSources.Find([own, noNuspec])).IsEmpty();
    }

    [Test]
    public async Task Only_id_characters_reach_the_output()
    {
        // The id is printed: a nuspec or sidecar carrying a terminal escape must not get it into the run's output.
        File("pkgs/evil.pkg/1.0.0/.nupkg.metadata", "{}");
        File(
            "pkgs/evil.pkg/1.0.0/evil.pkg.nuspec",
            "<package><metadata><id>Evil\u001b[2JPkg</id></metadata></package>");
        var vendored = File("pkgs/evil.pkg/1.0.0/contentFiles/cs/any/A.cs");

        await Assert.That(PackageSources.Find([vendored])).IsEquivalentTo([new PackageSource(vendored, "evil.pkg")]);
        await Assert.That(PackageSources.Summary([new PackageSource(vendored, "Evil\u001b[2J\nPkg")])).IsEqualTo(
            "skipped 1 file from NuGet packages (Evil2JPkg): compiled, not mutated");
    }

    [Test]
    public async Task The_sidecar_round_trips_and_names_each_package_once()
    {
        var catalog = Path.Combine(root, "target.mutants.json");
        PackageSources.Write(catalog,
        [
            new PackageSource("/p/expressionshortcuts/1.0.4.39/contentFiles/cs/any/A.cs", "ExpressionShortcuts"),
            new PackageSource("/p/expressionshortcuts/1.0.4.39/contentFiles/cs/any/B.cs", "ExpressionShortcuts"),
            new PackageSource("/p/other/1.0.0/contentFiles/cs/any/C.cs", "Another.Package"),
        ]);

        var back = PackageSources.Read(catalog);

        await Assert.That(back).Count().IsEqualTo(3);
        await Assert.That(PackageSources.Summary(back)).IsEqualTo(
            "skipped 3 files from NuGet packages (Another.Package, ExpressionShortcuts): compiled, not mutated");
    }

    [Test]
    public async Task A_compile_that_skipped_nothing_clears_the_last_record()
    {
        var catalog = Path.Combine(root, "target.mutants.json");
        PackageSources.Write(catalog, [new PackageSource("/p/x/1.0.0/A.cs", "X")]);

        PackageSources.Write(catalog, []);

        await Assert.That(System.IO.File.Exists(PackageSources.PathFor(catalog))).IsFalse();
        await Assert.That(PackageSources.Summary(PackageSources.Read(catalog))).IsNull();
    }
}

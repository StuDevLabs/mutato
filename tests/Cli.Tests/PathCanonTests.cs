using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// PathCanon.Full — the symlink canonicalization. Scratch dirs live under the system
/// temp root, which on macOS is itself symlinked (/tmp → /private/tmp), so every test here
/// exercises resolution even before the explicit-symlink cases. Symlink creation needs
/// privilege on Windows, so those cases are Unix-only; the non-symlink invariants run
/// everywhere.
/// </summary>
public class PathCanonTests
{
    /// <summary>A scratch dir, returned CANONICALIZED: the temp root itself is symlinked
    /// on macOS, and a symlink created with an unresolved target string stores it verbatim
    /// — anchoring fixtures at the resolved root keeps each test about its own link.</summary>
    static string Scratch(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cli-tests", "path-canon", name);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        Directory.CreateDirectory(dir);
        return PathCanon.Full(dir);
    }

    [Test]
    public async Task Already_real_paths_come_back_unchanged()
    {
        // BaseDirectory sits under the repo, not temp — no symlinked components.
        var real = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        await Assert.That(PathCanon.Full(real)).IsEqualTo(real);
    }

    [Test]
    public async Task Relative_paths_are_rooted()
    {
        var full = PathCanon.Full(".");
        await Assert.That(Path.IsPathRooted(full)).IsTrue();
    }

    [Test]
    public async Task Nonexistent_paths_do_not_throw()
    {
        var ghost = Path.Combine(Scratch("ghost"), "no", "such", "dir", "X.csproj");
        await Assert.That(PathCanon.Full(ghost)).IsEqualTo(ghost);
    }

    [Test]
    public async Task A_symlinked_directory_component_resolves_to_the_real_path()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // CreateSymbolicLink needs developer mode/admin on Windows; CI is macOS
        }

        var root = Scratch("dir-link");
        var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
        var link = Path.Combine(root, "link");
        Directory.CreateSymbolicLink(link, real);
        File.WriteAllText(Path.Combine(real, "A.csproj"), "<Project/>");

        var canon = PathCanon.Full(Path.Combine(link, "A.csproj"));

        await Assert.That(canon).IsEqualTo(Path.Combine(real, "A.csproj"));
    }

    [Test]
    public async Task A_link_whose_target_is_under_another_link_resolves_to_the_real_path()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Scratch("link-under-link");
        var real = Directory.CreateDirectory(Path.Combine(root, "real", "work")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(root, "alias"), Path.Combine(root, "real"));
        var link = Path.Combine(root, "link");
        Directory.CreateSymbolicLink(link, Path.Combine(root, "alias", "work"));

        await Assert.That(PathCanon.Full(link)).IsEqualTo(real);
    }

    [Test]
    public async Task Links_that_lead_back_to_themselves_without_their_dots_end_the_resolving()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // The file system follows a -> b/../c through b into d/sub, then up and into d/c. Without the "..", a's
        // target reads as c, a link back to a.
        var root = Scratch("link-cycle");
        Directory.CreateDirectory(Path.Combine(root, "d", "sub"));
        Directory.CreateDirectory(Path.Combine(root, "d", "c"));
        Directory.CreateSymbolicLink(Path.Combine(root, "b"), Path.Combine("d", "sub"));
        Directory.CreateSymbolicLink(Path.Combine(root, "c"), "a");
        Directory.CreateSymbolicLink(Path.Combine(root, "a"), Path.Combine("b", "..", "c"));

        await Assert.That(PathCanon.Full(Path.Combine(root, "a"))).StartsWith(root);
    }

    [Test]
    public async Task A_symlinked_file_resolves_to_its_target()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Scratch("file-link");
        var real = Path.Combine(root, "Real.csproj");
        File.WriteAllText(real, "<Project/>");
        var link = Path.Combine(root, "Link.csproj");
        File.CreateSymbolicLink(link, real);

        await Assert.That(PathCanon.Full(link)).IsEqualTo(real);
    }

    [Test]
    public async Task The_macos_temp_root_symlink_resolves()
    {
        // The macOS shape: /tmp and $TMPDIR are symlinks into /private on macOS.
        // Elsewhere temp is usually real, in which case this degenerates to "unchanged".
        var raw = Path.Combine(Path.GetTempPath(), "cli-tests", "path-canon", "tmp-root");
        Directory.CreateDirectory(raw);
        var canon = PathCanon.Full(raw);
        await Assert.That(Directory.Exists(canon)).IsTrue();
        await Assert.That(PathCanon.Full(canon)).IsEqualTo(canon); // idempotent: fully resolved
        if (OperatingSystem.IsMacOS())
        {
            await Assert.That(canon.StartsWith("/private/")).IsTrue();
        }
    }
}

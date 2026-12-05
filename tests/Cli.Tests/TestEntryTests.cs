using Mutato.HostContract;

namespace Cli.Tests;

/// <summary>A driver finds the suite's own assembly as the process's entry assembly. The .NET host resolves symlinks
/// in the app path (macOS's /tmp and /var are links), so the entry's Location can name the test file by another path:
/// that is still the suite's own copy, never one to load a second time beside it.</summary>
public class TestEntryTests
{
    [Test]
    public async Task The_entry_assembly_reached_through_a_symlinked_folder_is_not_loaded_again()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // a directory symlink needs a privilege Windows runners don't grant
        }
        var entry = System.Reflection.Assembly.GetEntryAssembly()!;
        var link = Path.Combine(Path.GetTempPath(), "cli-tests", "entry-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(entry.Location)!);
        try
        {
            var viaLink = Path.Combine(link, Path.GetFileName(entry.Location));
            var loads = 0;

            var found = TestEntry.Load(viaLink, _ =>
            {
                loads++;
                return entry;
            });

            await Assert.That(found).IsSameReferenceAs(entry);
            await Assert.That(loads).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Test]
    public async Task Another_assembly_is_loaded_and_left_unrepointed_when_asked()
    {
        var other = typeof(TestEntry).Assembly;
        var loads = 0;

        var found = TestEntry.Load(other.Location, _ =>
        {
            loads++;
            return other;
        }, repoint: false);

        await Assert.That(found).IsSameReferenceAs(other);
        await Assert.That(loads).IsEqualTo(1);
    }
}

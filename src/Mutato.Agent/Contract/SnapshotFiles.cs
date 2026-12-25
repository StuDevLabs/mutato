using System.Text.RegularExpressions;
using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// Approval libraries (Verify, Shouldly's <c>ShouldMatchApproved</c>, ApprovalTests) write a
/// <c>.received.</c> file at a path fixed by the test's name, in the source tree that every lane and
/// cold run shares. Two processes running one test can therefore fail it for each other: one deletes
/// the file the other is about to read, or the other reads a different mutant's content. That false
/// kill looks like any other, and nothing in a process can give it a private path without changing
/// what the suite observes (a suite's tests can assert the name).
///
/// <para>So a kill whose failure names such a file is only provisional. The orchestrator decides it
/// again after the sweep, when nothing else can reach that file. A real kill fails again and a
/// collision passes. This costs time only on suites that use these libraries, and it needs no
/// knowledge of any of them beyond the file name they share.</para>
///
/// <para>A collision can pass a test too: the run reads back what another process wrote over its
/// file, and when that is the approved text the test passes under a mutant it should have failed.
/// So a survivor covered by a test that failed on such a file is provisional as well, and runs that
/// test again alone after the kills are settled.</para>
///
/// <para>Verify 33.9+ writes no such file: mutato runs it assert-only (TestHostEnv), and its failures name the
/// <c>.verified.</c> file instead, so its kills are final and nothing here runs for them.</para>
/// </summary>
internal static partial class SnapshotFiles
{
    private const string Marker = ".received.";
    private const string VerifiedMarker = ".verified.";

    /// <summary>The same switch that turns off <see cref="SuiteQuirks"/>, for the same A/B use.</summary>
    public static bool RecheckEnabled => QuirkSwitches.Enabled;

    /// <summary>Size and write timestamp of every <c>.verified.</c> file under <paramref name="root"/>, to detect
    /// whether a test modified approved snapshots during the sweep (for example via AutoVerify).</summary>
    public static Dictionary<string, (long Length, long WriteTicks)> VerifiedStamps(string? root)
    {
        var stamps = new Dictionary<string, (long Length, long WriteTicks)>(StringComparer.Ordinal);
        if (root is null || !Directory.Exists(root))
        {
            return stamps;
        }

        foreach (var file in Find(root, VerifiedMarker))
        {
            try
            {
                var info = new FileInfo(file);
                stamps[file] = (info.Length, info.LastWriteTimeUtc.Ticks);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        return stamps;
    }

    /// <summary>True when any <c>.verified.</c> file under <paramref name="root"/> was added, removed, or rewritten
    /// since <paramref name="before"/>.</summary>
    public static bool VerifiedChanged(string? root, IReadOnlyDictionary<string, (long Length, long WriteTicks)> before)
    {
        var after = VerifiedStamps(root);
        if (after.Count != before.Count)
        {
            return true;
        }

        foreach (var (file, stamp) in after)
        {
            if (!before.TryGetValue(file, out var prior) || prior != stamp)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The snapshot file a failure message names, without its directory, or null. Read from
    /// the whole message, before the protocol's cap: Shouldly's names the file past that cap. Two runs
    /// can only collide on the same name, so a recheck can run different names side by side.</summary>
    public static string? NameIn(string? failure)
    {
        // A cleanup failure is charged to a test that may have nothing to do with it, so running that
        // test alone can't repeat it, and passing would overturn a real kill. It stands as it is.
        if (failure is null || failure.StartsWith(HostFailures.CleanupPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var match = FileName().Match(failure);
        return match.Success ? match.Value : null;
    }

    [GeneratedRegex(@"[^\s""'`/\\]*\.received\.[^\s""'`,;:)]*", RegexOptions.IgnoreCase)]
    private static partial Regex FileName();

    /// <summary>The snapshot files under <paramref name="root"/> now, to tell a run's leftovers from
    /// files that were already there.</summary>
    public static HashSet<string> Present(string? root) => root is null || !Directory.Exists(root)
        ? []
        : Find(root).ToHashSet();

    /// <summary>Deletes the snapshot files that appeared since <paramref name="before"/>: every kill
    /// leaves one beside the user's sources. Returns how many went.</summary>
    public static int RemoveLeftovers(string? root, HashSet<string> before)
    {
        if (root is null || !Directory.Exists(root))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in Find(root).Where(f => !before.Contains(f)))
        {
            try
            {
                File.Delete(file);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Tidying up never fails a run that has already scored.
            }
        }
        return removed;
    }

    /// <summary>True when <paramref name="testDir"/> contains another approval library whose <c>.received.</c>
    /// workflow is not known to compare strictly in memory, so a lazy mid-sweep load in a worker cannot bypass
    /// survivor re-reads.</summary>
    public static bool HasOtherApprovalAssembly(string? testDir)
    {
        if (string.IsNullOrEmpty(testDir) || !Directory.Exists(testDir))
        {
            return false;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(testDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Equals("Shouldly", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("ApprovalTests", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Snapshooter", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        return false;
    }

    private static IEnumerable<string> Find(string root, string marker = Marker) =>
        Directory
            .EnumerateFiles(root, "*" + marker + "*",
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => !IsBuildOutput(Path.GetRelativePath(root, f)));

    private static bool IsBuildOutput(string relative) =>
        relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) is var parts
        && parts[..^1].Any(p => p is "bin" or "obj");
}

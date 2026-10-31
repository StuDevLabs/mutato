using System.Collections.Concurrent;
using System.Diagnostics;

namespace FscRewriter.Tests;

/// <summary>
/// Scratch directories for snippet compilations, deleted when the test that made them ends.
/// Every snippet writes a pristine and a mutated assembly (megabytes each), and /tmp is often
/// a RAM-backed tmpfs: before this, each run leaked one directory per snippet (811 of them,
/// 3.6 GB, were found on one box). Set <c>MUTATO_KEEP_TEMP=1</c> to keep them for a
/// post-mortem; the path is in each failing assertion's message.
///
/// The root is per process, as Engine.Tests' scratch root is (#438), so two runs on one
/// machine never delete each other's files. A run that is killed before its hooks fire
/// leaves its root behind; the next run removes every root whose process is gone.
/// </summary>
internal static class TempDirs
{
    private static readonly string Parent = Path.Combine(Path.GetTempPath(), "fsrw-tests");

    private static readonly string Root = Path.Combine(Parent, Environment.ProcessId.ToString());

    private static readonly bool Keep = Environment.GetEnvironmentVariable("MUTATO_KEEP_TEMP") == "1";

    // Keyed by the test that created the directory; a directory made outside any test (a
    // static initialiser, a data source) waits for the end of the session.
    private static readonly ConcurrentDictionary<object, ConcurrentBag<string>> ByTest = new();

    private static readonly object Session = new();

    /// <summary>A new, empty directory whose name starts with <paramref name="prefix"/>.</summary>
    public static string Create(string prefix)
    {
        var dir = Path.Combine(Root, prefix + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        ByTest.GetOrAdd((object?)TestContext.Current ?? Session, _ => new()).Add(dir);
        return dir;
    }

    [AfterEvery(Test)]
    public static void DeleteTestDirs(TestContext context)
    {
        if (ByTest.TryRemove(context, out var dirs))
        {
            DeleteAll(dirs);
        }
    }

    [Before(TestSession)]
    public static void SweepDeadRuns()
    {
        if (!Directory.Exists(Parent))
        {
            return;
        }

        foreach (var root in Directory.EnumerateDirectories(Parent))
        {
            if (int.TryParse(Path.GetFileName(root), out var pid) && pid != Environment.ProcessId && !IsAlive(pid))
            {
                Delete(root);
            }
        }
    }

    [After(TestSession)]
    public static void DeleteRoot()
    {
        foreach (var key in ByTest.Keys)
        {
            if (ByTest.TryRemove(key, out var dirs))
            {
                DeleteAll(dirs);
            }
        }

        if (!Keep)
        {
            Delete(Root);
        }
    }

    private static void DeleteAll(IEnumerable<string> dirs)
    {
        if (Keep)
        {
            return;
        }

        foreach (var dir in dirs)
        {
            Delete(dir);
        }
    }

    private static void Delete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
        // A Windows host can still hold a loaded snippet assembly open; the next run's sweep
        // removes it once this process has exited.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

using System.Diagnostics;

namespace Mutato.Cli.Infra;

/// <summary>
/// What sets one live test process apart from the others: a number no other live one has, which a suite reads from
/// <c>MUTATO_WORKER_ID</c> to keep its ports or database names apart, and a temp directory of its own, so a test that
/// writes to a fixed name under the temp directory can't meet another process's. Taken when a process starts, and
/// disposed when it has exited: the number is then free for the next one, and the directory is deleted.
/// </summary>
internal sealed class TestSlot : IDisposable
{
    private static readonly SortedSet<int> Taken = [];

    // Where .NET puts a named pipe on Unix, a socket whose whole path the system caps: 108 bytes on Linux and 104 on
    // macOS, its end included. A directory too long for a pipe named by a GUID would fail tests that pass elsewhere.
    private const string Pipe = "/CoreFxPipe_00000000-0000-0000-0000-000000000000";
    private static readonly int LongestDir = (OperatingSystem.IsLinux() ? 107 : 103) - Pipe.Length;

    private readonly string? temp;
    private int released;

    private TestSlot(int number, string? temp)
    {
        Number = number;
        this.temp = temp;
    }

    /// <summary>From 1. No two live test processes of a run have the same.</summary>
    public int Number
    {
        get;
    }

    /// <summary>The process's own temp directory, or null where none could be made and it shares the system's.</summary>
    public string? Temp => temp;

    public static TestSlot Take()
    {
        int number;
        lock (Taken)
        {
            number = LowestFree(Taken);
            Taken.Add(number);
        }
        return new TestSlot(number, EnvKnobs.SharedTemp.Value == "1" ? null : RunTemp.NewTestDirectory(FitsAPipe));
    }

    /// <summary>The lowest number from 1 not in <paramref name="taken"/>, so the numbers stay as small as the most
    /// processes alive at once.</summary>
    internal static int LowestFree(SortedSet<int> taken)
    {
        var number = 1;
        foreach (var n in taken)
        {
            if (n != number)
            {
                break;
            }
            number++;
        }
        return number;
    }

    /// <summary>Whether a process whose temp directory is <paramref name="dir"/> can still open the named pipes a test
    /// is likely to.</summary>
    internal static bool FitsAPipe(string dir) =>
        OperatingSystem.IsWindows() || System.Text.Encoding.UTF8.GetByteCount(dir) <= LongestDir;

    /// <summary>Sets the slot's variables on a process about to start.</summary>
    public void ApplyTo(ProcessStartInfo psi)
    {
        psi.Environment[EnvKnobs.WorkerId.Name] =
            Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (temp is null)
        {
            return;
        }

        // .NET reads TMPDIR on Unix and TMP or TEMP on Windows; other tools a test starts read any of them.
        foreach (var name in (string[])["TMPDIR", "TMP", "TEMP"])
        {
            psi.Environment[name] = temp;
        }
    }

    /// <summary>Never frees the slot: its process was killed and hasn't exited, so it may still use both the number's
    /// ports and the directory, which is deleted with the run's others.</summary>
    public void Keep() => Interlocked.Exchange(ref released, 1);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
        {
            return;
        }

        if (temp is not null)
        {
            RunTemp.TryDelete(temp);
        }
        lock (Taken)
        {
            Taken.Remove(Number);
        }
    }
}

using System.Runtime.InteropServices;

namespace Mutato.Cli.Infra;

/// <summary>The POSIX calls .NET has no API for: a new session, a signal to a process group, a process's group, and a
/// signal's disposition.</summary>
internal static partial class Posix
{
    public const int SIGINT = 2;
    public const int SIGKILL = 9;
    public const int SIGTERM = 15;

    [DllImport("libc", SetLastError = true)]
    public static extern int setsid();

    [DllImport("libc", SetLastError = true)]
    public static extern int kill(int pid, int sig);

    [DllImport("libc", SetLastError = true)]
    public static extern int getpgid(int pid);

    private static readonly IntPtr SigDfl = 0;
    private static readonly IntPtr SigIgn = 1; // the same on Linux and macOS

    [DllImport("libc", SetLastError = true)]
    private static extern int sigaction(int sig, IntPtr act, byte[] oldact);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr signal(int sig, IntPtr handler);

    /// <summary>
    /// Makes SIGINT reach Console.CancelKeyPress when this process started with it ignored, as a shell without job
    /// control starts <c>mutato … &amp;</c>. .NET keeps an inherited ignore, so <c>kill -INT</c> would be dropped and
    /// the run would go on to its end and exit 0. The default disposition is set back, before .NET reads it: it must
    /// run before anything in the process registers for a console signal, or the next SIGINT kills the process.
    /// </summary>
    public static void HearInterrupts()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        // struct sigaction starts with its handler on Linux and macOS; the buffer is larger than either's struct.
        var old = new byte[256];
        if (sigaction(SIGINT, IntPtr.Zero, old) == 0 && MemoryMarshal.Read<IntPtr>(old) == SigIgn)
        {
            _ = signal(SIGINT, SigDfl);
        }
    }

    public const int EEXIST = 17; // the same on Linux and macOS

    /// <summary>Creates a directory, failing with EEXIST if anything (a directory, a file, a symlink) already has the
    /// name: the exclusive create Directory.CreateDirectory doesn't offer.</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int mkdir(string path, uint mode);

    /// <summary>Creates a hard link <paramref name="newpath"/> to an existing file <paramref name="oldpath"/>; returns
    /// 0 on success.</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int link(string oldpath, string newpath);
}

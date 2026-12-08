using System.Runtime.InteropServices;

namespace Mutato.Cli.Infra;

/// <summary>The POSIX calls .NET has no API for: a new session, a signal to a process group, and a process's group.</summary>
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

    public const int EEXIST = 17; // the same on Linux and macOS

    /// <summary>Creates a directory, failing with EEXIST if anything (a directory, a file, a symlink) already has the
    /// name: the exclusive create Directory.CreateDirectory doesn't offer.</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int mkdir(string path, uint mode);
}

using System.Runtime.InteropServices;

namespace Mutato.Gui;

/// <summary>
/// The terminal's Ctrl-C, which reaches a live window too since it shares mutato's process group. It's mutato's to act
/// on: it aborts the run and says so on the feed, and the window stays up to show how the run ended.
/// </summary>
internal static partial class Interrupt
{
    private const int Sigint = 2;
    private const nint Ignored = 1;

    /// <summary>Leaves every Ctrl-C to mutato from now on. Call it once the window system has started: that closes the
    /// windows on a Ctrl-C of its own accord, whatever other handlers say, so the signal must never arrive.</summary>
    public static void Ignore()
    {
        // On Windows the window has no console for a Ctrl-C to come from.
        if (!OperatingSystem.IsWindows())
        {
            _ = Signal(Sigint, Ignored);
        }
    }

    [LibraryImport("libc", EntryPoint = "signal")]
    private static partial nint Signal(int signal, nint handler);
}

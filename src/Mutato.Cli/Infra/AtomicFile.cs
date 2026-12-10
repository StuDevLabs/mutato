using System.Text;

namespace Mutato.Cli.Infra;

/// <summary>Writes a file whole: to a temp file, then moved over the old one, so a writer killed mid-write never leaves
/// half a file for a reader. The temp file's name is this process's own and this write's own, so two writers, even
/// ones holding no lock, can't tear each other's.</summary>
internal static class AtomicFile
{
    private static int writes;

    public static void WriteAllText(string path, string text) => Write(
        path,
        s => s.Write(Encoding.UTF8.GetBytes(text)));

    public static void Write(string path, Action<Stream> write)
    {
        var tmp = $"{path}.{Environment.ProcessId}.{Interlocked.Increment(ref writes)}.tmp";
        using (var s = File.Create(tmp))
        {
            write(s);
        }
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                // Windows refuses to replace a file a reader has open; the reader is quick. A fixed back-off between
                // tries that keeps no deadline, so no clock to fake.
#pragma warning disable RS0030
                Thread.Sleep(20);
#pragma warning restore RS0030
            }
        }
    }
}

namespace Mutato.Cli.Infra;

/// <summary>An exclusive OS lock on a file: .NET takes <see cref="FileShare.None"/> as one on every platform, and the
/// OS drops it when the holder dies. The file is left in place when released: deleting it would let a waiter lock a
/// file a newcomer has already replaced.</summary>
internal static class FileLock
{
    /// <summary>The lock on <paramref name="path"/>, or null while another holder has it. Throws
    /// <see cref="NotSupportedException"/> on a filesystem without file locks.</summary>
    public static FileStream? TryAcquire(string path)
    {
        FileStream held;
        try
        {
            held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }

        // On a filesystem without file locks .NET opens the file anyway and says nothing: a second open from here would
        // then succeed too, and two holders could each believe they hold it.
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            held.Dispose();
            throw new NotSupportedException($"the filesystem holding {path} doesn't support file locks");
        }
        catch (IOException)
        {
            // Refused: the lock holds.
        }
        return held;
    }

    /// <summary>The lock on <paramref name="path"/>, retried every <paramref name="retry"/> on <paramref name="time"/>
    /// while another holder has it, or null after <paramref name="wait"/>. Blocks the calling thread. Throws
    /// <see cref="NotSupportedException"/> on a filesystem without file locks.</summary>
    public static FileStream? TryAcquire(string path, TimeSpan wait, TimeSpan retry, TimeProvider time)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            if (TryAcquire(path) is { } held)
            {
                return held;
            }

            if (time.GetElapsedTime(started) >= wait)
            {
                return null;
            }

            Task.Delay(retry, time).GetAwaiter().GetResult();
        }
    }
}

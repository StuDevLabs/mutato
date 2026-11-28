using System.Text;

namespace Mutato.Cli;

/// <summary>
/// Expands an abbreviated object name (<c>ec014e9</c>) to the full hashes it could mean, by reading the object
/// store directly: GitReader looks objects up by full hash only. Loose objects are a directory listing; packed
/// ones are a binary search of each pack's <c>.idx</c> name table. A linked worktree's objects live in the common
/// gitdir, and <c>objects/info/alternates</c> adds further stores. SHA-1 object names only, as GitReader reads.
/// A store that can't be read is an error, not an empty answer: a match missed there could leave a prefix looking
/// unique when it isn't.
/// </summary>
public static class AbbreviatedHash
{
    /// <summary>Git's own floor: shorter prefixes are never read as object names.</summary>
    public const int MinLength = 4;

    const int HashBytes = 20;
    const int HexLength = HashBytes * 2;

    /// <summary>Whether <paramref name="s"/> can be an abbreviated object name: hex, at least
    /// <see cref="MinLength"/> and fewer than 40 characters.</summary>
    public static bool IsCandidate(string s) =>
        s.Length is >= MinLength and < HexLength && s.All(char.IsAsciiHexDigit);

    /// <summary>Every object name in the store under <paramref name="gitDir"/> starting with
    /// <paramref name="prefix"/>, lowercase and without duplicates, in ordinal order.</summary>
    public static IReadOnlyList<string> Expand(string gitDir, string prefix)
    {
        if (!IsCandidate(prefix))
        {
            return [];
        }

        prefix = prefix.ToLowerInvariant();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var objects in ObjectStores(gitDir))
        {
            AddLoose(objects, prefix, found);
            foreach (var idx in Files(Path.Combine(objects, "pack"), "*.idx"))
            {
                AddPacked(idx, prefix, found);
            }
        }

        return [.. found];
    }

    /// <summary>Whether the repository reads objects from a store besides its own, through
    /// <c>objects/info/alternates</c> (<c>git clone --shared</c> or <c>--reference</c>). Reads only this repository's own alternates file, so the error path that asks never walks the chain.</summary>
    public static bool BorrowsObjects(string gitDir) =>
        AlternateEntries(Path.Combine(CommonDir(gitDir), "objects")).Count > 0;

    /// <summary>Git's own cap on alternates nesting: it reads the alternates of stores up to this many links from the
    /// repository's own (which is depth 0), so a chain reaches six links; stores further out are ignored, by git
    /// too.</summary>
    const int MaxAlternateDepth = 5;

    /// <summary>The objects directory a gitdir reads from (the common dir's, for a linked worktree), then its
    /// alternates, transitively. A store that isn't there is skipped, as git skips it; one that can't be checked
    /// or read throws.</summary>
    static List<string> ObjectStores(string gitDir)
    {
        var stores = new List<string>();
        var pending = new Queue<(string Dir, int Depth)>([(Path.Combine(CommonDir(gitDir), "objects"), 0)]);
        while (pending.TryDequeue(out var next))
        {
            var dir = Path.GetFullPath(next.Dir);
            if (stores.Contains(dir, StringComparer.Ordinal) || !DirectoryExists(dir))
            {
                continue;
            }

            stores.Add(dir);
            if (next.Depth <= MaxAlternateDepth)
            {
                foreach (var alt in AlternateEntries(dir))
                {
                    pending.Enqueue((alt, next.Depth + 1));
                }
            }
        }

        return stores;
    }

    /// <summary>The gitdir holding shared state: a linked worktree's <c>commondir</c> names it.</summary>
    static string CommonDir(string gitDir) =>
        ReadIfPresent(Path.Combine(gitDir, "commondir")) is { } common
            ? Path.GetFullPath(common.Trim(), gitDir)
            : gitDir;

    /// <summary>The stores an objects dir's <c>info/alternates</c> lists, as absolute paths; relative entries are
    /// relative to the objects dir.</summary>
    static List<string> AlternateEntries(string objectsDir)
    {
        var entries = new List<string>();
        var text = ReadIfPresent(Path.Combine(objectsDir, "info", "alternates"));
        foreach (var line in text?.Split('\n') ?? [])
        {
            // As git reads it: the raw line, spaces and any \r included (git doesn't strip a CRLF's either, so
            // neither finds that store); # in column 0 is a comment.
            if (line.Length > 0 && line[0] != '#')
            {
                entries.Add(Path.GetFullPath(UnquoteC(line), objectsDir));
            }
        }

        return entries;
    }

    /// <summary>A file's text, or null when it isn't there. Not <see cref="File.Exists"/>, which also answers false
    /// when the file can't be checked: an unreadable alternates file must fail the search, not shorten it.</summary>
    static string? ReadIfPresent(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Like <see cref="Directory.Exists"/>, but a directory that can't be checked throws instead of
    /// answering false.</summary>
    static bool DirectoryExists(string dir)
    {
        try
        {
            return (File.GetAttributes(dir) & FileAttributes.Directory) != 0;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Git C-quotes an alternate path that needs escaping: <c>"..."</c> with <c>\"</c>, <c>\\</c>,
    /// <c>\t</c>-style escapes and <c>\ooo</c> octal bytes, which together spell UTF-8. Anything else is as written.
    /// </summary>
    internal static string UnquoteC(string s)
    {
        if (s.Length < 2 || s[0] != '"' || s[^1] != '"')
        {
            return s;
        }

        var bytes = new List<byte>();
        var end = s.Length - 1;
        for (var i = 1; i < end;)
        {
            if (s[i] != '\\')
            {
                var next = s.IndexOf('\\', i, end - i);
                var run = next < 0 ? end : next;
                bytes.AddRange(Encoding.UTF8.GetBytes(s[i..run]));
                i = run;
                continue;
            }

            if (++i >= end)
            {
                break; // a trailing lone backslash: nothing to escape
            }

            var c = s[i];
            if (c is >= '0' and <= '3' && i + 2 < end && IsOctal(s[i + 1]) && IsOctal(s[i + 2]))
            {
                bytes.Add((byte)((c - '0') << 6 | (s[i + 1] - '0') << 3 | (s[i + 2] - '0')));
                i += 3;
                continue;
            }

            bytes.Add(c switch
            {
                'a' => 7,
                'b' => 8,
                't' => 9,
                'n' => 10,
                'v' => 11,
                'f' => 12,
                'r' => 13,
                _ => (byte)c,
            });
            i++;
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    static bool IsOctal(char c) => c is >= '0' and <= '7';

    static void AddLoose(string objects, string prefix, SortedSet<string> found)
    {
        var fanDir = Path.Combine(objects, prefix[..2]);
        foreach (var file in Files(fanDir, prefix[2..] + "*"))
        {
            var name = prefix[..2] + Path.GetFileName(file).ToLowerInvariant();
            if (name.Length == HexLength && name.All(char.IsAsciiHexDigit))
            {
                found.Add(name);
            }
        }
    }

    /// <summary>Pack index v2 (<c>\377tOc</c>, version 2) or the headerless v1: a 256-entry cumulative fan-out by
    /// first byte, then the sorted names — packed back to back in v2, each after a 4-byte offset in v1.</summary>
    static void AddPacked(string idxPath, string prefix, SortedSet<string> found)
    {
        try
        {
            ReadPacked(idxPath, prefix, found);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Truncated, unreadable, or repacked away mid-read: say which index, rather than a bare end-of-stream.
            throw new IOException($"can't read pack index {idxPath}: {e.Message}", e);
        }
    }

    static void ReadPacked(string idxPath, string prefix, SortedSet<string> found)
    {
        using var f = new FileStream(
            idxPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        Span<byte> head = stackalloc byte[8];
        f.ReadExactly(head);
        var v2 = head[0] == 0xFF && head[1] == (byte)'t' && head[2] == (byte)'O' && head[3] == (byte)'c';
        if (v2 && ReadBigEndian(head[4..]) != 2)
        {
            throw new InvalidDataException($"pack index {idxPath} is version {ReadBigEndian(head[4..])}, not 2");
        }

        long fanoutAt = v2 ? 8 : 0;
        long namesAt = fanoutAt + 256 * 4;
        int stride = v2 ? HashBytes : 4 + HashBytes;
        int nameOffset = v2 ? 0 : 4;

        var firstByte = Convert.ToByte(prefix[..2], 16);
        var lo = firstByte == 0 ? 0 : ReadFanout(f, fanoutAt, firstByte - 1);
        var hi = ReadFanout(f, fanoutAt, firstByte);

        // Lower bound of the prefix among the names in the first-byte bucket, then read forward while they match.
        var key = PrefixKey(prefix);
        var name = new byte[HashBytes];
        var (a, b) = (lo, hi);
        while (a < b)
        {
            var mid = a + (b - a) / 2;
            ReadName(f, namesAt + (long)mid * stride + nameOffset, name);
            if (name.AsSpan().SequenceCompareTo(key) < 0)
            {
                a = mid + 1;
            }
            else
            {
                b = mid;
            }
        }

        for (var i = a; i < hi; i++)
        {
            ReadName(f, namesAt + (long)i * stride + nameOffset, name);
            var hex = Convert.ToHexStringLower(name);
            if (!hex.StartsWith(prefix, StringComparison.Ordinal))
            {
                break;
            }

            found.Add(hex);
        }
    }

    /// <summary>The smallest name the prefix matches, as far as its digits go: an odd prefix is padded with a zero
    /// nibble, so <c>abc</c> searches from <c>abc0</c>, past the <c>ab0</c>..<c>abb</c> names it doesn't match.</summary>
    static byte[] PrefixKey(string prefix) => Convert.FromHexString(prefix.Length % 2 == 0 ? prefix : prefix + "0");

    static int ReadFanout(FileStream f, long fanoutAt, int index)
    {
        Span<byte> b = stackalloc byte[4];
        f.Position = fanoutAt + index * 4L;
        f.ReadExactly(b);
        return checked((int)ReadBigEndian(b));
    }

    static void ReadName(FileStream f, long at, byte[] into)
    {
        f.Position = at;
        f.ReadExactly(into);
    }

    static uint ReadBigEndian(ReadOnlySpan<byte> b) =>
        (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3];

    /// <summary>A directory's matching files; none when it isn't there, but an error when it can't be listed.</summary>
    static string[] Files(string dir, string pattern)
    {
        try
        {
            return Directory.GetFiles(dir, pattern);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }
}

namespace Mutato.Cli;

/// <summary>
/// Expands an abbreviated object name (<c>ec014e9</c>) to the full hashes it could mean, by reading the object
/// store directly: GitReader looks objects up by full hash only. Loose objects are a directory listing; packed
/// ones are a binary search of each pack's <c>.idx</c> name table. A linked worktree's objects live in the common
/// gitdir, and <c>objects/info/alternates</c> adds further stores. SHA-1 object names only, as GitReader reads.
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
            foreach (var idx in SafeFiles(Path.Combine(objects, "pack"), "*.idx"))
            {
                AddPacked(idx, prefix, found);
            }
        }

        return [.. found];
    }

    /// <summary>The objects directory a gitdir reads from (the common dir's, for a linked worktree), then its
    /// alternates, transitively.</summary>
    static List<string> ObjectStores(string gitDir)
    {
        var common = gitDir;
        var commondirFile = Path.Combine(gitDir, "commondir");
        if (File.Exists(commondirFile))
        {
            common = Path.GetFullPath(File.ReadAllText(commondirFile).Trim(), gitDir);
        }

        var stores = new List<string>();
        var pending = new Queue<string>([Path.Combine(common, "objects")]);
        while (pending.TryDequeue(out var dir))
        {
            dir = Path.GetFullPath(dir);
            if (stores.Contains(dir, StringComparer.Ordinal) || !Directory.Exists(dir))
            {
                continue;
            }

            stores.Add(dir);
            var alternates = Path.Combine(dir, "info", "alternates");
            if (!File.Exists(alternates))
            {
                continue;
            }

            foreach (var line in File.ReadAllLines(alternates))
            {
                var alt = line.Trim();
                if (alt.Length > 0 && !alt.StartsWith('#'))
                {
                    pending.Enqueue(Path.GetFullPath(alt, dir)); // relative entries are relative to this objects dir
                }
            }
        }

        return stores;
    }

    static void AddLoose(string objects, string prefix, SortedSet<string> found)
    {
        var fanDir = Path.Combine(objects, prefix[..2]);
        foreach (var file in SafeFiles(fanDir, prefix[2..] + "*"))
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
                return; // a future index version: skip it rather than misread it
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A pack being repacked away under us, or a truncated index: git would skip it too.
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

    static IEnumerable<string> SafeFiles(string dir, string pattern)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}

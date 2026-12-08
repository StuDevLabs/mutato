using System.Buffers.Binary;

namespace Mutato.Cli.Scope;

/// <summary>
/// Expands an abbreviated object name (<c>ec014e9</c>) to the full SHA-1 hashes it could mean, by reading the
/// object store directly (GitReader looks objects up by full hash only): loose objects, each pack's v2 <c>.idx</c>,
/// the common gitdir of a linked worktree, and <c>objects/info/alternates</c>. Anything unusual is refused, not
/// worked around: a full hash skips this lookup, so a refusal costs the user a few more digits.
/// </summary>
internal static class AbbreviatedHash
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
    /// <paramref name="prefix"/>, lowercase and without duplicates, in ordinal order. Throws, asking for the full
    /// hash, when the store can't be read cleanly.</summary>
    public static IReadOnlyList<string> Expand(string gitDir, string prefix)
    {
        if (!IsCandidate(prefix))
        {
            return [];
        }

        prefix = prefix.ToLowerInvariant();
        try
        {
            // Two reads that agree saw a settled store; a repack between them could hide a competing match.
            var first = Search(gitDir, prefix);
            if (!first.SequenceEqual(Search(gitDir, prefix)))
            {
                throw new IOException("the object store changed while it was read");
            }

            return first;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidOperationException(
                $"can't resolve '{prefix}' uniquely ({e.Message}); pass the full commit hash", e);
        }
    }

    /// <summary>Whether the repository reads objects from another store through <c>objects/info/alternates</c>
    /// (<c>git clone --shared</c> or <c>--reference</c>).</summary>
    public static bool BorrowsObjects(string gitDir) =>
        AlternateLines(Path.Combine(GitDirs.CommonDirOf(gitDir), "objects")).Any();

    /// <summary>The pack indexes in the repository's own store that aren't version 2. GitReader can't read one, so
    /// every ref fails, long before an abbreviated hash is expanded.</summary>
    public static List<string> OldPackIndexes(string gitDir) =>
        [.. Files(Path.Combine(GitDirs.CommonDirOf(gitDir), "objects", "pack"), "*.idx").Where(idx => !IsV2(idx))];

    static List<string> Search(string gitDir, string prefix)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var objects in ObjectStores(gitDir))
        {
            found.UnionWith(Files(Path.Combine(objects, prefix[..2]), prefix[2..] + "*")
                .Select(file => prefix[..2] + Path.GetFileName(file).ToLowerInvariant())
                .Where(name => name.Length == HexLength && name.All(char.IsAsciiHexDigit)));
            foreach (var idx in Files(Path.Combine(objects, "pack"), "*.idx"))
            {
                AddPacked(idx, prefix, found);
            }
        }

        return [.. found];
    }

    /// <summary>The objects directory a gitdir reads from (the common dir's, for a linked worktree), then its
    /// alternates, transitively. A store that isn't there is skipped, as git skips it.</summary>
    static List<string> ObjectStores(string gitDir)
    {
        var stores = new List<string>();
        var pending = new Queue<string>([Path.Combine(GitDirs.CommonDirOf(gitDir), "objects")]);
        while (pending.TryDequeue(out var dir))
        {
            dir = Path.GetFullPath(dir);
            if (!stores.Contains(dir, StringComparer.Ordinal) && Directory.Exists(dir))
            {
                stores.Add(dir);
                foreach (var alt in AlternateEntries(dir))
                {
                    pending.Enqueue(alt);
                }
            }
        }

        return stores;
    }

    /// <summary>An objects dir's alternates, one raw path per line as git reads them, relative ones to the objects
    /// dir; <c>#</c> starts a comment. A C-quoted entry isn't decoded but refused.</summary>
    static IEnumerable<string> AlternateEntries(string objectsDir) =>
        AlternateLines(objectsDir)
            .Select(l => l.StartsWith('"')
                ? throw new InvalidDataException($"{objectsDir}/info/alternates has a quoted entry")
                : Path.GetFullPath(l, objectsDir));

    static IEnumerable<string> AlternateLines(string objectsDir)
    {
        var file = Path.Combine(objectsDir, "info", "alternates");
        return File.Exists(file)
            ? File.ReadAllText(file).Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#'))
            : [];
    }

    /// <summary>Pack index v2 (<c>\377tOc</c>, version 2): a 256-entry cumulative fan-out by first byte, then the
    /// sorted names back to back. Any other version throws.</summary>
    static void AddPacked(string idxPath, string prefix, SortedSet<string> found)
    {
        using var f = Open(idxPath);
        if (!IsV2(f))
        {
            throw new InvalidDataException($"pack index {idxPath} isn't version 2");
        }

        const long namesAt = 8 + 256 * 4;
        var firstByte = Convert.ToByte(prefix[..2], 16);
        var lo = firstByte == 0 ? 0 : ReadCount(f, 8 + (firstByte - 1) * 4L);
        var hi = ReadCount(f, 8 + firstByte * 4L);
        if (f.Length < namesAt + ReadCount(f, 8 + 255 * 4L) * HashBytes)
        {
            throw new InvalidDataException($"pack index {idxPath} is truncated");
        }

        // Lower bound of the prefix among the names in the first-byte bucket, then read forward while they match.
        // An odd prefix is padded with a zero nibble, so abc searches from abc0.
        var key = Convert.FromHexString(prefix.Length % 2 == 0 ? prefix : prefix + "0");
        var name = new byte[HashBytes];
        var (a, b) = (lo, hi);
        while (a < b)
        {
            var mid = a + (b - a) / 2;
            Read(f, namesAt + mid * HashBytes, name);
            (a, b) = name.AsSpan().SequenceCompareTo(key) < 0 ? (mid + 1, b) : (a, mid);
        }

        for (var i = a; i < hi; i++)
        {
            Read(f, namesAt + i * HashBytes, name);
            var hex = Convert.ToHexStringLower(name);
            if (!hex.StartsWith(prefix, StringComparison.Ordinal))
            {
                break;
            }

            found.Add(hex);
        }
    }

    static bool IsV2(string idxPath)
    {
        using var f = Open(idxPath);
        return IsV2(f);
    }

    static bool IsV2(FileStream f) =>
        f.Length >= 8 && Read(f, 0, new byte[8]) is [0xFF, (byte)'t', (byte)'O', (byte)'c', 0, 0, 0, 2];

    static long ReadCount(FileStream f, long at) => BinaryPrimitives.ReadUInt32BigEndian(Read(f, at, new byte[4]));

    static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    static byte[] Read(FileStream f, long at, byte[] into)
    {
        f.Position = at;
        f.ReadExactly(into);
        return into;
    }

    /// <summary>A directory's matching files; none when it isn't there.</summary>
    static string[] Files(string dir, string pattern) => Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : [];
}

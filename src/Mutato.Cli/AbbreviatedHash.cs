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
        for (var attempt = 1; ; attempt++)
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            var stores = ObjectStores(gitDir);
            var listed = new List<string[]>();
            var complete = true;
            for (var i = 0; i < stores.Count; i++)
            {
                // The packs are listed before the loose objects are read: a repack that loosens a replaced pack's
                // unreachable objects (-A) after this point changes the pack set, so the pass reruns; one that
                // finished before it left them loose, where AddLoose finds them.
                var packDir = Path.Combine(stores[i], "pack");
                var indexes = Files(packDir, "*.idx");
                string[] packFiles;
                using (AroundPackListing.Value?.Invoke(packDir))
                {
                    packFiles = Files(packDir, "*.pack");
                }

                var packs = new HashSet<string>(packFiles, StringComparer.Ordinal);
                listed.Add([.. indexes, .. packFiles]);
                AddLoose(stores[i], prefix, found);
                foreach (var idx in indexes)
                {
                    // An index whose pack wasn't listed is left over, and skipped as git skips it. One whose pack was
                    // listed but is gone by the time it's read went in a repack: this pass is incomplete.
                    if (packs.Contains(Path.ChangeExtension(idx, ".pack"))
                        && !AddPacked(idx, prefix, found, ownStore: i == 0)) // the repository's own store comes first
                    {
                        complete = false;
                    }
                }
            }

            // A repack during the search installs packs this listing never saw and removes ones it did (with their
            // loose objects), so names can move out of sight. A pass that read every listed pack, and finds the same
            // indexes and packs after, saw them all: a pack's name hashes its contents, so a same-named pack holds the
            // same objects even if a repack rewrote it in between (A -> B -> A). A pack skipped because it vanished
            // isn't covered by that, however briefly it was gone, so its pass reruns; and comparing the pack listing
            // too catches one missing only from that listing (taken just after the index listing), which made its
            // index look left over.
            if (complete
                && stores.Select((store, i) => PackDirListing(Path.Combine(store, "pack")).SequenceEqual(listed[i]))
                    .All(same => same))
            {
                return [.. found];
            }

            if (attempt == MaxSearches)
            {
                throw new IOException(
                    $"the object store changed under {MaxSearches} searches in a row (a repack running?); run again");
            }
        }
    }

    /// <summary>Searches tried before giving up on an object store that keeps changing under them.</summary>
    const int MaxSearches = 3;

    /// <summary>A pack dir's indexes, then its packs, each in ordinal order: what a pass saw of it.</summary>
    static string[] PackDirListing(string packDir) => [.. Files(packDir, "*.idx"), .. Files(packDir, "*.pack")];

    /// <summary>A test seam around each pass's pack listing, which comes just after its index listing: called with
    /// the pack dir before it, the returned handle disposed after it. Flows with the calling test only.</summary>
    internal static readonly AsyncLocal<Func<string, IDisposable?>?> AroundPackListing = new();

    /// <summary>Whether the repository reads objects from a store besides its own, through
    /// <c>objects/info/alternates</c> (<c>git clone --shared</c> or <c>--reference</c>). Reads only this repository's own alternates file, so the error path that asks never walks the chain.</summary>
    public static bool BorrowsObjects(string gitDir) =>
        AlternateEntries(Path.Combine(CommonDir(gitDir), "objects")).Count > 0;

    /// <summary>Rewrites one pack's index as version 2 in place, run from inside the repository. Not
    /// <c>git repack</c>: it leaves a pack with a <c>.keep</c> file as it is, and under <c>pack.indexVersion=1</c>
    /// writes v1 again. The command holds no path from the repository, only git's own <c>pack-&lt;hex&gt;</c> name,
    /// so pasting it into a shell can't run anything a directory name smuggles in; null for any other name.
    /// </summary>
    public static string? ReindexCommand(string idxPath)
    {
        var name = Path.GetFileNameWithoutExtension(idxPath);
        return name.StartsWith("pack-", StringComparison.Ordinal)
            && name.Length > 5
            && name[5..].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
            ? $"git index-pack --index-version=2 \"$(git rev-parse --git-common-dir)/objects/pack/{name}.pack\""
            : null;
    }

    /// <summary>How to fix a v1 index, as the tail of a sentence. The concrete command names the repository's own
    /// store, so an index in an alternate store gets the general advice: the command would miss its pack.</summary>
    internal static string ReindexAdvice(string idxPath, bool ownStore = true) =>
        ownStore && ReindexCommand(idxPath) is { } command
            ? $"`{command}` rewrites it as version 2"
            : "`git index-pack --index-version=2` on its pack rewrites it as version 2";

    /// <summary>The pack indexes in the repository's own store that aren't version 2. GitReader can't read one, so
    /// every ref fails, long before an abbreviated hash is expanded.</summary>
    public static List<string> OldPackIndexes(string gitDir)
    {
        var old = new List<string>();
        Span<byte> head = stackalloc byte[8];
        foreach (var idx in Files(Path.Combine(CommonDir(gitDir), "objects", "pack"), "*.idx"))
        {
            using var f = new FileStream(idx, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length < head.Length || IndexVersion(f, head) != 2)
            {
                old.Add(idx);
            }
        }

        return old;
    }

    /// <summary>A pack index's version: the one after its <c>\377tOc</c> header, or 1 for the headerless v1.</summary>
    static uint IndexVersion(FileStream f, Span<byte> head)
    {
        f.Position = 0;
        f.ReadExactly(head);
        var headed = head[0] == 0xFF && head[1] == (byte)'t' && head[2] == (byte)'O' && head[3] == (byte)'c';
        return headed ? ReadBigEndian(head[4..]) : 1;
    }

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
    /// relative to the objects dir. Parsed the way git's <c>parse_alt_odb_entry</c> does: an entry starting with
    /// <c>#</c> is a comment to the end of the line; one starting with a quote that decodes is the path up to the
    /// closing quote, and the character after that is skipped as the separator (so a CRLF's <c>\r</c> goes, and
    /// the <c>\n</c> becomes an empty entry); anything else, broken quoting included, is the raw line, spaces and
    /// <c>\r</c> and all.</summary>
    static List<string> AlternateEntries(string objectsDir)
    {
        var entries = new List<string>();
        var text = ReadIfPresent(Path.Combine(objectsDir, "info", "alternates")) ?? "";
        var i = 0;
        while (i < text.Length)
        {
            string? entry = null;
            int end;
            if (text[i] == '#')
            {
                end = LineEnd(text, i);
            }
            else if (text[i] != '"' || !TryUnquoteC(text, i, out entry, out end))
            {
                end = LineEnd(text, i);
                entry = text[i..end];
            }

            i = end < text.Length ? end + 1 : end;
            if (!string.IsNullOrEmpty(entry))
            {
                entries.Add(Path.GetFullPath(entry, objectsDir));
            }
        }

        return entries;
    }

    static int LineEnd(string text, int from) => text.IndexOf('\n', from) is var n and >= 0 ? n : text.Length;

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

    /// <summary>Git's <c>unquote_c_style</c>: decodes the C-quoted string opening at <paramref name="start"/>
    /// (<c>\"</c>, <c>\\</c>, <c>\a</c> <c>\b</c> <c>\f</c> <c>\n</c> <c>\r</c> <c>\t</c> <c>\v</c>, and
    /// <c>\ooo</c> octal bytes, which together spell UTF-8) up to its closing quote, and sets
    /// <paramref name="end"/> just past that quote. False for broken quoting: an unknown escape, a short octal, or
    /// no closing quote.</summary>
    internal static bool TryUnquoteC(string s, int start, out string value, out int end)
    {
        value = "";
        end = start;
        var bytes = new List<byte>();
        for (var i = start + 1; i < s.Length;)
        {
            var c = s[i];
            if (c == '"')
            {
                value = Encoding.UTF8.GetString([.. bytes]);
                end = i + 1;
                return true;
            }

            if (c != '\\')
            {
                var next = s.IndexOfAny(['"', '\\'], i);
                var run = next < 0 ? s.Length : next;
                bytes.AddRange(Encoding.UTF8.GetBytes(s[i..run]));
                i = run;
                continue;
            }

            if (i + 1 >= s.Length)
            {
                return false;
            }

            var e = s[i + 1];
            if (e is >= '0' and <= '3')
            {
                if (i + 3 >= s.Length || !IsOctal(s[i + 2]) || !IsOctal(s[i + 3]))
                {
                    return false;
                }

                bytes.Add((byte)((e - '0') << 6 | (s[i + 2] - '0') << 3 | (s[i + 3] - '0')));
                i += 4;
                continue;
            }

            byte? b = e switch
            {
                'a' => 7,
                'b' => 8,
                't' => 9,
                'n' => 10,
                'v' => 11,
                'f' => 12,
                'r' => 13,
                '\\' or '"' => (byte)e,
                _ => null,
            };
            if (b is null)
            {
                return false;
            }

            bytes.Add(b.Value);
            i += 2;
        }

        return false;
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

    /// <summary>Pack index v2 (<c>\377tOc</c>, version 2): a 256-entry cumulative fan-out by first byte, then the
    /// sorted names back to back. Any other index is an error: GitReader can't read the headerless v1 either, so a
    /// name found there would only fail later, and skipping the index could make a prefix look unique.</summary>
    /// <summary>A test seam around each pack read: called with the index path before the read, and the returned
    /// handle disposed after it, so a test can make a pack vanish for just that read. Flows with the calling
    /// test only.</summary>
    internal static readonly AsyncLocal<Func<string, IDisposable?>?> AroundPackRead = new();

    /// <summary>False when the pack or its index vanished before it could be read.</summary>
    static bool AddPacked(string idxPath, string prefix, SortedSet<string> found, bool ownStore)
    {
        using var around = AroundPackRead.Value?.Invoke(idxPath);
        try
        {
            return ReadPacked(idxPath, prefix, found, ownStore);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Truncated, unreadable, or repacked away mid-read: say which index, rather than a bare end-of-stream.
            throw new IOException($"can't read pack index {idxPath}: {e.Message}", e);
        }
    }

    /// <summary>False when the pack or its index vanished since the listing (a repack): Expand reruns that pass.
    /// </summary>
    static bool ReadPacked(string idxPath, string prefix, SortedSet<string> found, bool ownStore)
    {
        if (PackObjectCount(Path.ChangeExtension(idxPath, ".pack")) is not { } packed)
        {
            return false;
        }

        FileStream f;
        try
        {
            f = new FileStream(idxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        using var _ = f;
        Span<byte> head = stackalloc byte[8];
        if (IndexVersion(f, head) is var version and not 2)
        {
            throw new InvalidDataException(
                $"pack index {idxPath} is version {version}, which mutato can't read (only version 2); "
              + ReindexAdvice(idxPath, ownStore));
        }

        const long namesAt = 8 + 256 * 4;
        var fanout = ReadFanout(f, idxPath);

        // The total, checked against the pack's own header: a fan-out that undercounts at the top end has no name
        // after its last bucket to give it away.
        if (packed != (uint)fanout[255])
        {
            throw new InvalidDataException(
                $"pack index {idxPath} is malformed: it counts {fanout[255]} objects, its pack {packed}");
        }

        var firstByte = Convert.ToByte(prefix[..2], 16);
        var lo = firstByte == 0 ? 0 : fanout[firstByte - 1];
        var hi = fanout[firstByte];
        var name = new byte[HashBytes];

        // The bucket's bounds, checked against the names on either side of it: with the names sorted, that makes it
        // exactly the names starting with this byte, so a miscounted fan-out can't hide one even while it ascends.
        if (lo > 0)
        {
            ReadName(f, namesAt + (long)(lo - 1) * HashBytes, name);
            if (name[0] >= firstByte)
            {
                throw new InvalidDataException(
                    $"pack index {idxPath} is malformed: fan-out {firstByte - 1:x2} is too high");
            }
        }

        if (hi < fanout[255])
        {
            ReadName(f, namesAt + (long)hi * HashBytes, name);
            if (name[0] <= firstByte)
            {
                throw new InvalidDataException($"pack index {idxPath} is malformed: fan-out {firstByte:x2} is too low");
            }
        }

        // Lower bound of the prefix among the names in the first-byte bucket, then read forward while they match.
        var key = PrefixKey(prefix);
        var (a, b) = (lo, hi);
        while (a < b)
        {
            var mid = a + (b - a) / 2;
            ReadName(f, namesAt + (long)mid * HashBytes, name);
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
            ReadName(f, namesAt + (long)i * HashBytes, name);
            var hex = Convert.ToHexStringLower(name);
            if (!hex.StartsWith(prefix, StringComparison.Ordinal))
            {
                break;
            }

            found.Add(hex);
        }

        return true;
    }

    /// <summary>The smallest name the prefix matches, as far as its digits go: an odd prefix is padded with a zero
    /// nibble, so <c>abc</c> searches from <c>abc0</c>, past the <c>ab0</c>..<c>abb</c> names it doesn't match.</summary>
    static byte[] PrefixKey(string prefix) => Convert.FromHexString(prefix.Length % 2 == 0 ? prefix : prefix + "0");

    /// <summary>A v2 index's fan-out, checked against the file before any bucket is trusted: counts never fall, and
    /// the file holds the names, CRCs, offsets and two trailing hashes that the last count implies. A malformed index
    /// is an error, since a bucket read from it could leave out a competing match.</summary>
    static int[] ReadFanout(FileStream f, string idxPath)
    {
        Span<byte> raw = stackalloc byte[256 * 4];
        f.Position = 8;
        f.ReadExactly(raw);
        var fanout = new int[256];
        for (var i = 0; i < 256; i++)
        {
            var count = ReadBigEndian(raw[(i * 4)..]);
            if (count > int.MaxValue || (i > 0 && count < fanout[i - 1]))
            {
                throw new InvalidDataException($"pack index {idxPath} is malformed: its fan-out isn't ascending");
            }

            fanout[i] = (int)count;
        }

        var needed = 8 + 256 * 4 + (long)fanout[255] * (HashBytes + 4 + 4) + 2 * HashBytes;
        if (f.Length < needed)
        {
            throw new InvalidDataException(
                $"pack index {idxPath} is malformed: {f.Length} bytes, too short for its {fanout[255]} objects");
        }

        return fanout;
    }

    /// <summary>The object count in a pack's header (<c>PACK</c>, version, count), or null when the pack isn't
    /// there.</summary>
    static uint? PackObjectCount(string packPath)
    {
        FileStream f;
        try
        {
            f = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        using (f)
        {
            Span<byte> head = stackalloc byte[12];
            f.ReadExactly(head);
            if (head[0] != (byte)'P' || head[1] != (byte)'A' || head[2] != (byte)'C' || head[3] != (byte)'K')
            {
                throw new InvalidDataException($"pack {packPath} has no PACK header");
            }

            return ReadBigEndian(head[8..]);
        }
    }

    static void ReadName(FileStream f, long at, byte[] into)
    {
        f.Position = at;
        f.ReadExactly(into);
    }

    static uint ReadBigEndian(ReadOnlySpan<byte> b) =>
        (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3];

    /// <summary>A directory's matching files in ordinal order, so two listings compare; none when it isn't there,
    /// but an error when it can't be listed.</summary>
    static string[] Files(string dir, string pattern)
    {
        try
        {
            var files = Directory.GetFiles(dir, pattern);
            Array.Sort(files, StringComparer.Ordinal);
            return files;
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }
}

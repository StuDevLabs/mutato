using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Mutato.Cli.Coverage;

namespace Mutato.Cli.History;

/// <summary>
/// The covering tests a survivor ran, each as a key of its class, name and code (<see cref="KeyOf"/>), so a later run
/// can tell which of today's tests the mutant has already survived. Many survivors share one set, and a suite's sets
/// share most of their tests, so the history stores one table of keys and each distinct set as runs of places in it
/// (<see cref="TestSetTable"/>). A set read from a file stays packed until something asks for its keys.
/// </summary>
internal sealed class TestSet : IEquatable<TestSet>
{
    private readonly ulong[] table;
    private readonly byte[]? runs;
    private int? hash;

    private TestSet(ulong[] table, byte[]? runs) => (this.table, this.runs) = (table, runs);

    /// <summary>A test's key. A display name alone can name two tests (a bare method name in two classes), so its
    /// class is in it; the lengths keep one part from running into the next.</summary>
    public static ulong KeyOf(string testClass, string name, string code) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{testClass.Length}:{testClass}{name.Length}:{name}{code}")));

    public static TestSet Of(IEnumerable<ulong> keys) => new([.. keys.Distinct().Order()], null);

    /// <summary>A set as the file holds it, or null when its runs don't fit <paramref name="table"/>.</summary>
    public static TestSet? Packed(ulong[] table, byte[] runs) =>
        TryRead(table.Length, runs, null) ? new TestSet(table, runs) : null;

    /// <summary>The keys, each once, smallest first.</summary>
    public ulong[] Keys()
    {
        if (runs is null)
        {
            return table;
        }

        var keys = new List<ulong>();
        TryRead(table.Length, runs, i => keys.Add(table[i]));
        keys.Sort();
        return [.. keys];
    }

    /// <summary>The tests of <paramref name="uids"/> that aren't in the set, in their order: new, changed, or with no
    /// key at all (<paramref name="keyOf"/> is null for a test another one can't be told from).</summary>
    public string[] Missing(IEnumerable<string> uids, Func<string, ulong?> keyOf)
    {
        var keys = Keys();
        return [.. uids.Where(u => keyOf(u) is not { } key || Array.BinarySearch(keys, key) < 0)];
    }

    /// <summary>The tests that share their class and display name with another, such as two data rows that print
    /// alike: which of them a mutant survived can't be told.</summary>
    public static HashSet<string> SharedNames(IEnumerable<string> uids, IReadOnlyDictionary<string, string> classes,
        TestNames names) =>
        uids.Distinct()
            .GroupBy(u => (classes.GetValueOrDefault(u), names.NameOf(u)))
            .Where(g => g.Skip(1).Any())
            .SelectMany(g => g)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The set's runs over a table, given its members' places there, smallest first: for each run of
    /// neighbouring places, how many places were skipped before it and how many follow its first, as varints.</summary>
    public static byte[] Pack(IReadOnlyList<int> places)
    {
        var bytes = new List<byte>();
        var next = 0;
        for (var i = 0; i < places.Count;)
        {
            var last = i;
            while (last + 1 < places.Count && places[last + 1] == places[last] + 1)
            {
                last++;
            }
            Append(bytes, places[i] - next);
            Append(bytes, last - i);
            next = places[last] + 1;
            i = last + 1;
        }
        return [.. bytes];
    }

    private static void Append(List<byte> bytes, int value)
    {
        var left = (uint)value;
        while (left > 0x7F)
        {
            bytes.Add((byte)(left | 0x80));
            left >>= 7;
        }
        bytes.Add((byte)left);
    }

    private static bool TryRead(int size, byte[] runs, Action<int>? place)
    {
        var at = 0;
        long next = 0;
        while (at < runs.Length)
        {
            if (ReadVarint(runs, ref at) is not { } skipped || ReadVarint(runs, ref at) is not { } follow
                || next + skipped + follow >= size)
            {
                return false;
            }

            next += skipped;
            for (var i = 0; i <= follow && place is not null; i++)
            {
                place((int)(next + i));
            }
            next += follow + 1;
        }
        return true;
    }

    private static long? ReadVarint(byte[] bytes, ref int at)
    {
        long value = 0;
        for (var shift = 0; shift < 35 && at < bytes.Length; shift += 7)
        {
            var b = bytes[at++];
            value |= (long)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return value;
            }
        }
        return null;
    }

    public bool Equals(TestSet? other) => other is not null
        && (ReferenceEquals(this, other)
            || (GetHashCode() == other.GetHashCode() && Keys().AsSpan().SequenceEqual(other.Keys())));

    public override bool Equals(object? obj) => Equals(obj as TestSet);

    public override int GetHashCode()
    {
        if (hash is not { } known)
        {
            var h = new HashCode();
            foreach (var key in Keys())
            {
                h.Add(key);
            }
            hash = known = h.ToHashCode();
        }
        return known;
    }
}

/// <summary>Several <see cref="TestSet"/>s as the history file stores them: one table of the keys they use, and each
/// distinct set packed over it. <see cref="IndexOf"/> says which one an entry's set is.</summary>
internal sealed class TestSetTable
{
    private readonly Dictionary<TestSet, int> indexOf = new();

    /// <summary>The keys, tests that share the same sets side by side, which is what makes a set's runs few.</summary>
    public ulong[] Keys
    {
        get;
    }

    public List<byte[]> Sets
    {
        get;
    } = [];

    /// <param name="sets">The entries' sets in the order the entries are written, which fixes the file's bytes.</param>
    public TestSetTable(IEnumerable<TestSet> sets)
    {
        var keysOf = new List<ulong[]>();
        var setsOf = new Dictionary<ulong, List<int>>();
        foreach (var set in sets)
        {
            if (!indexOf.TryAdd(set, keysOf.Count))
            {
                continue;
            }
            var keys = set.Keys();
            foreach (var key in keys)
            {
                if (!setsOf.TryGetValue(key, out var used))
                {
                    setsOf[key] = used = [];
                }
                used.Add(keysOf.Count);
            }
            keysOf.Add(keys);
        }

        Keys = [.. setsOf.Keys];
        Array.Sort(Keys, (a, b) => Compare(setsOf[a], setsOf[b]) is var bySets and not 0 ? bySets : a.CompareTo(b));
        var placeOf = Keys.Select((key, i) => (key, i)).ToDictionary(x => x.key, x => x.i);
        foreach (var keys in keysOf)
        {
            Sets.Add(TestSet.Pack([.. keys.Select(k => placeOf[k]).Order()]));
        }
    }

    public int IndexOf(TestSet set) => indexOf[set];

    private static int Compare(List<int> a, List<int> b)
    {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            if (a[i] != b[i])
            {
                return a[i].CompareTo(b[i]);
            }
        }
        return a.Count.CompareTo(b.Count);
    }
}

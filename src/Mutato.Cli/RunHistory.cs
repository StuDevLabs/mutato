using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Mutato.Cli;

/// <summary>How a mutant was decided: the route its verdict came from.</summary>
internal enum HistoryRoute : byte
{
    None = 0,
    /// <summary>Warm, on its covering tests.</summary>
    Warm = 1,
    /// <summary>Warm on its named tests, then cold if it got through them (#387).</summary>
    WarmFirst = 2,
    /// <summary>A cold one-shot against the whole suite.</summary>
    Cold = 3,
}

/// <summary>What a run concluded about a mutant: a kill a test scored, a kill by hanging (a timeout or a run
/// that never answered — inferred, never watched), or a survivor.</summary>
internal enum HistoryVerdict : byte
{
    Killed = 0,
    Survived = 1,
    Hung = 2,
}

/// <summary>
/// One mutant's record in the run history. <see cref="Killer"/> is the <see cref="RunHistory.NameHash"/> of the
/// test that scored a kill. <see cref="Covering"/> is the <see cref="RunHistory.Fingerprint"/> of its covering
/// tests' names. <see cref="Streak"/> counts the runs
/// in a row that observed this verdict, and <see cref="Flips"/> the times an observation changed it: a mutant that
/// has flipped is never reused. <see cref="KillerFailedAlone"/>: the killer was tried alone in a fresh worker and
/// didn't kill, so the next run doesn't try it alone again.
/// </summary>
internal sealed record HistoryEntry(
    HistoryVerdict Verdict,
    uint? Killer = null,
    HistoryRoute Route = HistoryRoute.None,
    uint? Covering = null,
    int Streak = 1,
    int Flips = 0,
    bool KillerFailedAlone = false)
{
    public const int MaxCount = 15;
}

/// <summary>
/// What earlier runs learned about each mutant: its verdict, the test that killed it, how it was decided and how
/// steady that has been. A run reads it to try known killers first (#501) and to take a verdict without re-running
/// it when nothing that decided it has changed (#502), and writes it back at the end.
/// <para>
/// It is a compact binary file and isn't meant to be read or reviewed: about 18 bytes a mutant, sorted, so a
/// committed history grows by small deltas. Mutants are named by an 8-byte hash of their <see cref="MutantKeys"/>
/// key, tests by a 4-byte hash of their display name — never their uid, which can carry the checkout path. A
/// test-name collision only proposes an extra test to try; a run never decides anything on a name alone.
/// </para>
/// </summary>
internal sealed class RunHistory
{
    public const string FileName = "history.bin";
    private const uint Magic = 0x4854554D; // "MUTH"
    private const byte Version = 1;

    public static string DefaultPath(string baseDir) => Path.Combine(baseDir, MutatoDir.Name, FileName);

    public Dictionary<ulong, HistoryEntry> Entries
    {
        get;
    } = new();

    /// <summary>The mutato build that wrote the file. Reuse needs the same one: an engine change can change a verdict.
    /// </summary>
    public string? Engine
    {
        get; init;
    }

    /// <summary>The warm host the writing run's tests ran under.</summary>
    public string? Host
    {
        get; init;
    }

    /// <summary>The <see cref="Fingerprint"/> of every test name in the writing run's suite: what a mutant any test can
    /// reach (hit outside a test, or decided cold) is reused against.</summary>
    public uint Suite
    {
        get; init;
    }

    /// <summary>How many runs have written this history.</summary>
    public uint Runs
    {
        get; init;
    }

    /// <summary>A missing file is an empty history; so is an unreadable one, said once on <paramref name="diag"/>. The
    /// history only ever saves work, so it never fails a run.</summary>
    public static RunHistory Load(string path, TextWriter diag)
    {
        if (!File.Exists(path))
        {
            return new RunHistory();
        }

        try
        {
            using var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            if (r.ReadUInt32() != Magic || r.ReadByte() != Version)
            {
                diag.WriteLine($"  history   : {path} is not a history this mutato can read; starting without it");
                return new RunHistory();
            }

            var history = new RunHistory
            {
                Engine = r.ReadString(),
                Host = r.ReadString(),
                Suite = r.ReadUInt32(),
                Runs = r.ReadUInt32(),
            };
            var count = r.ReadInt32();
            for (var i = 0; i < count; i++)
            {
                var key = r.ReadUInt64();
                var flags = r.ReadByte();
                var counts = r.ReadByte();
                uint? killer = (flags & HasKiller) != 0 ? r.ReadUInt32() : null;
                uint? covering = (flags & HasCovering) != 0 ? r.ReadUInt32() : null;
                history.Entries[key] = new HistoryEntry(
                    (HistoryVerdict)(flags & 0b11),
                    killer,
                    (HistoryRoute)((flags >> 2) & 0b11),
                    covering,
                    Streak: counts & 0x0F,
                    Flips: counts >> 4,
                    KillerFailedAlone: (flags & FailedAlone) != 0);
            }
            return history;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or DecoderFallbackException)
        {
            diag.WriteLine($"  history   : {path} could not be read ({ex.Message}); starting without it");
            return new RunHistory();
        }
    }

    private const byte HasKiller = 1 << 4, HasCovering = 1 << 5, FailedAlone = 1 << 6;

    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // Written aside and moved over, so a run killed mid-write never leaves half a file for the next to read.
        var tmp = path + ".tmp";
        using (var w = new BinaryWriter(File.Create(tmp), Encoding.UTF8))
        {
            w.Write(Magic);
            w.Write(Version);
            w.Write(Engine ?? "");
            w.Write(Host ?? "");
            w.Write(Suite);
            w.Write(Runs);
            w.Write(Entries.Count);
            foreach (var (key, e) in Entries.OrderBy(e => e.Key))
            {
                w.Write(key);
                w.Write((byte)((byte)e.Verdict | ((byte)e.Route << 2) | (e.Killer is null ? 0 : HasKiller)
                    | (e.Covering is null ? 0 : HasCovering) | (e.KillerFailedAlone ? FailedAlone : 0)));
                w.Write(
                    (byte)(Math.Min(e.Streak, HistoryEntry.MaxCount) | (Math.Min(e.Flips, HistoryEntry.MaxCount) << 4)));
                if (e.Killer is { } k)
                {
                    w.Write(k);
                }
                if (e.Covering is { } c)
                {
                    w.Write(c);
                }
            }
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The next history: <paramref name="observed"/> over this one. A run that scored every mutant replaces
    /// the rest, so code that's gone drops out; a scoped or aborted run only adds, so a <c>--since</c> run never erases
    /// what a full run learned.</summary>
    public RunHistory Next(IReadOnlyDictionary<ulong, HistoryEntry> observed, bool complete, string host, uint suite)
    {
        var next = new RunHistory { Engine = EngineVersion, Host = host, Suite = suite, Runs = Runs + 1 };
        if (!complete)
        {
            foreach (var (k, v) in Entries)
            {
                next.Entries[k] = v;
            }
        }
        foreach (var (k, v) in observed)
        {
            next.Entries[k] = v;
        }
        return next;
    }

    /// <summary>What this run saw, folded into what the history knew: the streak grows while the verdict holds. Moving
    /// between survived and killed counts a flip; a kill that hung one run and failed a test the next is still a kill,
    /// so it only restarts the streak.</summary>
    public static HistoryEntry Observe(HistoryEntry? before, HistoryEntry now) => before is null
        ? now
        : now with
        {
            Streak = before.Verdict == now.Verdict ? Math.Min(before.Streak + 1, HistoryEntry.MaxCount) : 1,
            Flips = Math.Min(before.Flips + ((before.Verdict == HistoryVerdict.Survived) != (now.Verdict == HistoryVerdict.Survived)
                    ? 1
                    : 0),
                HistoryEntry.MaxCount),
        };

    /// <summary>A set of test names as one 4-byte hash, order-free. The <c>*</c> of a hit outside any test is a name
    /// like any other here, so gaining or losing one changes it.</summary>
    public static uint Fingerprint(IEnumerable<string> names) =>
        Hash32(string.Join('\n', names.Order(StringComparer.Ordinal)));

    /// <summary>A test's display name as 4 bytes.</summary>
    public static uint NameHash(string name) => Hash32(name);

    public static ulong KeyHash(string key) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static uint Hash32(string s) =>
        BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public static string EngineVersion
    {
        get;
    } =
        typeof(RunHistory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
}

/// <summary>
/// A mutant's identity across runs. Mutant ids are positions in one build's catalog, so they move whenever
/// anything is added above them. A key is built from what the mutant is instead: the file relative to the
/// project, the member it sits in, the operator, and a hash of its replacement and of the source lines its span
/// covers, with columns. No line numbers, so an edit elsewhere in the file leaves the key alone, and any edit
/// to the mutant's own lines changes it. An ordinal tells apart identical mutants on identical lines in the
/// same member.
/// </summary>
internal static class MutantKeys
{
    /// <summary>Keys for every mutant whose source can be read; the rest have none and the history passes them
    /// by.</summary>
    public static Dictionary<int, ulong> For(IEnumerable<Mutant> catalog, string baseDir) =>
        Readable(catalog, baseDir).ToDictionary(kv => kv.Key, kv => RunHistory.KeyHash(kv.Value));

    /// <summary>The keys as text, before hashing: what a key is made of.</summary>
    public static Dictionary<int, string> Readable(IEnumerable<Mutant> catalog, string baseDir)
    {
        var lines = new Dictionary<string, string[]?>(StringComparer.Ordinal);
        var stems = new List<(Mutant M, string Stem)>();
        foreach (var m in catalog)
        {
            if (m.Source is not { } s)
            {
                continue;
            }

            if (!lines.TryGetValue(s.File, out var text))
            {
                text = File.Exists(s.File) ? File.ReadAllText(s.File).Split('\n') : null;
                lines[s.File] = text;
            }
            if (text is null || s.StartLine < 1 || s.EndLine > text.Length || s.EndLine < s.StartLine)
            {
                continue;
            }

            var span = string.Join('\n', text[(s.StartLine - 1)..s.EndLine].Select(l => l.TrimEnd('\r')));
            var rel = Path.GetRelativePath(baseDir, s.File).Replace('\\', '/');
            stems.Add((m, $"{rel}|{m.DeclaringType}.{m.MethodName}|{m.Operator}|"
                + Hash($"{span}\0{s.StartColumn}:{s.EndColumn}\0{m.Symbol}\0{m.Replacement}")));
        }

        var keys = new Dictionary<int, string>();
        foreach (var group in stems.GroupBy(x => x.Stem, StringComparer.Ordinal))
        {
            var ordinal = 0;
            foreach (var (m, stem) in group.OrderBy(x => x.M.Source!.StartLine).ThenBy(x => x.M.Source!.StartColumn)
                .ThenBy(x => x.M.Id))
            {
                keys[m.Id] = $"{stem}#{ordinal++}";
            }
        }
        return keys;
    }

    private static string Hash(string s) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)), 0, 6);
}

/// <summary>
/// This run's tests by display name, from the coverage pass's <c>.names</c> sidecar. Display names are what the
/// history knows tests by; uids are what a host runs. A name can match several uids (TUnit names a test by its
/// method, so two classes can share one), and a lookup returns them all: the history only ever proposes a test to
/// try, and running one extra never decides anything.
/// </summary>
internal sealed class TestNames
{
    private readonly Dictionary<string, string> nameOf;
    private readonly ILookup<uint, string> uidsOfHash;

    public TestNames(IReadOnlyDictionary<string, string> names)
    {
        nameOf = new Dictionary<string, string>(names, StringComparer.Ordinal);
        uidsOfHash = nameOf.ToLookup(kv => RunHistory.NameHash(kv.Value), kv => kv.Key);
    }

    /// <summary>Every uid the host named.</summary>
    public IEnumerable<string> Uids => nameOf.Keys;

    /// <summary>A uid's display name, or the uid itself when the host never named it — still stable on the
    /// machine that wrote it.</summary>
    public string NameOf(string uid) => nameOf.GetValueOrDefault(uid) ?? uid;

    /// <summary>The uids a recorded <see cref="RunHistory.NameHash"/> can mean in this run.</summary>
    public string[] Resolve(uint nameHash) => uidsOfHash[nameHash].Order(StringComparer.Ordinal).ToArray();

    /// <summary>The uids a name printed by a bare cold exec's runner can mean: an exact display name, else the shorter
    /// name such a runner prints (the method, without class or arguments).</summary>
    public string[] ResolvePrinted(string name)
    {
        var exact = nameOf.Where(kv => kv.Value == name).Select(kv => kv.Key).ToArray();
        if (exact.Length > 0)
        {
            return exact.Order(StringComparer.Ordinal).ToArray();
        }

        return nameOf
            .Where(kv => IsShortFor(name, kv.Value) || IsShortFor(name, kv.Key))
            .Select(kv => kv.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsShortFor(string shortName, string full) =>
        full.StartsWith(shortName + "(", StringComparison.Ordinal)
        || full.EndsWith("." + shortName, StringComparison.Ordinal)
        || full.Contains("." + shortName + "(", StringComparison.Ordinal)
        || full.Contains("." + shortName + ".", StringComparison.Ordinal);

    /// <summary>The <c>.names</c> sidecar's escaping: a display name can carry any character its arguments do.
    /// </summary>
    public static string Escape(string s) =>
        s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

    public static string Unescape(string s)
    {
        if (!s.Contains('\\'))
        {
            return s;
        }

        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                sb.Append(s[++i] switch
                {
                    't' => '\t',
                    'n' => '\n',
                    'r' => '\r',
                    var c => c
                });
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }
}

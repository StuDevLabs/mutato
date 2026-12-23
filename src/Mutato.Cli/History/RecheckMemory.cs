using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Mutato.Cli.History;

/// <summary>What the second unmutated pass said about one build of the tests, as the run history keeps it.
/// <see cref="Build"/> is <see cref="RecheckMemory.BuildFingerprint"/>; with <see cref="Engine"/>, <see cref="Host"/>
/// and <see cref="Setup"/> it is the record's key. <see cref="CleanStreak"/> counts clean passes in a row under it, and
/// <see cref="Failed"/> says one failed, which no later clean pass under the same build forgets.
/// <see cref="FirstTouch"/> holds the keys of the mutants the last clean pass found first-touch only.</summary>
internal sealed record RecheckRecord(
    ulong Build,
    string Engine,
    string Host,
    string Setup,
    int CleanStreak,
    bool Failed,
    uint SeenRun,
    int SeenDay,
    IReadOnlyList<ulong> FirstTouch)
{
    /// <summary>The record's identity: <see cref="RecheckMemory.Fold"/> matches an observation to its record under
    /// whatever engine both name, so this compares the engine it is given, not <see cref="RunHistory.DecidedUnder"/>'s.
    /// </summary>
    public bool SameKey(ulong build, string engine, string host, string setup) =>
        Build == build && Engine == engine && Host == host && Setup == setup;
}

/// <summary>How a run's second pass ended: twice clean, a failure the second time, or no answer (the worker died or
/// hung on it).</summary>
internal enum RecheckAnswer
{
    Clean,
    Failed,
    NoAnswer,
}

/// <summary>What this run's second pass found, for the history to fold in. <paramref name="Mutants"/>: the ones it
/// answers for, when it ran only the tests that reach them.</summary>
internal sealed record RecheckObservation(
    ulong Build,
    string Engine,
    string Host,
    string Setup,
    RecheckAnswer Answer,
    IReadOnlyList<ulong> FirstTouch,
    IReadOnlySet<int>? Mutants = null);

/// <summary>
/// When a run can take the second unmutated pass's answer from the run history instead of running it again.
/// <para>
/// Whether a suite runs twice clean in one process depends on all of the test code, all of the code under test and
/// every package they load, so the answer is kept against a fingerprint of the tests' whole output directory, and a
/// change to any file there (a comment edit moves the target's DLL) runs the pass again. A no-op rerun or a forced
/// rebuild leaves the directory byte-identical. The first-touch half follows the same key, since which mutants run
/// only once per process is a property of the same build.
/// </para>
/// <para>
/// One clean pass isn't proof: a test that fails only sometimes on its second run would be remembered as clean. So
/// the answer is taken only after <see cref="CleanStreakToSkip"/> clean passes in a row, never once a pass under that
/// build has failed, and the pass still runs one run in <see cref="RunEvery"/>.
/// </para>
/// </summary>
internal static class RecheckMemory
{
    /// <summary>Clean passes in a row under one build before a run takes the answer instead of running the pass.</summary>
    public const int CleanStreakToSkip = 2;

    /// <summary>A run that could take the answer still runs the pass when this many history runs have passed since one
    /// last did.</summary>
    public const int RunEvery = 5;

    /// <summary>Records kept, the most recently run first: each worktree builds its own, so a shared history sees
    /// several.</summary>
    public const int MaxRecords = 32;

    private const int MaxCount = 15;

    /// <summary>The build a second pass over part of the tests is remembered under: <paramref name="build"/> and the
    /// mutants it answers for, by this build's ids. Never the build itself, so the answer can't stand for the whole suite.
    /// </summary>
    public static ulong Scoped(ulong build, IEnumerable<int> mutants)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{build:x16}:{string.Join(',', mutants.Order())}"));
        return BinaryPrimitives.ReadUInt64LittleEndian(hash.GetHashAndReset());
    }

    /// <summary>The record a run can take instead of running the pass, or null: same build, engine, host and setup,
    /// never failed, clean <see cref="CleanStreakToSkip"/> times in a row, and run within the last <see cref="RunEvery"/>
    /// history runs and <see cref="RunHistory.RefreshDays"/> days. Histories read as one (several targets, ADR 0002) can
    /// hold a record of the build from each, and nothing orders observations across files (a record keeps only its own
    /// file's run and the day), so every one of them must allow it: a failure or a restarted streak in any target's file
    /// runs the pass. The answer taken is then every record's first-touch set together.</summary>
    /// <param name="mutants">The mutants a run of part of the target scores: a pass over just the tests that reach those
    /// will do too, unless a pass under the build has failed.</param>
    public static RecheckRecord? Skippable(RunHistory history, ulong build, string engine, string host, string setup,
        int today, IReadOnlySet<int>? mutants = null) =>
        Of(history, build, engine, host, setup, today)
        ?? (mutants is null || history.Rechecks.Any(r => r.Failed && r.SameKey(build, engine, host, setup))
            ? null
            : Of(history, Scoped(build, mutants), engine, host, setup, today));

    private static RecheckRecord? Of(RunHistory history, ulong build, string engine, string host, string setup,
        int today) =>
        history.Rechecks.Where(r => r.SameKey(build, engine, host, setup)).ToList() is { Count: > 0 } same
        && same.TrueForAll(r => !r.Failed
            && r.CleanStreak >= CleanStreakToSkip
            && (long)history.Runs - r.SeenRun < RunEvery
            && today - r.SeenDay <= RunHistory.RefreshDays)
            ? same.Count == 1
                ? same[0]
                : same.MaxBy(r => r.SeenDay)! with { FirstTouch = [.. same.SelectMany(r => r.FirstTouch).Distinct()] }
            : null;

    /// <summary>The records after <paramref name="observed"/>, run at history run <paramref name="runs"/>: a clean pass
    /// extends the streak and replaces the first-touch set, a failure marks the build for good, and no answer restarts
    /// the streak. Records no run has refreshed for <see cref="RunHistory.RetainDays"/> days age out.
    /// <para>A pass over part of the tests answers for its own mutants only, but one that wasn't clean counts against the
    /// whole build too: those tests are in the whole pass as well. Once a build has failed, a clean partial pass only keeps
    /// that record fresh, so runs of many scopes can't push it past the cap.</para></summary>
    public static List<RecheckRecord> Fold(IEnumerable<RecheckRecord> before, RecheckObservation? observed, uint runs,
        int today)
    {
        var next = before.Where(r => today - r.SeenDay <= RunHistory.RetainDays).ToList();
        if (observed is not { } o)
        {
            return Capped(next);
        }
        ulong[] builds = o.Mutants is not { } mutants
            || next.Exists(r => r.Failed && r.SameKey(o.Build, o.Engine, o.Host, o.Setup)) ? [o.Build]
            : o.Answer == RecheckAnswer.Clean ? [Scoped(o.Build, mutants)]
                : [o.Build, Scoped(o.Build, mutants)];
        foreach (var build in builds)
        {
            var at = next.FindIndex(r => r.SameKey(build, o.Engine, o.Host, o.Setup));
            var prior = at >= 0 ? next[at] : null;
            var failed = (prior?.Failed ?? false) || o.Answer == RecheckAnswer.Failed;
            var record = new RecheckRecord(
                build,
                o.Engine,
                o.Host,
                o.Setup,
                CleanStreak: o.Answer == RecheckAnswer.Clean ? Math.Min((prior?.CleanStreak ?? 0) + 1, MaxCount) : 0,
                Failed: failed,
                SeenRun: runs,
                SeenDay: today,
                FirstTouch: o.Answer == RecheckAnswer.Clean ? o.FirstTouch.Distinct().Order().ToArray() : []);
            if (at >= 0)
            {
                next[at] = record;
            }
            else
            {
                next.Add(record);
            }
        }
        return Capped(next);

        static List<RecheckRecord> Capped(List<RecheckRecord> records) =>
            records.OrderByDescending(r => r.SeenRun).ThenByDescending(r => r.SeenDay).Take(MaxRecords).ToList();
    }

    /// <summary>
    /// Every file under the tests' output directory, by path and content, with the runtime mutato runs on: the
    /// test code, the code under test, the packages they load and the files copied beside them, so any change to
    /// them changes it. <c>TestResults/</c> at the top is left out, since a test platform writes its logs there.
    /// Null when a file can't be read, and then nothing is taken from the history.
    /// </summary>
    public static ulong? BuildFingerprint(string dir)
    {
        try
        {
            var root = Path.GetFullPath(dir);
            if (FilesUnder(root) is not { } all)
            {
                return null;
            }
            var files = all
                .Select(f => (Rel: Path.GetRelativePath(root, f).Replace('\\', '/'), Full: f))
                .Where(f => !f.Rel.StartsWith("TestResults/", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Rel, StringComparer.Ordinal)
                .ToList();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes(RuntimeInformation.FrameworkDescription + "\0"));
            var buffer = new byte[81920];
            foreach (var (rel, full) in files)
            {
                using var s = new FileStream(full, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                // Length-prefixed, so no path or content can run into the next.
                hash.AppendData(Encoding.UTF8.GetBytes($"{rel.Length}:{rel}\0{s.Length}\0"));
                int n;
                while ((n = s.Read(buffer)) > 0)
                {
                    hash.AppendData(buffer, 0, n);
                }
            }
            return BinaryPrimitives.ReadUInt64LittleEndian(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Every file under <paramref name="root"/>, however deep, hidden ones included. Null on a linked directory:
    /// .NET's own walk follows one, round a loop if it leads back up, and a depth cap would leave deeper files out
    /// of the fingerprint, so a change to them wouldn't run the pass again.
    /// </summary>
    private static List<string>? FilesUnder(string root)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        var files = new List<string>();
        var dirs = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (dirs.TryPop(out var d))
        {
            foreach (var e in d.EnumerateFileSystemInfos("*", options))
            {
                if (e is DirectoryInfo sub)
                {
                    if (sub.LinkTarget is not null)
                    {
                        return null;
                    }
                    dirs.Push(sub);
                }
                else
                {
                    files.Add(e.FullName);
                }
            }
        }
        return files;
    }
}

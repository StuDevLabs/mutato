using System.Text.RegularExpressions;

namespace Mutato.Cli.Sweep;

/// <summary>
/// How tests did with no mutant active, and which kills that puts in doubt.
/// <para>
/// A test that both passed and failed in processes no mutant had run in is <b>unstable</b>: something outside the
/// process differed, such as a live service that limits how often it answers, or the test can't pass twice. A test
/// that only ever failed alone may need a sibling's set-up instead.
/// </para>
/// <para>
/// A failed clean replay, in a worker mutants have used, is weaker: a mutant may have poisoned the worker. It counts
/// only beside an unstable test of the same class, since tests of one class tend to share what they call.
/// </para>
/// <para>
/// A failure that names a snapshot file or a port in use says nothing either way: another process's test may have written
/// or deleted the file, or taken the port. Kills by one have a recheck of their own (<see cref="Collisions"/>), which
/// decides them.
/// </para>
/// Thread-safe: lanes report as they finish.
/// </summary>
internal sealed partial class UnmutatedRuns
{
    /// <summary>How often a test whose replays keep failing is tried again after it passed a try.</summary>
    private const int MaxTries = 5;

    private const string AfterName = " — ";

    private sealed class Test
    {
        public int Tries;
        public bool Passed;
        public bool Unstable;
        public readonly HashSet<string> Failures = new(StringComparer.Ordinal);
        public readonly HashSet<string> ReplayFailures = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, Test> tests = new(StringComparer.Ordinal);
    private readonly HashSet<string> unasked = new(StringComparer.Ordinal);
    private readonly Lock gate = new();

    /// <inheritdoc cref="Record(string, bool, string?)"/>
    public void Record(string uid, RunResult r)
    {
        if (r.Collision is null)
        {
            Record(uid, r.Failed == 0, r.Detail);
        }
    }

    /// <summary>A run in a process no mutant had run in.</summary>
    public void Record(string uid, bool passed, string? failure)
    {
        lock (gate)
        {
            var t = Of(uid);
            t.Tries++;
            t.Passed |= passed;
            if (!passed)
            {
                t.Failures.Add(Text(failure));
            }
            t.Unstable |= t.Passed && t.Failures.Count > 0;
        }
    }

    /// <summary>A clean replay that failed, in a worker mutants had used.</summary>
    /// <param name="failed">The run that failed, or the one it repeated when it doesn't say how.</param>
    public void ReplayFailed(string uid, RunResult failed)
    {
        if (failed.Collision is null)
        {
            ReplayFailed(uid, failed.Detail);
        }
    }

    /// <inheritdoc cref="ReplayFailed(string, RunResult)"/>
    public void ReplayFailed(string uid, string? failure)
    {
        lock (gate)
        {
            Of(uid).ReplayFailures.Add(Text(failure));
        }
    }

    /// <summary>The second unmutated pass's failures, each <c>name — text</c> (its <c>.fail</c> file): the first pass
    /// passed every one of these tests.</summary>
    public void SecondPassFailed(IEnumerable<string> lines, IEnumerable<string> uids, Func<string, string> nameOf)
    {
        // Some hosts leave the class off. A line that could name two tests says which failed of neither.
        var names = uids.Select(u => (Uid: u, Name: nameOf(u))).ToList();
        foreach (var line in lines)
        {
            // The name ends at any of the separators, since it can hold one itself.
            var named = new HashSet<string>(StringComparer.Ordinal);
            for (var at = line.IndexOf(AfterName, StringComparison.Ordinal); at >= 0; at = line.IndexOf(
                AfterName,
                at + 1,
                StringComparison.Ordinal))
            {
                var said = line[..at];
                named.UnionWith(names.Where(n => n.Name == said
                    || n.Name.EndsWith("." + said, StringComparison.Ordinal)).Select(n => n.Uid));
            }
            if (named.Count == 1)
            {
                Record(named.Single(), passed: true, null);
                Record(named.Single(), passed: false, line);
            }
        }
    }

    /// <summary>The suite passed before the sweep with this test, which has now failed in it.</summary>
    public void FailedInSuite(string uid, string? failure)
    {
        lock (gate)
        {
            var t = Of(uid);
            t.Failures.Add(Text(failure));
            t.Unstable = true;
        }
    }

    /// <summary>Whether a test that has only passed is worth another try, its clean replay having failed again.
    /// </summary>
    public bool TryAgain(string uid)
    {
        lock (gate)
        {
            return Of(uid) is { Failures.Count: 0, Tries: < MaxTries };
        }
    }

    /// <summary>A test whose clean replay failed, and whether it passes alone in a fresh worker is yet to be asked.
    /// </summary>
    public void LeaveUnasked(string uid)
    {
        lock (gate)
        {
            unasked.Add(uid);
        }
    }

    /// <summary>The tests <see cref="LeaveUnasked"/> left that have still only passed, or never been tried.</summary>
    public IReadOnlyList<string> Unasked()
    {
        lock (gate)
        {
            return [.. unasked.Where(u => Of(u).Failures.Count == 0).Order(StringComparer.Ordinal)];
        }
    }

    public bool IsUnstable(string uid)
    {
        lock (gate)
        {
            return tests.GetValueOrDefault(uid) is { Unstable: true };
        }
    }

    /// <summary>The unstable tests.</summary>
    public IReadOnlyList<string> Unstable()
    {
        lock (gate)
        {
            return [.. tests.Where(t => t.Value.Unstable).Select(t => t.Key).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>Whether a kill's <paramref name="reason"/> quotes a failure <paramref name="uid"/> also gave in a
    /// process no mutant had run in. A failure without a message can't be told apart, so it counts.</summary>
    public bool FailedTheSameWay(string uid, string? reason)
    {
        lock (gate)
        {
            return tests.GetValueOrDefault(uid) is { } t && t.Failures.Any(f => f.Length == 0 || Quotes(reason, f));
        }
    }

    /// <summary>The kills in doubt: those that quote a failure a test of the killer's class, or the killer itself, gave
    /// with no mutant active, where that class has an unstable test. One a live service made often names a test that
    /// had passed its own unmutated runs, by luck.</summary>
    /// <param name="classOf">A test's class, or null when it can't be told.</param>
    public Func<string, string?, bool> Doubts(Func<string, string?> classOf)
    {
        lock (gate)
        {
            // A test of no known class stands alone.
            string Group(string uid) => classOf(uid) ?? "\0" + uid;

            var shaky = tests.Where(t => t.Value.Unstable).Select(t => Group(t.Key)).ToHashSet(StringComparer.Ordinal);
            var texts = tests.Where(t => shaky.Contains(Group(t.Key)))
                .GroupBy(t => Group(t.Key), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.SelectMany(t => t.Value.Failures.Concat(t.Value.ReplayFailures))
                    .Where(f => f.Length > 0).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            return (uid, reason) => (IsUnstable(uid) && FailedTheSameWay(uid, reason))
                || (texts.TryGetValue(Group(uid), out var known) && known.Any(f => Quotes(reason, f)));
        }
    }

    private static bool Quotes(string? reason, string text) =>
        reason is not null && Plain(reason).Contains(text, StringComparison.Ordinal);

    /// <summary>What a failure says after the test's name, which <see cref="AfterName"/> starts.</summary>
    private static string Text(string? failure)
    {
        if (string.IsNullOrWhiteSpace(failure))
        {
            return "";
        }

        var at = failure.IndexOf(AfterName, StringComparison.Ordinal);
        return Plain(at < 0 ? failure : failure[at..]);
    }

    // Without what differs between two tests that fail for one cause: the address each called, and where in the code.
    private static string Plain(string text)
    {
        var frame = StackFrame().Match(text);
        return Address().Replace(frame.Success ? text[..frame.Index] : text, "<url>").TrimEnd();
    }

    [GeneratedRegex(@"\s*[¶\n]\s*at \S+\(")]
    private static partial Regex StackFrame();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]*://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    private Test Of(string uid)
    {
        if (!tests.TryGetValue(uid, out var t))
        {
            tests[uid] = t = new Test();
        }

        return t;
    }
}

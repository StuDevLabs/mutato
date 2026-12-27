using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>The one results sink behind every warm host (and the cold one-shots): outcome
/// counts, per-case durations (adaptive-timeout input), first-failure diagnostics, and the
/// lifecycle hooks that feed the per-test overstay watchdog. Framework adapters translate
/// their message type into these calls — xUnit v3 via <see cref="XunitMessageSink"/>
/// (IMessageSink), VSTest via <see cref="RunHandle"/> (IFrameworkHandle), the MTP driver
/// calls it directly through the corlib-only <see cref="IMutatoRunSink"/> boundary (so it
/// works identically whether the driver lives in the default or the isolated load context),
/// and the direct TUnit host calls it inline.</summary>
internal sealed class RunSink : IMutatoRunSink
{
    /// <summary>How many failure messages a run keeps. A whole suite can fail, and these are read back
    /// by the baseline's diagnostics.</summary>
    public const int MaxFailures = 25;

    public int Passed, Failed;
    /// <summary>Results that were neither a pass nor a failure (<see cref="NonVerdict"/>): skipped, inconclusive or
    /// not run.</summary>
    public int Skipped;
    /// <summary>A mutant run's covering tests, as its RUN command names them: the tests <see cref="PassedTests"/>
    /// and <see cref="CreditedSkips"/> count. Null outside a mutant run.</summary>
    public IReadOnlySet<string>? Requested;
    /// <summary>The tests a mutant run may count as having run when they skip: those the coverage pass saw
    /// skip themselves, as the RUN command marks them. Null outside a mutant run.</summary>
    public IReadOnlySet<string>? SkipCredit;
    private readonly HashSet<string> passedTests = new(StringComparer.Ordinal);
    private readonly HashSet<string> skippedTests = new(StringComparer.Ordinal);

    /// <summary>Tests that may fail on a taken port before one counts as a failure. A mutant that fails this many has
    /// probably left the port open itself, and the rest of its tests would only say so again.</summary>
    public const int MaxCollided = 25;
    /// <summary>Set, a test that found its port taken (<see cref="Collisions.IsPort"/>) is no failure yet: the run goes
    /// on, and <see cref="Unanswered"/> names it to be run again.</summary>
    public bool TolerateCollisions;
    private readonly Dictionary<string, string?> collided = new(StringComparer.Ordinal);

    /// <summary>Whether a test found its port taken, and that hasn't been counted as a failure.</summary>
    public bool HasCollided
    {
        get
        {
            lock (this)
            {
                return collided.Count > 0;
            }
        }
    }

    /// <summary>Those of <paramref name="uids"/> to run again after a collision: the tests that collided, and any the
    /// framework didn't get to because it stopped at the first one.</summary>
    public string[] Unanswered(IEnumerable<string> uids)
    {
        lock (this)
        {
            return uids.Where(u => collided.ContainsKey(u) || (!passedTests.Contains(u) && !skippedTests.Contains(u)))
                .ToArray();
        }
    }

    /// <summary>Takes over what <paramref name="earlier"/> counted, all but the tests that collided, which this run is
    /// to answer for.</summary>
    public void Continue(RunSink earlier)
    {
        lock (earlier)
        {
            Passed = earlier.Passed;
            Skipped = earlier.Skipped;
            TestMillis = earlier.TestMillis;
            passedTests.UnionWith(earlier.passedTests.Where(u => !earlier.collided.ContainsKey(u)));
            skippedTests.UnionWith(earlier.skippedTests);
        }
    }

    /// <summary>Counts the collisions as the failures they still are, once running those tests again hasn't helped.
    /// </summary>
    public void CountCollisions()
    {
        lock (this)
        {
            foreach (var (uid, detail) in collided)
            {
                Fail(uid, detail);
            }
            collided.Clear();
        }
    }

    // Under the lock. Whether it is the run's first failure.
    private bool Fail(string uid, string? detail)
    {
        if (++Failed > 1)
        {
            return false;
        }

        FirstFailedUid = uid;
        FirstFailDetail = detail;
        return true;
    }

    /// <summary>The requested tests with at least one passing result, each counted once however many rows it
    /// has.</summary>
    public int PassedTests
    {
        get
        {
            lock (this)
            {
                return passedTests.Count;
            }
        }
    }

    /// <summary>The tests in <see cref="SkipCredit"/> that skipped in this run and never passed, each counted
    /// once: what makes up for a covering test that can never pass.</summary>
    public int CreditedSkips
    {
        get
        {
            lock (this)
            {
                return skippedTests.Count(u => !passedTests.Contains(u));
            }
        }
    }

    /// <summary>The requested tests this run accounts for, each at most once: passed, or a credited skip.</summary>
    public int AccountedTests => PassedTests + CreditedSkips;

    /// <summary>Splits a captured set of passed test uids by whether <paramref name="reached"/> names them.</summary>
    public static (int Reached, int Unreached) CountReach(
        IReadOnlyCollection<string> passed,
        IReadOnlySet<string> reached)
    {
        int inSet = passed.Count(reached.Contains);
        return (inSet, passed.Count - inSet);
    }

    /// <summary>The requested tests that passed, split by whether <paramref name="reached"/> names them: the tests the
    /// active mutant's own point ran in.</summary>
    public (int Reached, int Unreached) PassedReach(IReadOnlySet<string> reached)
    {
        lock (this)
        {
            return CountReach(passedTests, reached);
        }
    }

    /// <summary>Atomic snapshot of the run's verdict counters, first-failure fields, and passing-test identities,
    /// for a watchdog thread emitting an already-observed clean kill before exiting while sibling tests are still running.</summary>
    public (int Passed, int Failed, double TestMillis, string? FirstFailedUid, string? FirstFailDetail, int CreditedSkips, string[] PassedTestUids) Snapshot()
    {
        lock (this)
        {
            return (Passed, Failed, TestMillis, FirstFailedUid, FirstFailDetail,
                skippedTests.Count(u => !passedTests.Contains(u)), passedTests.ToArray());
        }
    }
    /// <summary>Test uid -> whether any of its results was a pass or a failure. Only the coverage pass sets it, and
    /// writes out the uids that never had one: the tests that skip themselves at run time. A mutant run
    /// leaves it null and records nothing.</summary>
    public Dictionary<string, bool>? Verdicts;
    /// <summary>Test uid -> its passing results. Only the coverage pass sets it, for a second pass over some of the tests
    /// to be compared with; a mutant run leaves it null and records nothing.</summary>
    public Dictionary<string, int>? PassesByTest;
    /// <summary>The time the framework says the tests took. Against the wall of a run, that's how much
    /// of it was the tests and how much the host.</summary>
    public double TestMillis;
    public readonly List<string> Failures = new();
    /// <summary>The uid of each failed result, up to <see cref="MaxFailedUids"/>: the second unmutated pass writes them
    /// out so the run can tell a leak confined to a class or two from one that spreads.</summary>
    public readonly List<string> FailedUids = new();
    public const int MaxFailedUids = 1000;
    /// <summary>The first failing result's test uid and detail — the test that scored the kill.
    /// Set before <see cref="OnFirstFailure"/> fires; later failures never replace them.</summary>
    public string? FirstFailedUid, FirstFailDetail;
    /// <summary>Test uid -> total execution milliseconds (for adaptive timeouts).</summary>
    public readonly Dictionary<string, double> CaseMillis = new();
    /// <summary>Invoked exactly once, on the first failed result. Set by mutant RUNs to bail
    /// early (one failure = killed); COVER leaves it null — the baseline must run everything.</summary>
    public Action? OnFirstFailure;
    /// <summary>Invoked on every failed result, with its uid and detail. The cold one-shot uses it to
    /// decide per failure whether the run is over.</summary>
    public Action<string, string?>? OnFailure;
    /// <summary>Invoked on every test result (with the case uid) — the RUN progress heartbeat
    /// and the watchdog's multi-row-theory window slide.</summary>
    public Action<string?>? OnResult;
    /// <summary>Test-case lifecycle hooks — feed the per-test overstay watchdog. Starting
    /// fires when a case begins executing, with its uid and display name; finished on any
    /// terminal state.</summary>
    public Action<string, string>? OnCaseStarting;
    public Action<string>? OnCaseFinished;

    /// <summary>A case has begun. Its name goes on as text any line or file can carry
    /// (<see cref="TestText.EscapeLoneSurrogates"/>): a name holds its arguments, and so whatever UTF-16 they do.</summary>
    public void CaseStarting(string uid, string displayName) => Starting(uid, displayName, null);

    private void Starting(string uid, string displayName, string? className)
    {
        SetUp?.Started(uid, className);
        OnCaseStarting?.Invoke(uid, TestText.EscapeLoneSurrogates(displayName));
    }

    /// <summary>The tests of this run that carried set-up their framework ran inside them, for a host whose framework
    /// does that (<see cref="ITestHost.SetUpInFirstTest"/>); null for any other.</summary>
    public SetUpCarriers? SetUp;

    /// <summary>Test uid -> the class its host says it belongs to, for the hosts that can say. Only the
    /// coverage pass sets it, and writes it out so the run can name the class to exclude for a test that dominates
    /// warm time; a mutant run leaves it null and records nothing.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string>? Classes;

    /// <summary><see cref="CaseStarting(string, string)"/> from a host that knows the case's class.</summary>
    public void CaseStarting(string uid, string displayName, string? className)
    {
        if (className is { Length: > 0 })
        {
            Classes?.TryAdd(uid, className);
        }

        Starting(uid, displayName, className);
    }

    public void CaseFinished(string uid)
    {
        SetUp?.Finished(uid);
        OnCaseFinished?.Invoke(uid);
    }

    public void Result(string uid, bool passed, double millis, string? failDetail)
    {
        // A message quotes the values it compared, as a name does its arguments (see CaseStarting).
        failDetail = failDetail is null
            ? null
            : TestText.EscapeLoneSurrogates(TestText.StripTerminalEscapes(failDetail));
        bool firstFailure = false, tolerated = false;
        lock (this)
        {
            if (passed)
            {
                Passed++;
                if (PassesByTest is not null)
                {
                    PassesByTest[uid] = PassesByTest.GetValueOrDefault(uid) + 1;
                }
            }
            else if (TolerateCollisions && Failed == 0 && Collisions.IsPort(failDetail)
                     && (collided.ContainsKey(uid) || collided.Count < MaxCollided))
            {
                collided[uid] = failDetail;
                tolerated = true;
            }
            else
            {
                firstFailure = Fail(uid, failDetail);
            }

            if (Verdicts is not null)
            {
                Verdicts[uid] = true;
            }

            if (passed && Requested?.Contains(uid) == true)
            {
                passedTests.Add(uid);
            }

            if (millis >= 0)
            {
                CaseMillis[uid] = CaseMillis.GetValueOrDefault(uid) + millis;
                TestMillis += millis;
            }

            if (failDetail is not null && Failures.Count < MaxFailures)
            {
                // One failure, one line: the .fail sidecar is read line by line, and each line names its test. Most
                // hosts flatten their message already; TUnit's comes raw.
                Failures.Add(failDetail.ReplaceLineEndings(" ¶ "));
            }

            if (!passed && FailedUids.Count < MaxFailedUids)
            {
                FailedUids.Add(uid);
            }
        }
        if (firstFailure)
        {
            OnFirstFailure?.Invoke();
        }
        if (!passed && !tolerated)
        {
            OnFailure?.Invoke(uid, failDetail);
        }

        OnResult?.Invoke(uid);
    }

    /// <summary>A result that is neither a pass nor a failure (skipped / not-run): keeps the
    /// timing and the heartbeat honest without touching the pass and fail counts, as every host
    /// treats skips. It is counted in <see cref="Skipped"/>.</summary>
    public void NonVerdict(string? uid, double millis)
    {
        lock (this)
        {
            Skipped++;
            if (uid is not null)
            {
                Verdicts?.TryAdd(uid, false);
                if (SkipCredit?.Contains(uid) == true && Requested?.Contains(uid) == true)
                {
                    skippedTests.Add(uid);
                }
            }

            if (uid is not null && millis >= 0)
            {
                CaseMillis[uid] = CaseMillis.GetValueOrDefault(uid) + millis;
                TestMillis += millis;
            }
        }
        OnResult?.Invoke(uid);
    }
}

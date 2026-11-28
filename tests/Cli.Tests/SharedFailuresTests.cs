using System.Collections.Concurrent;
using Mutato;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Kills that fail word for word alike (#647). A repeat is checked in a fresh worker when the earlier kill was in
/// another file or the same worker. The failure is trusted if the fresh worker agrees. If it doesn't, the failure is
/// re-decided wherever it turns up, including the kills already taken as read.
/// </summary>
public class SharedFailuresTests
{
    private const string Doc = "DocumentationTests.TestDocumentation";
    private const string Leaked = "hash-of-Expected-42069-Actual-Waiting";

    [Test]
    public async Task Repeats_in_one_file_across_workers_stand_as_read()
    {
        var f = new SharedFailures<int>();

        await Assert.That(f.Redecide(Doc, Leaked, 487, "Parser.Number.cs", worker: 1)).IsFalse();
        await Assert.That(f.Redecide(Doc, Leaked, 488, "Parser.Number.cs", worker: 2)).IsFalse();
    }

    [Test]
    public async Task A_repeat_in_another_file_is_redecided()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, Leaked, 487, "Parser.Number.cs", worker: 1);

        await Assert.That(f.Redecide(Doc, Leaked, 563, "Parser.OneOf.cs", worker: 2)).IsTrue();
    }

    [Test]
    public async Task A_repeat_in_the_same_worker_is_redecided_even_in_one_file()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, Leaked, 969, "PooledList.cs", worker: 3);

        await Assert.That(f.Redecide(Doc, Leaked, 1037, "PooledList.cs", worker: 3)).IsTrue();
    }

    [Test]
    public async Task A_fresh_worker_agreeing_vouches_for_the_failure()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, "same-message", 1, "A.cs", worker: 1);
        await Assert.That(f.Redecide(Doc, "same-message", 2, "B.cs", worker: 2)).IsTrue();

        f.Vouch(Doc, "same-message");

        await Assert.That(f.Redecide(Doc, "same-message", 3, "C.cs", worker: 1)).IsFalse();
        // Another failure's pass takes nothing of this one's back.
        await Assert.That(f.Overturned(Doc, "another-message")).IsEmpty();
    }

    [Test]
    public async Task A_fresh_pass_makes_the_failure_suspect_and_hands_back_what_was_taken_as_read()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, Leaked, 487, "Parser.Number.cs", worker: 1);
        f.Redecide(Doc, Leaked, 488, "Parser.Number.cs", worker: 2);

        await Assert.That(f.Redecide(Doc, Leaked, 1032, "PooledList.cs", worker: 3)).IsTrue();
        await Assert.That(f.Overturned(Doc, Leaked)).IsEquivalentTo([487, 488]);
        await Assert.That(f.IsSuspect(Doc, Leaked)).IsTrue();
        await Assert.That(f.IsSuspect(Doc, "another-message")).IsFalse();

        // From now on every kill with it is re-decided, and each is handed back once only.
        await Assert.That(f.Redecide(Doc, Leaked, 489, "Parser.Number.cs", worker: 5)).IsTrue();
        await Assert.That(f.Overturned(Doc, Leaked)).IsEmpty();
        // A later fresh kill with it doesn't clear it: one fresh pass is enough to doubt the rest.
        f.Vouch(Doc, Leaked);
        await Assert.That(f.Redecide(Doc, Leaked, 563, "Parser.OneOf.cs", worker: 6)).IsTrue();
    }

    [Test]
    public async Task A_failure_a_fresh_reading_produced_is_trusted_from_the_start()
    {
        var f = new SharedFailures<int>();
        f.Vouch(Doc, "same-message");

        await Assert.That(f.Redecide(Doc, "same-message", 1, "A.cs", worker: 1)).IsFalse();
        await Assert.That(f.Redecide(Doc, "same-message", 2, "B.cs", worker: 1)).IsFalse();
    }

    [Test]
    public async Task Another_test_or_message_is_another_failure()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, Leaked, 1, "A.cs", worker: 1);

        await Assert.That(f.Redecide("OtherTest", Leaked, 2, "B.cs", worker: 1)).IsFalse();
        await Assert.That(f.Redecide(Doc, "another-message", 3, "B.cs", worker: 1)).IsFalse();
    }

    /// <summary>Two lanes check the same failure at once: one fresh reading repeats it, the other passes. The pass
    /// still hands back every kill taken as read, before the vouch and after it.</summary>
    [Test]
    public async Task A_pass_after_a_vouch_still_hands_back_every_kill_taken_as_read()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, Leaked, 487, "Parser.Number.cs", worker: 1);
        await Assert.That(f.Redecide(Doc, Leaked, 563, "Parser.OneOf.cs", worker: 2)).IsTrue();
        await Assert.That(f.Redecide(Doc, Leaked, 837, "ParserExtensions.cs", worker: 3)).IsTrue();

        f.Vouch(Doc, Leaked); // 563's fresh reading repeated it
        await Assert.That(f.Redecide(Doc, Leaked, 1032, "PooledList.cs", worker: 4)).IsFalse();

        // 837's fresh reading passed.
        await Assert.That(f.Overturned(Doc, Leaked)).IsEquivalentTo([487, 1032]);
        await Assert.That(f.Redecide(Doc, Leaked, 1037, "PooledList.cs", worker: 5)).IsTrue();
    }

    /// <summary>An abort after the suspects are found and before their recheck: each is withdrawn all the same, so
    /// none keeps a Killed its failure has put in doubt, and no recheck is to start.</summary>
    [Test]
    public async Task An_abort_before_the_recheck_still_leaves_the_suspects_unscored()
    {
        var ledger = new VerdictLedger();
        ledger.Record(487, MutantStatus.Killed);
        ledger.Record(1032, MutantStatus.Killed);
        ledger.Record(9, MutantStatus.Killed);
        var snapshotKills = new ConcurrentDictionary<int, string> { [487] = "487 on Doc.received.txt", [9] = "9 on X" };
        var withdrawn = new ConcurrentBag<string>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var go = SharedFailureRecheck.Withdraw([487, 1032], ledger, snapshotKills, withdrawn, cts.Token);

        await Assert.That(go).IsFalse();
        await Assert.That(ledger.StatusOf(487)).IsEqualTo(MutantStatus.Pending);
        await Assert.That(ledger.StatusOf(1032)).IsEqualTo(MutantStatus.Pending);
        await Assert.That(ledger.StatusOf(9)).IsEqualTo(MutantStatus.Killed);
        // The withdrawn kill's snapshot reading is kept for what it saw, no longer as a kill.
        await Assert.That(snapshotKills.Keys).IsEquivalentTo([9]);
        await Assert.That(withdrawn).IsEquivalentTo(["487 on Doc.received.txt"]);
        await Assert.That(SharedFailureRecheck.Withdraw([], ledger, snapshotKills, withdrawn, CancellationToken.None))
            .IsTrue();
    }

    /// <summary>After <see cref="SharedFailures{T}.StopAfter"/> checks with none overturned, new failures stand as read:
    /// on VSTest suites every one checked was the mutants' own, at 30–50% of the run.</summary>
    [Test]
    public async Task It_stops_checking_new_failures_after_forty_checks_with_none_overturned()
    {
        var f = new SharedFailures<int>();
        for (var i = 0; i < SharedFailures<int>.StopAfter; i++)
        {
            f.Redecide(Doc, $"message {i}", 2 * i, "A.cs", worker: 1);
            await Assert.That(f.Redecide(Doc, $"message {i}", 2 * i + 1, "B.cs", worker: 2)).IsTrue();
            f.Vouch(Doc, $"message {i}");
        }

        await Assert.That(f.Stopped).IsTrue();
        f.Redecide(Doc, "late", 1000, "A.cs", worker: 1);
        await Assert.That(f.Redecide(Doc, "late", 1001, "B.cs", worker: 2)).IsFalse();
    }

    /// <summary>One overturn keeps it checking, and a failure already suspect is re-decided whatever the count.</summary>
    [Test]
    public async Task An_overturn_keeps_it_checking_and_a_suspect_failure_is_always_redecided()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, Leaked, 1, "A.cs", worker: 1);
        f.Redecide(Doc, Leaked, 2, "B.cs", worker: 2);
        f.Overturned(Doc, Leaked);
        for (var i = 0; i < SharedFailures<int>.StopAfter; i++)
        {
            f.Redecide(Doc, $"message {i}", 10 + 2 * i, "A.cs", worker: 1);
            f.Redecide(Doc, $"message {i}", 11 + 2 * i, "B.cs", worker: 2);
        }

        await Assert.That(f.Stopped).IsFalse();
        await Assert.That(f.Redecide(Doc, Leaked, 500, "C.cs", worker: 7)).IsTrue();
    }

    [Test]
    [Arguments("mtp", null, true)]
    [Arguments("mtp-isolated", null, true)]
    [Arguments("mtp-inproc", null, true)]
    [Arguments("xunit", null, false)]
    [Arguments("vstest", null, false)]
    [Arguments("tunit-direct", null, false)]
    [Arguments("tunit-runner", null, false)]
    [Arguments("mtp", "0", false)]
    [Arguments("vstest", "1", true)]
    public async Task It_runs_on_the_mtp_hosts_unless_the_switch_says_otherwise(string host, string? env, bool on)
    {
        await Assert.That(SharedFailureRecheck.OnFor(host, env)).IsEqualTo(on);
    }

    /// <summary>On an abort no fresh worker starts: a kill with a suspect failure is to be withdrawn, and any other is
    /// kept, so a fresh reading of its failure still running on another lane that passes later hands it back.</summary>
    [Test]
    public async Task On_an_abort_a_kill_is_withdrawn_if_suspect_and_otherwise_kept_for_a_later_pass()
    {
        var f = new SharedFailures<int>();
        f.Redecide(Doc, Leaked, 487, "Parser.Number.cs", worker: 1);
        await Assert.That(f.Redecide(Doc, Leaked, 563, "Parser.OneOf.cs", worker: 2)).IsTrue(); // in flight

        await Assert.That(f.TakeOnAbort(Doc, Leaked, 837, "ParserExtensions.cs", worker: 3)).IsFalse();
        await Assert.That(f.Overturned(Doc, Leaked)).IsEquivalentTo([487, 837]); // 563's fresh reading passed

        await Assert.That(f.TakeOnAbort(Doc, Leaked, 1032, "PooledList.cs", worker: 4)).IsTrue();
    }
}

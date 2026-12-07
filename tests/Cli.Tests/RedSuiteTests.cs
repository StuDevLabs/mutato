using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// #856: on akka.net a run of 40 found suites aborted after 45 minutes, in the coverage pass of suite 5, on one
/// network-timing test, and kept nothing. A found suite whose baseline is red is now left out with a line, as #823 leaves
/// out one it can rule out before building, and the run goes on; it stops only when no suite is left, or when the user
/// named the suites. And each target's "instrumentation kept …" warning is said once, not once per suite build (47
/// copies on akka).
/// </summary>
public class RedSuiteTests
{
    private static readonly BaselineFailures.FailedTest AkkaFailure = new(
        "Akka.Remote.Tests.Transport.DotNettyTransportShutdownSpec.DotNettyTcpTransport_should_cleanly_terminate_endpoints_upon_failed_outbound_connection",
        "Akka.Remote.Tests.Transport.DotNettyTransportShutdownSpec");

    [Test]
    public async Task Only_a_found_suite_of_several_is_left_out_for_a_red_baseline()
    {
        await Assert.That(Orchestrator.LeavesOutRed(count: 40, suitesFound: true)).IsTrue();
        // Named with --test-project: the user asked for that suite, and its red baseline stops the run as before.
        await Assert.That(Orchestrator.LeavesOutRed(count: 40, suitesFound: false)).IsFalse();
        // The only suite: nothing would be left to score.
        await Assert.That(Orchestrator.LeavesOutRed(count: 1, suitesFound: true)).IsFalse();
    }

    [Test]
    public async Task A_red_suite_left_out_is_said_in_one_line_naming_its_failing_tests()
    {
        var line = Orchestrator.RedLeftOutLine("Akka.Remote.Tests", failedCount: 1, [AkkaFailure]);

        await Assert.That(line).DoesNotContain(Environment.NewLine);
        await Assert.That(line).StartsWith("  ! Akka.Remote.Tests left out: its baseline is red, 1 failing test (");
        await Assert.That(line).Contains(
            "DotNettyTransportShutdownSpec.DotNettyTcpTransport_should_cleanly_terminate_endpoints_upon_failed_outbound_connection");
        await Assert.That(line).Contains(
            "--exclude-test-class Akka.Remote.Tests.Transport.DotNettyTransportShutdownSpec keeps the suite in the run if it has other tests");
        await Assert.That(line).EndsWith(
            "Discovery found it; a suite named with --test-project stops the run instead");

        // TUnit names a test by its method alone: the class's own name leads it.
        await Assert.That(Orchestrator.RedLeftOutLine("Lib.Red.Tests", failedCount: 1,
                [new("Always_fails", "Lib.Red.Tests.RedTests")]))
            .Contains(
                "1 failing test (RedTests.Always_fails); --exclude-test-class Lib.Red.Tests.RedTests keeps the suite in the run if it has other tests");
    }

    [Test]
    public async Task Many_failures_name_the_first_few_and_count_the_rest()
    {
        var line = Orchestrator.RedLeftOutLine("Db.Tests", failedCount: 11_177,
        [
            new("Db.Tests.OrderFixture.Saves(id: 1)", "Db.Tests.OrderFixture"),
            new("Db.Tests.OrderFixture.Saves(id: 2)", "Db.Tests.OrderFixture"),
            new("Db.Tests.OrderFixture.Loads", "Db.Tests.OrderFixture"),
            new("Db.Tests.CustomerFixture.Loads", "Db.Tests.CustomerFixture"),
            new("[Integration] Server.start", null),
        ]);

        // A test's cases are one name; the rest are counted.
        await Assert.That(line).Contains("11,177 failing tests (OrderFixture.Saves, OrderFixture.Loads, "
            + "CustomerFixture.Loads, and 11,173 more)");
        // Two classes: no one class to name.
        await Assert.That(line).Contains(
            "--exclude-test-class <class> keeps the suite in the run if it has other tests");

        // No failure file to read: the count alone.
        await Assert.That(Orchestrator.RedLeftOutLine("Db.Tests", failedCount: 2, []))
            .Contains("left out: its baseline is red, 2 failing tests; --exclude-test-class <class>");
        // One class among the failures the worker listed, but not every failure listed: no one class to name either.
        await Assert.That(Orchestrator.RedLeftOutLine("Akka.Remote.Tests", failedCount: 2, [AkkaFailure]))
            .Contains("2 failing tests (DotNettyTransportShutdownSpec.DotNettyTcpTransport_should_cleanly_terminate_"
                + "endpoints_upon_failed_outbound_connection, and 1 more); --exclude-test-class <class>");
    }

    [Test]
    public async Task A_target_only_left_out_suites_reach_goes_with_them()
    {
        // Suites: 0 reaches targets 0 and 1, 1 reaches 1, 2 reaches 2. Suite 2 is red: target 2 has no other.
        IReadOnlyList<IReadOnlyList<int>> reach = [[0, 1], [1], [2]];

        await Assert.That(Orchestrator.TargetsLeftWith(reach, left: new HashSet<int> { 2 }, tookPart: [0, 1]))
            .IsEquivalentTo([2]);
        // Suite 1 is red: target 1 is still reached by suite 0.
        await Assert.That(Orchestrator.TargetsLeftWith(reach, left: new HashSet<int> { 1 }, tookPart: [0, 2]))
            .IsEmpty();
        // A suite the selection passed by takes no part either: a target only it and a red suite reach goes too.
        await Assert.That(Orchestrator.TargetsLeftWith(reach, left: new HashSet<int> { 1 }, tookPart: [2]))
            .IsEquivalentTo([1]);
        // A target no red suite reaches is the selection's to answer for (NoCoverage), not left out here.
        await Assert.That(Orchestrator.TargetsLeftWith(reach, left: new HashSet<int> { 2 }, tookPart: [1]))
            .IsEquivalentTo([2]);
    }

    [Test]
    public async Task The_report_says_which_suites_were_left_out()
    {
        var scan = new FirstTouchScan(new BaselineOutcomeView(Passed: 10, Recheck: null, RecheckFile: null),
            pass1: new(), warm: [], cold: [], workers: 1, coldRunMs: 0);

        await Assert.That(TrustNotes.For(null, scan, leftOut: [])).IsEmpty();
        var note = TrustNotes.For(null, scan,
            leftOut: ["Akka.Remote.Tests (1 failing test)", "Akka.Cluster.Tests (3 failing tests)"]).Single();
        await Assert.That(note).StartsWith(
            "2 suites were left out of this run, their baselines red: Akka.Remote.Tests (1 failing test), "
            + "Akka.Cluster.Tests (3 failing tests).");
    }

    [Test]
    public async Task Each_targets_recovery_warning_is_said_once_per_run()
    {
        var rec = new InstrumentationRecovery("ok", "", 9_632, 9_464,
        [
            new RecoveryFile("/akka/src/core/Akka.Streams/Implementation/StreamRef/SourceRefImpl.cs", 89, 0,
                [new RecoveryLoss("backstop", 89, true, "SourceRefImpl.cs(239,122): error CS0103: …")]),
            new RecoveryFile("/akka/src/core/Akka.Streams/Dsl/Hub.cs", 328, 249,
                [new RecoveryLoss("backstop", 79, false, "Hub.cs(1809,81): error CS9135: …")]),
        ]);
        var said = new HashSet<string>();

        var first = BuildTooling.UnsaidRecoveryLines(rec, "/akka/obj/Akka.Streams/mutants.json", said);
        await Assert.That(first).IsNotEmpty();
        await Assert.That(first[0]).Contains("instrumentation kept 9,464 of 9,632");
        // The next suite's build reads the same record for the same target: nothing to say again.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec, "/akka/obj/Akka.Streams/mutants.json", said)).IsEmpty();
        // Another target's record is its own.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec, "/akka/obj/Akka.Remote/mutants.json", said))
            .IsNotEmpty();
        // A record that changed (the target recompiled differently) is said again.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec with { Kept = 9_463 },
            "/akka/obj/Akka.Streams/mutants.json", said)).IsNotEmpty();
        // No set (a lone build): said every time, as before.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec, "/akka/obj/Akka.Streams/mutants.json", null))
            .IsNotEmpty();
    }
}

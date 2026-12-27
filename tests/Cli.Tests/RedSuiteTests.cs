using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A red baseline stops the run, found suite or named (the user fixes it or does something explicit about it, mutato
/// never carries on for them), and the failure names the failing tests and the user's explicit choices last. Each
/// target's "instrumentation kept …" warning is said once, not once per suite build.
/// </summary>
public class RedSuiteTests
{
    private static readonly BaselineFailures.FailedTest AkkaFailure = new(
        "Akka.Remote.Tests.Transport.DotNettyTransportShutdownSpec.DotNettyTcpTransport_should_cleanly_terminate_endpoints_upon_failed_outbound_connection",
        "Akka.Remote.Tests.Transport.DotNettyTransportShutdownSpec");

    [Test]
    public async Task A_red_baseline_names_its_failing_tests_and_the_users_choices()
    {
        var lines = SuiteBaseline.RedChoices("Akka.Remote.Tests", failedCount: 1, [AkkaFailure], several: true);

        await Assert.That(lines).IsEquivalentTo(new[]
        {
            "failing in Akka.Remote.Tests: DotNettyTransportShutdownSpec.DotNettyTcpTransport_should_cleanly_terminate_"
            + "endpoints_upon_failed_outbound_connection",
            "the run stops on a red baseline. To go on, choose one and rerun (--baseline-only re-checks without mutating):",
            "  - fix the failing test",
            "  - leave them out: --exclude-test-class Akka.Remote.Tests.Transport.DotNettyTransportShutdownSpec",
            "  - leave Akka.Remote.Tests out: name the suites to run with --test-project",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_lone_suite_has_no_other_suites_to_name()
    {
        // TUnit names a test by its method alone: the class's own name leads it.
        var lines = SuiteBaseline.RedChoices("Lib.Red.Tests", failedCount: 1,
            [new("Always_fails", "Lib.Red.Tests.RedTests")], several: false);

        await Assert.That(lines[0]).IsEqualTo("failing in Lib.Red.Tests: RedTests.Always_fails");
        await Assert.That(lines).Contains("  - leave them out: --exclude-test-class Lib.Red.Tests.RedTests");
        await Assert.That(lines.Any(l => l.Contains("--test-project"))).IsFalse();
    }

    [Test]
    public async Task Failing_tests_the_suite_holds_are_named_in_a_flag_to_paste()
    {
        TestMethod[] methods =
        [
            new("Lib.Tests.Outer+Inner", "Reads"), new("Lib.Tests.Outer+Inner", "Reads (fast)"),
            new("Lib.Tests.Generic`1", "Writes"),
        ];

        // xUnit names a test in full, with a row's arguments; TUnit and NUnit by its method alone.
        var lines = SuiteBaseline.RedChoices("Lib.Tests", failedCount: 4,
        [
            new("Lib.Tests.Outer+Inner.Reads(path: \"a.b\")", "Lib.Tests.Outer+Inner"),
            new("Reads(2)", "Lib.Tests.Outer+Inner"),
            new("Reads (fast)", "Lib.Tests.Outer+Inner"),
            new("Writes", "Lib.Tests.Generic`1"),
        ], several: false, methods: methods);

        await Assert.That(lines).Contains("  - leave just those tests out, every row of each: --exclude-test "
            + "'Lib.Tests.Outer.Inner.Reads,Lib.Tests.Outer.Inner.Reads (fast),Lib.Tests.Generic.Writes'");
    }

    [Test]
    [Arguments("Reads a date from the header", "Lib.Tests.ParserTests", 1)] // a display name, no method
    [Arguments("Reads", null, 1)]
    [Arguments("a*b", "Lib.Tests.ParserTests", 1)] // the flag would read the * as a wildcard
    [Arguments("Reads", "Lib.Tests.ParserTests", 2)] // one failure named of two
    public async Task No_flag_is_offered_for_a_test_whose_name_is_not_certain(string name, string? cls, int count)
    {
        var lines = SuiteBaseline.RedChoices("Lib.Tests", count, [new(name, cls)], several: false,
            methods: [new("Lib.Tests.ParserTests", "Reads"), new("Lib.Tests.ParserTests", "a*b")]);

        await Assert.That(lines.Any(l => l.Contains("--exclude-test "))).IsFalse();
    }

    [Test]
    public async Task Many_failures_name_the_first_few_and_the_classes_they_are_in()
    {
        var lines = SuiteBaseline.RedChoices("Db.Tests", failedCount: 11_177,
        [
            new("Db.Tests.OrderFixture.Saves(id: 1)", "Db.Tests.OrderFixture"),
            new("Db.Tests.OrderFixture.Saves(id: 2)", "Db.Tests.OrderFixture"),
            new("Db.Tests.OrderFixture.Loads", "Db.Tests.OrderFixture"),
            new("Db.Tests.CustomerFixture.Loads", "Db.Tests.CustomerFixture"),
            new("[Integration] Server.start", null),
        ], several: true);

        // A test's cases are one name; the rest are counted.
        await Assert.That(lines[0]).IsEqualTo(
            "failing in Db.Tests: OrderFixture.Saves, OrderFixture.Loads, CustomerFixture.Loads, and 11,173 more");
        await Assert.That(lines).Contains("  - fix the failing tests");
        await Assert.That(lines).Contains("  - leave them out: --exclude-test-class <class> for each class they are in "
            + "(Db.Tests.OrderFixture, Db.Tests.CustomerFixture)");
    }

    [Test]
    public async Task One_class_among_a_partial_list_is_not_named_as_the_only_one()
    {
        // The worker listed one failure of two: the other may be in another class.
        var lines = SuiteBaseline.RedChoices("Akka.Remote.Tests", failedCount: 2, [AkkaFailure], several: true);
        await Assert.That(lines[0]).EndsWith(", and 1 more");
        await Assert.That(lines).Contains("  - leave them out: --exclude-test-class <class> for each class they are in "
            + "(Akka.Remote.Tests.Transport.DotNettyTransportShutdownSpec)");

        // No failure list to read: no names, the choices all the same.
        var bare = SuiteBaseline.RedChoices("Db.Tests", failedCount: 2, [], several: false);
        await Assert.That(bare[0]).StartsWith("the run stops on a red baseline.");
        await Assert.That(bare).Contains("  - leave them out: --exclude-test-class <class> for each class they are in");
    }

    [Test]
    public async Task A_suite_that_ran_precompiled_code_names_running_without_it()
    {
        // ReadyToRun code can keep an allocation the JIT folds away, so a test counting allocations fails only on it.
        var lines = SuiteBaseline.RedChoices("Lib.Tests", failedCount: 1,
            [new("TouchAllocatesNothing", "HolderTests")], several: true, precompiled: true);

        await Assert.That(lines).IsEquivalentTo(new[]
        {
            "failing in Lib.Tests: HolderTests.TouchAllocatesNothing",
            "the run stops on a red baseline. To go on, choose one and rerun (--baseline-only re-checks without mutating):",
            "  - fix the failing test",
            "  - leave them out: --exclude-test-class HolderTests",
            "  - run without precompiled code: --no-precompile",
            "  - leave Lib.Tests out: name the suites to run with --test-project",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Precompile.RedBaselineHint(24)).IsEqualTo(
            "precompiled: 24 assemblies of this suite ran as ReadyToRun code, which doesn't always behave as the JIT's "
            + "does (it can keep a box or an allocation the JIT folds away): if `dotnet test` passes, try --no-precompile.");
        await Assert.That(Precompile.RedBaselineHint(1)).StartsWith("precompiled: 1 assembly of this suite ");

        // Precompiling off, or nothing it made native: nothing to blame on it.
        await Assert.That(Precompile.RedBaselineHint(0)).IsNull();
        var unprecompiled = SuiteBaseline.RedChoices("Lib.Tests", failedCount: 1,
            [new("TouchAllocatesNothing", "HolderTests")], several: false);
        await Assert.That(unprecompiled.Any(l => l.Contains("--no-precompile"))).IsFalse();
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
        const string streams = "/akka/src/core/Akka.Streams/Akka.Streams.csproj";

        // Keyed by the target, not its catalog: --shared-output gives each build its own temp catalog.
        var first = BuildTooling.UnsaidRecoveryLines(rec, streams, "net8.0", said);
        await Assert.That(first).IsNotEmpty();
        await Assert.That(first[0]).Contains("instrumentation kept 9,464 of 9,632");
        // The next suite's build reads the same record for the same target: nothing to say again.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec, streams, "net8.0", said)).IsEmpty();
        // Another target, or the same one for another framework, has its own record.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec, "/akka/src/core/Akka.Remote/Akka.Remote.csproj",
            "net8.0", said)).IsNotEmpty();
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec, streams, "net48", said)).IsNotEmpty();
        // A record that changed (the target recompiled differently) is said again.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec with { Kept = 9_463 }, streams, "net8.0", said))
            .IsNotEmpty();
        // No set (a lone build): said every time, as before.
        await Assert.That(BuildTooling.UnsaidRecoveryLines(rec, streams, "net8.0", null)).IsNotEmpty();
    }
}

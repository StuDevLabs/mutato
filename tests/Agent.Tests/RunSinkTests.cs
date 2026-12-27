using Mutato.Cli;

namespace Agent.Tests;

public class RunSinkTests
{
    [Test]
    public async Task A_multi_line_failure_is_kept_as_one_line_naming_its_test()
    {
        // TUnit hands its message over raw; the .fail sidecar is read line by line, so a later line of the message
        // would name no test.
        var sink = new RunSink();
        sink.Result(
            "uid",
            passed: false,
            1,
            "App.Tests.Scan.M — Assert failed\nMutato.MutantContext.X -> System.Type.GetType\r\nmore");

        await Assert.That(sink.Failures).HasSingleItem();
        await Assert.That(sink.Failures[0])
            .IsEqualTo("App.Tests.Scan.M — Assert failed ¶ Mutato.MutantContext.X -> System.Type.GetType ¶ more");
    }

    [Test]
    public async Task A_lone_surrogate_in_a_name_or_a_message_goes_on_escaped()
    {
        // Every host's names and messages come in here, and everything the worker writes reads them from here.
        string? started = null;
        string? failed = null;
        var sink = new RunSink
        {
            OnCaseStarting = (_, name) => started = name,
            OnFailure = (_, detail) => failed = detail,
        };

        sink.CaseStarting("uid", "Length(\uD800)", "T.TextTests");
        sink.Result("uid", passed: false, 1, "Expected \uD800 but found \uDC00");

        await Assert.That(started).IsEqualTo(@"Length(\uD800)");
        await Assert.That(failed).IsEqualTo(@"Expected \uD800 but found \uDC00");
        await Assert.That(sink.FirstFailDetail).IsEqualTo(@"Expected \uD800 but found \uDC00");
        await Assert.That(sink.Failures).IsEquivalentTo(new[] { @"Expected \uD800 but found \uDC00" });
    }

    [Test]
    public async Task A_failure_message_goes_on_without_the_colours_a_tool_wrote_in_it()
    {
        // A test that shells out quotes the tool's output, which was coloured for a terminal.
        string? failed = null;
        var sink = new RunSink { OnFailure = (_, detail) => failed = detail };

        sink.Result(
            "uid",
            passed: false,
            1,
            "T.Compiles — failed: \n\e[41m\e[37m This is not tsc \e[0m\nUse \e[1mnpm\e[0m");

        const string plain = "T.Compiles — failed: \n This is not tsc \nUse npm";
        await Assert.That(failed).IsEqualTo(plain);
        await Assert.That(sink.FirstFailDetail).IsEqualTo(plain);
        await Assert.That(sink.Failures).IsEquivalentTo(new[] { plain.Replace("\n", " ¶ ") });
    }

    [Test]
    public async Task Only_so_many_tests_may_find_their_port_taken_before_one_counts()
    {
        var bailed = 0;
        var sink = new RunSink { TolerateCollisions = true, OnFirstFailure = () => bailed++ };
        for (var i = 0; i < RunSink.MaxCollided; i++)
        {
            sink.Result("T" + i, passed: false, 1.0, "address already in use");
            sink.Result("T" + i, passed: false, 1.0, "address already in use"); // another row of the same test
        }
        await Assert.That((sink.Failed, sink.HasCollided, bailed)).IsEqualTo((0, true, 0));

        sink.Result("last", passed: false, 1.0, "address already in use");

        await Assert.That((sink.Failed, sink.FirstFailedUid, bailed)).IsEqualTo((1, "last", 1));
    }

    [Test]
    public async Task A_collision_counts_at_once_unless_the_run_tolerates_it()
    {
        var sink = new RunSink();
        sink.Result("T", passed: false, 1.0, "address already in use");

        await Assert.That((sink.Failed, sink.HasCollided)).IsEqualTo((1, false));
    }

    // Two rows of one test: the one that passed must not answer for the one that collided.
    [Test]
    public async Task A_run_that_continues_another_keeps_its_passes_but_not_the_tests_that_collided()
    {
        var requested = new HashSet<string> { "A", "B" };
        var first = new RunSink { TolerateCollisions = true, Requested = requested };
        first.Result("A", passed: true, 1.0, null);
        first.Result("A", passed: false, 1.0, "address already in use");
        first.Result("B", passed: true, 1.0, null);
        await Assert.That(first.Unanswered(requested)).IsEquivalentTo(["A"]);

        var second = new RunSink { Requested = requested };
        second.Continue(first);
        await Assert.That(second.AccountedTests).IsEqualTo(1);
        second.Result("A", passed: true, 1.0, null);

        await Assert.That((second.AccountedTests, second.TestMillis)).IsEqualTo((2, 4.0));
    }
}

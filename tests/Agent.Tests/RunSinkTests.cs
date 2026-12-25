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
}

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
}

using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// A red baseline whose failure names mutato's injected runtime (#826): csc-mutato and fsc-mutato compile
/// <c>Mutato.MutantContext</c> into the code under test, so a test that scans the library's own assembly (an AOT or
/// trimming guard reading its IL, a reflection or "no new types" check) finds mutato's code there. The failure alone
/// reads as the user's own regression; the hint says whose code the test found.
/// </summary>
public class InjectedCodeHintTests
{
    [Test]
    public async Task A_failure_naming_the_injected_runtime_says_the_test_inspected_the_instrumented_assembly()
    {
        // LocalStack's AOT guard, as the sweep's baseline reported it.
        var hint = Orchestrator.InjectedCodeHint([
            "Other.Tests.Flaky — Assert.Equal() Failure",
            "LocalStack.Client.Extensions.Tests.ReflectionFreeAssemblyTests.Libraries_Should_Call_Runtime_Reflection_Only_From_RequiresUnreferencedCode_Methods — "
            + "Mutato.MutantContext.ReserveIsCoreClrs -> System.Reflection.Assembly.GetType ¶ Mutato.MutantContext.ReserveIsCoreClrs -> System.Type.GetType",
        ]);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains(
            "LocalStack.Client.Extensions.Tests.ReflectionFreeAssemblyTests.Libraries_Should_Call_Runtime_Reflection_Only_From_RequiresUnreferencedCode_Methods");
        await Assert.That(hint).Contains("instrumented assembly");
        await Assert.That(hint).Contains("--exclude-test-class");
    }

    [Test]
    [Arguments("App.Tests.T.M — System.TypeInitializationException: The type initializer for 'Mutato.MutantContext' threw an exception.")]
    [Arguments("App.Tests.T.M — System.NullReferenceException ¶    at Mutato.MutantContext.GuardStack() ¶    at App.Parser.Parse()")]
    [Arguments("App.Tests.T.M — Mutato.MutationStackException: Mutation exceeded the stack budget")]
    public async Task A_failure_of_the_injected_runtime_itself_is_not_called_an_inspection(string failure)
    {
        // Its own code failing in the test is mutato's bug, not a scan that found it: keep the test, report the bug.
        var hint = Orchestrator.InjectedCodeHint([failure]);

        await Assert.That(hint).IsNotNull();
        await Assert.That(hint!).Contains("App.Tests.T.M failed in mutato's injected runtime");
        await Assert.That(hint).DoesNotContain("inspected");
        await Assert.That(hint).DoesNotContain("--exclude-test-class");
    }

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
        await Assert.That(Orchestrator.InjectedCodeHint(sink.Failures)!).StartsWith("App.Tests.Scan.M names");
    }

    [Test]
    [Arguments("App.Tests.Parser.Parses — Expected 3 but was 4")]
    // A namespace of the user's own that happens to start with Mutato, and mutato's host in a stack trace: neither is
    // the injected runtime.
    [Arguments("Mutato.Demo.Tests.T.M — Mutato.Demo.Calculator.Add returned 5")]
    [Arguments("App.Tests.T.M — boom ¶    at Mutato.VsTestDriver.Session.Run()")]
    public async Task Other_failures_get_no_hint(string failure)
    {
        await Assert.That(Orchestrator.InjectedCodeHint([failure])).IsNull();
    }
}

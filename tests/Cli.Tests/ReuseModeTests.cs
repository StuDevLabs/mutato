using Mutato.Cli.Setup;

namespace Cli.Tests;

/// <summary>A run reports only verdicts it observed unless asked to reuse them: the history's steady verdicts are
/// opt-in, and asking both ways takes the side that can't report a verdict the run didn't observe.</summary>
public class ReuseModeTests
{
    [Test]
    [Arguments(false, false, null, "Shortcuts")] // nothing said → every verdict observed, the history's shortcuts kept
    [Arguments(true, false, null, "Verdicts")] // --reuse
    [Arguments(false, false, true, "Verdicts")] // "reuse": true
    [Arguments(false, false, false, "None")] // "reuse": false
    [Arguments(false, true, null, "None")] // --no-reuse
    [Arguments(true, false, false, "Verdicts")] // --reuse beats "reuse": false
    [Arguments(false, true, true, "None")] // --no-reuse beats "reuse": true
    [Arguments(true, true, null, "None")] // --no-reuse beats --reuse
    public async Task Verdicts_are_reused_only_when_asked(bool reuse, bool noReuse, bool? config, string expected)
    {
        await Assert.That(RunPlan.ReuseModeOf(reuse, noReuse, config)).IsEqualTo(Enum.Parse<ReuseMode>(expected));
    }
}

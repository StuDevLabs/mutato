namespace Engine.Tests;

/// <summary>
/// Pins the diagnostic-message String carve-out: a string literal passed as the message
/// argument of an exception constructor, an ILogger.Log* call, or Debug.Assert carries
/// human-facing text no assertion inspects, so the String mutator must not offer it —
/// blanking it only manufactures survivors (Polly.Specs: 56 of 114 survivors were
/// exception-message strings). Guards.cs holds five such message literals (2 exception
/// ctors, imported + fully-qualified Debug.Assert, 1 LogInformation) plus two genuine-logic
/// strings ("positive"/"negative"); the carve-out must drop the five and keep the two, so
/// it can't be masking a wholesale String disable.
/// </summary>
public class DiagnosticMessageTests
{
    [Test]
    public async Task Message_strings_carved_out_but_logic_strings_still_mutate()
    {
        // No backstop: the rewriter must not OFFER the message-string mutants in the
        // first place — with the net up a regression would be silently pruned instead
        // of failing loudly here.
        var (_, report) = await Parity.Check("DiagnosticMessage",
            "DiagnosticMessage/DiagnosticMessage.csproj",
            "DiagnosticMessage.Tests/DiagnosticMessage.Tests.csproj",
            baselineOnly: false,
            env: new Dictionary<string, string> { ["CSC_MUT_NO_BACKSTOP"] = "1" });

        var rows = report!;
        var strings = rows.Where(m => m.Mutato == "String").ToList();
        var rendered = "\n" + Harness.RenderRows(rows);

        // Only the two genuine-logic strings survive as String mutants; the five message
        // literals (2 exception ctors, 2 Debug.Assert forms, 1 LogInformation) are carved out.
        await Assert.That(strings.Count).IsEqualTo(2).Because(
            "expected exactly 2 String mutants (\"positive\"/\"negative\"); a higher count means a " +
            $"diagnostic-message literal leaked past the carve-out, got:{rendered}");

        // ...and both are killed by their covering tests, proving the carve-out kept real
        // signal rather than disabling String mutation wholesale.
        await Assert.That(strings.All(m => m.Status == "Killed")).IsTrue().Because(
            $"expected both logic-string mutants Killed, got:{rendered}");
    }
}

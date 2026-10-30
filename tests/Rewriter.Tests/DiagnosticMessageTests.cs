namespace Rewriter.Tests;

/// <summary>
/// The diagnostic-message String carve-out: literals passed as the message argument of
/// an exception constructor, an ILogger.Log* call, or Debug.Assert are human-facing
/// text no assertion inspects — mutating them to "" only manufactures survivors, so
/// the String mutator must NOT offer them. A control string in real logic MUST still
/// mutate. (Real-world: Polly.Specs, 56 of 114 survivors were exception-message
/// strings.) Mirrors the ConfigureAwait carve-out. The contexts live in the carve-out
/// registry (CarveOuts.cs); CarveOutRegistryTests covers the rest of it.
/// </summary>
public class DiagnosticMessageTests
{
    private const string Source = """
        namespace DiagnosticMessage;

        using System;
        using System.Diagnostics;
        using Microsoft.Extensions.Logging;

        public sealed class Guards
        {
            private readonly ILogger _log;

            public Guards(ILogger log) => _log = log;

            public int Validate(int value, string name)
            {
                // (1) exception-ctor message, message-first: NO String mutant.
                if (name.Length == 0)
                {
                    throw new ArgumentException("Name must not be empty.", nameof(name));
                }

                // (2) exception-ctor message, paramName-first (nameof, then message): NO String mutant.
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "Value must be non-negative.");
                }

                // (3) Debug.Assert message, imported receiver: NO String mutant (nor any other: an invariant is carved whole).
                Debug.Assert(value >= 0, "value cannot be negative here");

                // (3b) Debug.Assert message, fully-qualified receiver: NO String mutant.
                System.Diagnostics.Debug.Assert(name.Length > 0, "name still empty after guard");

                // (4) ILogger.Log* message: NO String mutant.
                _log.LogInformation("validated value {Value}", value);

                return value;
            }

            // (5) CONTROL: a string literal in genuine return logic MUST still get its String mutant.
            public string Classify(int value) => value >= 0 ? "positive" : "negative";
        }
        """;

    [Test]
    public async Task Only_the_control_strings_in_real_logic_are_mutated()
    {
        var r = Snippets.Rewrite(Source);
        await Snippets.AssertMutatedCompiles(r);

        // Exactly the two Classify literals — every diagnostic-message literal is carved out.
        var strings = r.Catalog.Where(m => m.Category == "String").ToList();
        await Assert.That(strings.Count).IsEqualTo(2).Because(r.Dump());
        await Assert.That(strings.All(m => m.MethodName == "Classify")).IsTrue().Because(r.Dump());
        // The carve-out is about MESSAGES, not the whole statement: the guard conditions
        // around them still carry their mutants.
        await Assert.That(r.Catalog).Contains(m => m.MethodName == "Validate" && m.Category == "Comparison");
    }
}

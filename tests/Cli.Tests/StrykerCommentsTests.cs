using Mutato.Cli.Setup;

namespace Cli.Tests;

/// <summary>
/// `mutato init`'s count of `// Stryker disable` comments. The C# wrapper reads them as Stryker.NET does
/// (ADR 0004), so init only says how many there are.
/// </summary>
public class StrykerCommentsTests
{
    [Test]
    public async Task Each_disable_comment_counts_and_restores_and_prose_do_not()
    {
        var count = StrykerComments.Count(
            """
            public static class JobPool
            {
                // Stryker disable all : prefill is a tuning optimization, not behavior
                static JobPool() { }
                // Stryker restore all

                //stryker disable once Equality
                public static bool Full(int n) => n == 32; /* Stryker disable once all */

                // Stryker is what this repo used before
            }
            """);

        await Assert.That(count).IsEqualTo(3);
        await Assert.That(StrykerComments.Count("class C { }")).IsEqualTo(0);
        await Assert.That(StrykerComments.Count("""class C { string s = "// Stryker disable all"; }""")).IsEqualTo(0);
    }
}

using Microsoft.Extensions.Primitives;
using Xunit;

namespace OlderDependency.Xunit2Tests;

public class WordsTests
{
    // Fails when a version bump stops this suite deploying an older copy than its target asks for.
    [Fact]
    public void The_target_asks_for_a_newer_version_than_the_one_deployed()
    {
        var asked = typeof(Words).Assembly.GetReferencedAssemblies()
            .Single(a => a.Name == "Microsoft.Extensions.Primitives");
        Assert.True(asked.Version > typeof(StringSegment).Assembly.GetName().Version);
    }

    [Fact]
    public void Padded_length_is_pinned() => Assert.Equal(4, Words.PaddedLength("abc"));

    [Fact]
    public void Seed_is_only_loosely_covered() => Assert.True(Seeds.Seed != 0);
}

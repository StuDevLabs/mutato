using Microsoft.Extensions.Primitives;
using NUnit.Framework;

namespace OlderDependency.NUnitTests;

public class WordsTests
{
    // Fails when a version bump stops this suite deploying an older copy than its target asks for.
    [Test]
    public void The_target_asks_for_a_newer_version_than_the_one_deployed()
    {
        var asked = typeof(Words).Assembly.GetReferencedAssemblies()
            .Single(a => a.Name == "Microsoft.Extensions.Primitives");
        Assert.That(asked.Version > typeof(StringSegment).Assembly.GetName().Version);
    }

    [Test]
    public void Padded_length_is_pinned() => Assert.That(Words.PaddedLength("abc"), Is.EqualTo(4));

    [Test]
    public void Seed_is_only_loosely_covered() => Assert.That(Seeds.Seed != 0);
}

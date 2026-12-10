namespace TUnitLoneSurrogate.Tests;

// A string argument that holds a lone surrogate puts one in the test's display name, which no UTF-8 can carry.
public class TextTests
{
    [Test]
    [Arguments("abc")]
    [Arguments("\uD800")]
    public async Task Length_counts_chars(string value)
    {
        await Assert.That(Text.Length(value)).IsEqualTo(value.Length);
    }
}

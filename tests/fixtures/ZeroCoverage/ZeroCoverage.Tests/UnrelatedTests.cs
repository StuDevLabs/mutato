namespace ZeroCoverage.Tests;

// Green, and never calls into ZeroCoverage: the coverage pass records no mutant at all (#821).
public class UnrelatedTests
{
    [Fact]
    public void Strings_concatenate() => Assert.Equal("ab", "a" + "b");

    [Fact]
    public void Lists_count() => Assert.Equal(2, new List<int> { 1, 2 }.Count);
}

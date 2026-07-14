using Xunit;
using VsTestOnly;

namespace VsTestOnly.NoRunner.Tests;

public class NoRunnerTests
{
    [Fact]
    public void Adds() => Assert.Equal(3, Calc.Add(1, 2));
}

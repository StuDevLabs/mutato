using Xunit;
using static VerifyXunit.Verifier;
using VerifyRerun;

namespace VerifyRerun.AssertOnly.Tests;

public class SnapshotTests
{
    [Fact] public Task Describe() => Verify(Shapes.Describe(50));

    [Fact] public Task Clamp() => Verify(Shapes.Clamp(5));

    [Fact] public Task Greet() => Verify(Shapes.Greet("World"));
}

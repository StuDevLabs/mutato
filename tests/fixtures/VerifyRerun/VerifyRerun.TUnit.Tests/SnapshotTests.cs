using static VerifyTUnit.Verifier;
using VerifyRerun;

namespace VerifyRerun.TUnit.Tests;

public class SnapshotTests
{
    [Test] public Task Describe() => Verify(Shapes.Describe(50));

    [Test] public Task Clamp() => Verify(Shapes.Clamp(5));

    [Test] public Task Greet() => Verify(Shapes.Greet("World"));
}

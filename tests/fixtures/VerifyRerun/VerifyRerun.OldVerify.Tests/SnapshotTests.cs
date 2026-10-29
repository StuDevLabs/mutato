using Xunit;
using VerifyTests;
using VerifyRerun;

namespace VerifyRerun.OldVerify.Tests;

public class SnapshotTests
{
    [Fact] public void Describe() => VerifierSettings.Check(Shapes.Describe(50), "big");

    [Fact] public void Clamp() => VerifierSettings.Check(Shapes.Clamp(5), 5);

    [Fact] public void Greet() => VerifierSettings.Check(Shapes.Greet("World"), "Hello, World");
}

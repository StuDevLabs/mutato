using System.Runtime.CompilerServices;
using VerifyRerun;
using VerifyTests;
using Xunit;
using static VerifyXunit.Verifier;

namespace VerifyRerun.AutoVerify.Tests;

// Each test accepts a changed snapshot, in one of the ways a suite can ask Verify to.
public class SnapshotTests
{
    [Fact] public Task Describe() => Verify(Shapes.Describe(50)).AutoVerify();

    [Fact] public Task Clamp() => Verify(Shapes.Clamp(5)).AutoVerify(includeBuildServer: false);

    [Fact] public Task Greet() => Verify(Shapes.Greet("World")).AutoVerify(_ => true);
}

internal static class GlobalAutoVerify
{
    [ModuleInitializer]
    public static void Init()
    {
        if (Environment.GetEnvironmentVariable("VERIFYRERUN_GLOBAL") == "1")
        {
            VerifierSettings.AutoVerify();
        }
    }
}

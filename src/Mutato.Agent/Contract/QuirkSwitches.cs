namespace Mutato.Cli;

/// <summary>What both sides know of the suite quirks: whether they are on, and the names the worker reports and the
/// parent sets.</summary>
internal static class QuirkSwitches
{
    /// <summary>Off under the escape hatch, the switch the regression fixture uses to prove the quirks are what make it
    /// pass. It turns off Verify's assert-only and fail-fast modes as well (TestHostEnv).</summary>
    public static bool Enabled => EnvKnobs.NoQuirks.Value != "1";

    internal const string VerifyUniquePrefix = "verify-unique-prefix";

    /// <summary>Verify's modes for external runners, which every suite process starts with (TestHostEnv).</summary>
    internal const string VerifyAssertOnlyVariable = "Verify_AssertOnly";
    internal const string VerifyFailFastVariable = "Verify_FailFast";
}

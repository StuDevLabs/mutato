using Microsoft.Testing.Platform.Extensions.Messages;

namespace Mutato.MtpDriver;

/// <summary>The class a test node's framework says it is in.</summary>
internal static class TestNodeClass
{
    /// <summary>The full name of the class the node's method is in, from its <see cref="TestMethodIdentifierProperty"/>;
    /// null when the framework names no method, or names it in a shape this build of MTP can't read: the class only
    /// leads a name in the reports and filters by class, so not knowing it must never cost the run.</summary>
    public static string? Of(TestNode node)
    {
        try
        {
            return Read(node);
        }
        catch (Exception e) when (e is TypeLoadException or MissingMemberException)
        {
            return null;
        }
    }

    // Its own method, so a suite's MTP without the property type fails here, inside the catch above.
    private static string? Read(
        TestNode node) => node.Properties.SingleOrDefault<TestMethodIdentifierProperty>() is { } method
        ? string.IsNullOrEmpty(method.Namespace) ? method.TypeName : $"{method.Namespace}.{method.TypeName}"
        : null;
}

/// <summary>What a test node's state says about its result, for both MTP drivers' sinks.</summary>
internal static class TestNodeVerdict
{
    /// <summary>Passed or failed, with the failure's text, for a state that decides the test; null for any other
    /// (in progress, discovered, skipped).</summary>
    public static (bool Passed, string? Detail)? Of(TestNodeStateProperty? state) => state switch
    {
        PassedTestNodeStateProperty => (true, null),
        FailedTestNodeStateProperty f => (false, Explain(f.Explanation, f.Exception)),
        ErrorTestNodeStateProperty e => (false, Explain(e.Explanation, e.Exception)),
        TimeoutTestNodeStateProperty => (false, null), // a timeout carries no diagnostic text
        _ => null,
    };

    private static string Explain(string? explanation, Exception? exception) =>
        explanation ?? exception?.Message ?? "(failure, details unavailable)";
}

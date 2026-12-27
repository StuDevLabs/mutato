using Microsoft.Testing.Platform.Extensions.Messages;

namespace Mutato.MtpDriver;

/// <summary>The class a test node's framework says it is in.</summary>
internal static class TestNodeClass
{
    /// <summary>The full name of the class the node's method is in, from its <see cref="TestMethodIdentifierProperty"/>;
    /// null when the framework names no method, or names it in a shape this build of MTP can't read: the class only
    /// leads a name in the reports and filters by class, so not knowing it must never cost the run.
    /// <para>
    /// TUnit's type name for a class that takes constructor data carries that data's values,
    /// <c>SlowTests(SharedFixture)</c>; it is cut off, so the class is named as its type is and a pattern matches it
    /// as it would one with no constructor data. A type's own name never holds a parenthesis, so the first one starts
    /// the data.
    /// </para></summary>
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

    /// <summary>The node's method, null under the conditions <see cref="Of"/> has.</summary>
    public static string? MethodOf(TestNode node)
    {
        try
        {
            return ReadMethod(node);
        }
        catch (Exception e) when (e is TypeLoadException or MissingMemberException)
        {
            return null;
        }
    }

    /// <summary>The node's traits. TUnit gives a category as a name with no value.</summary>
    public static List<KeyValuePair<string, string>> TraitsOf(TestNode node) =>
    [
        .. node.Properties.OfType<TestMetadataProperty>().Select(p => string.IsNullOrEmpty(p.Value)
            ? KeyValuePair.Create(Mutato.HostContract.TestFilter.Category, p.Key)
            : KeyValuePair.Create(p.Key, p.Value))
    ];

    private static string? ReadMethod(TestNode node) =>
        node.Properties.SingleOrDefault<TestMethodIdentifierProperty>()?.MethodName;

    // Its own method, so a suite's MTP without the property type fails here, inside the catch above.
    private static string? Read(
        TestNode node) => node.Properties.SingleOrDefault<TestMethodIdentifierProperty>() is { } method
        ? Qualified(method.Namespace, method.TypeName)
        : null;

    /// <summary>The class's full name from the namespace and type name a test node gives, without the constructor
    /// data a type name may carry (see <see cref="Of"/>).</summary>
    private static string Qualified(string? ns, string typeName)
    {
        var paren = typeName.IndexOf('(');
        var type = paren < 0 ? typeName : typeName[..paren];
        return string.IsNullOrEmpty(ns) ? type : $"{ns}.{type}";
    }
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

namespace Mutato.Cli;

/// <summary>
/// One <c>--exclude-test-category</c> value: a category (<c>Slow</c>), or another trait or property by its name and
/// value (<c>Stress=Connection</c>). A category is the trait named <c>Category</c>, which is where every framework puts
/// its own: xUnit by convention, and NUnit's, MSTest's and TUnit's category attributes as their hosts report them.
/// Compared without case, as each framework's own filter does, so a cold run told through that filter leaves out the
/// same tests as a warm one.
/// </summary>
internal sealed record TestCategory(string Name, string Value)
{
    public const string Trait = "Category";

    public static TestCategory Parse(string text)
    {
        var eq = text.IndexOf('=');
        return eq <= 0
            ? new(Trait, text)
            : new(text[..eq].Trim(), text[(eq + 1)..].Trim());
    }

    /// <summary>Whether it is a category rather than another trait.</summary>
    public bool IsPlain => string.Equals(Name, Trait, StringComparison.OrdinalIgnoreCase);

    public bool Is(string name, string value) =>
        string.Equals(Name, name, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Value, value, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>Category=Slow</c>, as xUnit's trait filters take it.</summary>
    public string Pair => $"{Name}={Value}";

    /// <summary>As the flag takes it.</summary>
    public override string ToString() => IsPlain && !Value.Contains('=') ? Value : Pair;

    public bool Equals(TestCategory? other) => other is not null && Is(other.Name, other.Value);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Name),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Value));
}

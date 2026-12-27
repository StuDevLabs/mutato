namespace Mutato.HostContract;

/// <summary>Which of a suite's tests a run uses, asked by a driver as it discovers them. The driver says what a test is
/// (its class, its method, and the traits and categories its framework gives it); mutato's own rules decide.</summary>
/// <param name="keepsClass">Whether a class (its full name, null when the framework names none) can hold a test the run
/// uses; null when no class is ruled out by its name.</param>
/// <param name="keepsTest">Whether the run uses a test.</param>
public sealed class TestFilter(
    Func<string?, bool>? keepsClass,
    Func<string?, string?, IEnumerable<KeyValuePair<string, string>>, bool> keepsTest)
{
    /// <summary>The trait a category goes under, whatever the framework calls it.</summary>
    public const string Category = "Category";

    /// <summary>Whether a class is ruled out by its name, so discovery needn't look in every one.</summary>
    public bool ByClass => keepsClass is not null;

    /// <inheritdoc cref="TestFilter" path="/param[@name='keepsClass']"/>
    public bool KeepsClass(string? className) => keepsClass?.Invoke(className) ?? true;

    /// <summary>Whether the run uses the test, its class included.</summary>
    /// <param name="className">The test's class, null when the framework names none.</param>
    /// <param name="method">Its method's name, null when the framework names none.</param>
    /// <param name="traits">Its traits; a category is one named <see cref="Category"/>.</param>
    public bool Keeps(string? className, string? method, IEnumerable<KeyValuePair<string, string>> traits) =>
        keepsTest(className, method, traits);

    /// <summary>Traits as xUnit holds them, one name to several values.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Traits<TValues>(
        IEnumerable<KeyValuePair<string, TValues>>? traits) where TValues : IEnumerable<string> =>
        (traits ?? []).SelectMany(t => t.Value.Select(v => KeyValuePair.Create(t.Key, v)));
}

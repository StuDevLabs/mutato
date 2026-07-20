using DiagnosticMessage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiagnosticMessage.Tests;

public class GuardsTests
{
    private static Guards New() => new(NullLogger.Instance);

    [Fact]
    public void Validate_returns_value() => Assert.Equal(3, New().Validate(3, "x"));

    [Fact]
    public void Validate_rejects_empty_name() =>
        Assert.Throws<ArgumentException>(() => New().Validate(1, ""));

    [Fact]
    public void Validate_rejects_negative() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => New().Validate(-1, "x"));

    // Covers the control string so its String mutant ("positive" -> "") is KILLED,
    // proving the carve-out didn't just disable String mutation wholesale.
    [Fact]
    public void Classify_positive() => Assert.Equal("positive", New().Classify(5));

    [Fact]
    public void Classify_negative() => Assert.Equal("negative", New().Classify(-5));
}

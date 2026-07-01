using Polly;
using Polly.Retry;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace PollyMut.Tests;

// Real Polly.Core RetryHelper tests, ported to TUnit (no FsCheck). RetryHelper
// is internal — reachable because this assembly is named Polly.Core.Benchmarks
// and signed with Polly's key (matches Polly.Core's InternalsVisibleTo).
public class RetryHelperTests
{
    private static readonly Func<double> R = new Random(0).NextDouble;
    private static Func<double> Fixed(double v) => () => v;

    [Test]
    public async Task IsValidDelay_Ok()
    {
        await Assert.That(RetryHelper.IsValidDelay(TimeSpan.Zero)).IsTrue();
        await Assert.That(RetryHelper.IsValidDelay(TimeSpan.FromSeconds(1))).IsTrue();
        await Assert.That(RetryHelper.IsValidDelay(TimeSpan.MaxValue)).IsTrue();
        await Assert.That(RetryHelper.IsValidDelay(TimeSpan.MinValue)).IsFalse();
        await Assert.That(RetryHelper.IsValidDelay(TimeSpan.FromMilliseconds(-1))).IsFalse();
    }

    [Test]
    public async Task Unsupported_Throws()
    {
        await Assert.That(() =>
        {
            double s = 0;
            RetryHelper.GetRetryDelay((DelayBackoffType)99, false, 0, TimeSpan.FromSeconds(1), null, ref s, R);
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Constant_Ok(int attempt)
    {
        double s = 0;
        await Assert.That(RetryHelper.GetRetryDelay(DelayBackoffType.Constant, false, attempt, TimeSpan.FromSeconds(1), null, ref s, R))
            .IsEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(1, 2)]
    [Arguments(2, 3)]
    public async Task Linear_Ok(int attempt, int expectedSeconds)
    {
        double s = 0;
        await Assert.That(RetryHelper.GetRetryDelay(DelayBackoffType.Linear, false, attempt, TimeSpan.FromSeconds(1), null, ref s, R))
            .IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(1, 2)]
    [Arguments(2, 4)]
    public async Task Exponential_Ok(int attempt, int expectedSeconds)
    {
        double s = 0;
        await Assert.That(RetryHelper.GetRetryDelay(DelayBackoffType.Exponential, false, attempt, TimeSpan.FromSeconds(1), null, ref s, R))
            .IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Test]
    public async Task Constant_Jitter_BoundsByRandomizer()
    {
        double s = 0;
        var lo = RetryHelper.GetRetryDelay(DelayBackoffType.Constant, true, 0, TimeSpan.FromSeconds(1), null, ref s, Fixed(0.0));
        await Assert.That(lo.TotalMilliseconds).IsEqualTo(750.0).Within(1.0);   // 0.75s
        var hi = RetryHelper.GetRetryDelay(DelayBackoffType.Constant, true, 0, TimeSpan.FromSeconds(1), null, ref s, Fixed(1.0));
        await Assert.That(hi.TotalMilliseconds).IsEqualTo(1250.0).Within(1.0);  // 1.25s
    }

    [Test]
    public async Task MaxDelay_CapsResult()
    {
        double s = 0;
        await Assert.That(RetryHelper.GetRetryDelay(DelayBackoffType.Exponential, false, 2, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), ref s, R))
            .IsEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task MaxDelay_NotExceeded_Respected()
    {
        double s = 0;
        await Assert.That(RetryHelper.GetRetryDelay(DelayBackoffType.Constant, false, 2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), ref s, R))
            .IsEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task Overflow_ReturnsMaxTimeSpan()
    {
        double s = 0;
        await Assert.That(RetryHelper.GetRetryDelay(DelayBackoffType.Exponential, false, 1000, TimeSpan.FromDays(1), null, ref s, R))
            .IsEqualTo(TimeSpan.MaxValue);
    }

    [Test]
    public async Task Overflow_WithMaxDelay_ReturnsMaxDelay()
    {
        double s = 0;
        await Assert.That(RetryHelper.GetRetryDelay(DelayBackoffType.Exponential, false, 1000, TimeSpan.FromDays(1), TimeSpan.FromDays(2), ref s, R))
            .IsEqualTo(TimeSpan.FromDays(2));
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(10)]
    [Arguments(100)]
    [Arguments(1024)]
    public async Task Exponential_Jitter_IsPositive(int attempt)
    {
        var random = new Random(0).NextDouble;
        double s = 0;
        var first = RetryHelper.GetRetryDelay(DelayBackoffType.Exponential, true, attempt, TimeSpan.FromSeconds(2), null, ref s, random);
        var second = RetryHelper.GetRetryDelay(DelayBackoffType.Exponential, true, attempt, TimeSpan.FromSeconds(2), null, ref s, random);
        await Assert.That(first).IsGreaterThan(TimeSpan.Zero);
        await Assert.That(second).IsGreaterThan(TimeSpan.Zero);
    }

    [Test]
    [Arguments(1)]
    [Arguments(10)]
    [Arguments(100)]
    [Arguments(1024)]
    public async Task Exponential_Jitter_DoesNotExceedMaxDelay(int attempt)
    {
        var random = new Random(0).NextDouble;
        double s = 0;
        var max = TimeSpan.FromSeconds(30);
        var delay = RetryHelper.GetRetryDelay(DelayBackoffType.Exponential, true, attempt, TimeSpan.FromSeconds(2), max, ref s, random);
        await Assert.That(delay).IsLessThanOrEqualTo(max);
    }
}

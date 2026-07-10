using Microsoft.Extensions.Logging.Abstractions;
using SymlinkedPath;

namespace SymlinkedPath.Tests;

public class MeterTests
{
    [Fact]
    public void AddAndLog_sums()
    {
        // NullLogger arrives transitively via the SymlinkedPath ProjectReference — this
        // line is what fails (CS0234/CS0246) when a symlinked entry path splits the
        // restore graph and the package stops flowing.
        Assert.Equal(5, Meter.AddAndLog(2, 3, NullLogger.Instance));
    }

    [Fact]
    public void IsPositive_reflects_sign()
    {
        Assert.True(Meter.IsPositive(1));
        Assert.False(Meter.IsPositive(-1));
    }
}

using Microsoft.Extensions.Logging;

namespace SymlinkedPath;

// Ordinary mutatable code — the point of this fixture is not the target but the PATH the
// harness invokes it through (see SymlinkedPathTests). The ILogger parameter is what forces
// the TEST project to consume Microsoft.Extensions.Logging types transitively.
public static class Meter
{
    public static int AddAndLog(int a, int b, ILogger logger)
    {
        var sum = a + b;
        logger.LogInformation("sum {Sum}", sum);
        return sum;
    }

    public static bool IsPositive(int n)
    {
        return n > 0;
    }
}

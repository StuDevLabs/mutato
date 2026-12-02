using Lib;

namespace Lib.NoRunner.Tests;

public static class Checks
{
    public static bool Scales() => Calc.Scale(2, 3) == 6;
}

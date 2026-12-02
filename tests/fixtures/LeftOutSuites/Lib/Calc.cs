namespace Lib;

// The one target of a run whose discovered suites include one that doesn't build and one no host can run (#765).
public static class Calc
{
    public static int Scale(int a, int b) => a * b;
}

namespace TUnitDirectWaitingSuite;

public static class Retry
{
    // '+' -> '-'.
    public static int Next(int attempt) => attempt + 1;
}

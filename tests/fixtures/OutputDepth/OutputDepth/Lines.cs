namespace OutputDepth;

public static class Lines
{
    public static int Count(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
}

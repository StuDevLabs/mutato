namespace WarmFirstLeftovers;

public static class Target
{
    // Ordinary warm mutants, decided before the warm-first one so they use up the test's first run.
    public static int Earlier(int x) => x * 3;

    // Hit during fixture construction and inside a named test, so it goes warm first. Nothing pins
    // its value: an honest survivor. '+' -> '-'.
    public static int WarmFirst(int x) => x + 5;
}

namespace ZeroCoverage;

// #821: the target no test reaches. Fixie's adapter runs the tests in a child process of its own, so mutato's
// coverage pass saw none of the code run; a suite that never calls its target looks the same to the run.
public static class Calc
{
    public static int Add(int a, int b)
    {
        return a + b;
    }

    public static bool IsPositive(int x) => x > 0;
}

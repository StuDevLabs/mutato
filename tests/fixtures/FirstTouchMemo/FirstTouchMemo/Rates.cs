namespace FirstTouchMemo;

// Scale runs under the type initializer (Base) and, at test time, on first touch only (Double). Its mutants are
// marked for both, and the first-touch scan decides which of the two routes them.
public static class Rates
{
    public static readonly int Base = Scale(1);

    private static int? s_double;

    public static int Double() => s_double ??= Scale(2);

    private static int Scale(int units) => units * 60;
}

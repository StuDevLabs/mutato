namespace CeProbe;

// A clean, mutation-rich file with NO compile-error-prone constructs — the control
// for measuring backstop-drop rate on ordinary code, and the "innocent neighbours"
// whose fate under whole-file revert measures batch-poisoning collateral.
public static class Neighbors
{
    public static int Scale(int x, int y)
    {
        var total = 0;
        for (var i = 0; i < x; i++)   // < , ++ , +
        {
            total = total + y * 2;    // + , * , literal 2
        }

        return total > 0 ? total : -total;   // > , conditional
    }

    public static bool Both(bool a, bool b) => a && b;   // && -> ||

    public static bool Flag() => true;                   // true -> false
}

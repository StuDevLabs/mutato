// Lanes that share one approval file. The test below covers everything here, so every lane runs it at
// once and they collide on its .received. file. SnapshotCollisionTests expects the boundary mutants
// the test never reaches to survive, and anything the approved text can see to die.
namespace SnapshotCollision;

public static class Shapes
{
    public static string Size(int n) => n > 100 ? "large" : "small";

    public static string Width(int n) => n > 200 ? "wide" : "narrow";

    public static string Depth(int n) => n > 300 ? "deep" : "shallow";

    public static string Mass(int n) => n > 400 ? "heavy" : "light";

    public static string Pace(int n) => n > 500 ? "fast" : "slow";

    public static string Heat(int n) => n > 600 ? "hot" : "cold";

    // Built once per process, so these mutants run cold, where whole suites collide instead.
    public static readonly string Unit = BuildUnit(5);

    private static string BuildUnit(int n) => n > 100 ? "km" : "m";
}

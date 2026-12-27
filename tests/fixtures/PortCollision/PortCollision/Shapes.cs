using System.Net.Sockets;

// Code whose tests listen on one fixed port and write one fixed name under the temp directory, as a suite that never
// runs beside itself can. Every lane runs them at once. PortCollisionTests expects the boundaries they never reach to
// survive, and what they can see to die, the port left open included.
namespace PortCollision;

public static class Shapes
{
    public static string Size(int n) => n > 100 ? "large" : "small";

    public static string Width(int n) => n > 200 ? "wide" : "narrow";

    public static string Depth(int n) => n > 300 ? "deep" : "shallow";

    public static string Mass(int n) => n > 400 ? "heavy" : "light";

    public static string Pace(int n) => n > 500 ? "fast" : "slow";

    // Built once per process, so these mutants run cold, where whole suites collide instead.
    public static readonly string Unit = BuildUnit(5);

    private static string BuildUnit(int n) => n > 700 ? "km" : "m";

    // Not closing leaves the port taken, for the next test here and for every other process.
    public static void Close(TcpListener listener)
    {
        listener.Stop();
    }
}

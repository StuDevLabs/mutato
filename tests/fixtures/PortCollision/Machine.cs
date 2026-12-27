using System.Net;
using System.Net.Sockets;
using PortCollision;

namespace PortCollision.Tests;

/// <summary>What the tests share with every other process on the machine, held long enough to collide every time.
/// </summary>
internal static class Machine
{
    // Below the ports a system hands out by itself.
    private const int Port = 23917;

    // Held for the process's life, as a leaked server is, or a collection would close it.
    private static readonly List<TcpListener> Opened = [];

    static Machine()
    {
        if (Environment.GetEnvironmentVariable("PORT_COLLISION_LOG") is { Length: > 0 } log)
        {
            File.WriteAllLines(
                Path.Combine(log, Environment.ProcessId.ToString()),
                [Environment.GetEnvironmentVariable("MUTATO_WORKER_ID") ?? "", Path.GetTempPath()]);
        }
    }

    public static string All() => string.Join(
        ' ',
        Shapes.Size(5),
        Shapes.Width(5),
        Shapes.Depth(5),
        Shapes.Mass(5),
        Shapes.Pace(5),
        Shapes.Unit);

    public static string OverPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        Opened.Add(listener);
        try
        {
            Thread.Sleep(100);
            return All();
        }
        finally
        {
            Shapes.Close(listener);
        }
    }

    // A server that binds on its own thread, where a taken port ends the process and fails no test.
    public static string OverPortOnAThread()
    {
        var server = new Thread(() => OverPort());
        server.Start();
        server.Join();
        return All();
    }

    public static string OverTempFile()
    {
        var file = Path.Combine(Path.GetTempPath(), "port-collision-fixture.txt");
        using (var stream = new FileStream(file, FileMode.CreateNew))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(All());
        }
        Thread.Sleep(100);
        var read = File.ReadAllText(file);
        File.Delete(file);
        return read;
    }
}

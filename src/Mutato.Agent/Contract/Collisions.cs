using Mutato.HostContract;

namespace Mutato.Cli;

/// <summary>
/// Failures another test process can cause, because both use one thing the machine has only one of: a
/// <c>.received.</c> file (<see cref="SnapshotFiles"/>), or a network port. A test that asks for a fixed port, or
/// counts up from one, passes in a suite run on its own and fails as soon as two processes run it at once. That false
/// kill looks like any other.
/// <para>
/// A warm worker runs a test that found its port taken again itself, with the mutant still active
/// (<see cref="RunSink.TolerateCollisions"/>), which settles most of them at once: the other process is done with the
/// port, or the suite asks for the next one. What still fails is a kill like any other, except that it names what it
/// collided on, and so is only provisional: the orchestrator decides it again after the sweep, when nothing else runs.
/// A mutant that really leaves a port open fails there too, and stays killed.
/// </para>
/// <para>
/// A server that binds on a thread of its own fails no test: the exception ends the process. A worker that crashed
/// saying so is read again after the sweep too.
/// </para>
/// <para>
/// Two servers that open a port for sharing (<c>SO_REUSEPORT</c>) collide without either failing: a test is answered by
/// the other process's server, and fails on what it said. Nothing in the message shows that, so only a suite that keeps
/// its ports apart is safe from it, by the number each process has (<c>MUTATO_WORKER_ID</c>).
/// </para>
/// </summary>
internal static class Collisions
{
    /// <summary>What a failure on a port names. Not which port: a message needn't say, and a suite that counts ports
    /// up uses many, so no two of these are run again side by side.</summary>
    public const string Port = "a port in use";

    // Linux and macOS, and so Kestrel and HttpListener there; Windows sockets; HttpListener on Windows.
    private static readonly string[] PortTaken =
    [
        "address already in use",
        "Only one usage of each socket address",
        "conflicts with an existing registration on the machine",
        // What a server that calls bind(2) itself says, without the system's reason.
        "bind failed",
    ];

    /// <summary>The same switch that turns off <see cref="SuiteQuirks"/>, for the same A/B use.</summary>
    public static bool Enabled => QuirkSwitches.Enabled;

    /// <summary>What a failure message says the test collided on: a snapshot file's name, <see cref="Port"/>, or null.
    /// </summary>
    public static string? NameIn(string? failure) =>
        SnapshotFiles.NameIn(failure) ?? (IsPort(failure) ? Port : null);

    /// <summary>Whether a failure message says a port was taken.</summary>
    public static bool IsPort(string? failure) =>
        failure is not null
        // Charged to a test that may have nothing to do with it (SnapshotFiles.NameIn).
        && !failure.StartsWith(HostFailures.CleanupPrefix, StringComparison.Ordinal)
        && PortTaken.Any(said => failure.Contains(said, StringComparison.OrdinalIgnoreCase));
}

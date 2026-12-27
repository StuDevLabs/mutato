using Mutato.Cli.Model;

namespace Mutato.Cli.Sweep;

/// <summary>A kill that may be another test process's doing (<see cref="Collisions"/>), and so isn't settled yet.
/// <see cref="Failures"/> are the tests that failed that way and what each collided on; empty when the run couldn't
/// name them (a bare exec, or a crash, which <see cref="PortCrash"/> says was over a port). <see cref="SuiteFinished"/> says every other test in the run passed.</summary>
internal sealed record CollisionKill(Mutant M, IReadOnlyList<(string Uid, string On)> Failures, bool SuiteFinished,
    bool PortCrash = false)
{
    /// <summary>A test, or a server that took the process down with it, found a port taken.</summary>
    public bool OnPort => PortCrash || Failures.Any(f => f.On == Collisions.Port);

    /// <summary>A test failed on a snapshot file, which can pass a test as well as fail one.</summary>
    public bool OnFile => Failures.Any(f => f.On != Collisions.Port);
}

/// <summary>The snapshot survivor recheck's one run at a time: <see cref="Turn"/> is held from a worker's
/// run until it has exited. Once a worker outlives its kill, nothing is known to have stopped writing the snapshot
/// files, so the gate is <see cref="Broken"/> and every later turn runs nothing (<see cref="Unsafe"/> of them).
/// </summary>
internal sealed class SnapshotRunGate : IDisposable
{
    public readonly SemaphoreSlim Turn = new(1);
    public int Unsafe;
    private volatile bool broken;

    public bool Broken => broken;

    public void Break() => broken = true;

    public void Dispose() => Turn.Dispose();
}

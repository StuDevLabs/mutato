using Mutato.Cli.Model;

namespace Mutato.Cli.Sweep;

/// <summary>A kill that named a snapshot file, and so isn't settled yet. <see cref="Failures"/> are the
/// tests that failed that way; empty when the run couldn't name them (a bare exec).
/// <see cref="SuiteFinished"/> says every other test in the run passed.</summary>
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

internal sealed record SnapshotKill(Mutant M, IReadOnlyList<(string Uid, string File)> Failures, bool SuiteFinished);

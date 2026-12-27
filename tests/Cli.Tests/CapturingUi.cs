namespace Cli.Tests;

/// <summary>A UI that draws nothing and keeps what it was told.</summary>
internal sealed class CapturingUi : RunUi
{
    public readonly List<string> Notes = [];
    public readonly List<int> ColdQueuedIds = [];
    public int RecheckFinishedCalls;

    public override void CatalogReady(string target, int total, int sourceMapped, string scope, int warm, int cold,
        int workers)
    {
    }

    public override void BaselineStarted()
    {
    }

    public override void BaselineProgress(int done, int total)
    {
    }

    public override void BaselineResult(bool green, int passed, int failed, int cases)
    {
    }

    public override void Note(string line) => Notes.Add(line);
    public override void RecheckFinished() => RecheckFinishedCalls++;

    public override void SweepStarted(int warmCovered, int noCoverage, int coldCount, int coldHardKillMs,
        SweepEta eta)
    {
    }

    public override void WarmStarted(int lane, Mutant m)
    {
    }

    public override void WarmFinished(int lane, Mutant m, MutantStatus status, bool coopTimeout, bool hardKill,
        bool guardKill)
    {
    }

    public override void WarmRequeued(int lane, Mutant m)
    {
    }

    public override void Respawn(int lane)
    {
    }

    public override void ColdQueued(Mutant m) => ColdQueuedIds.Add(m.Id);

    public override void ColdStarted(Mutant m)
    {
    }

    public override void ColdFinished(Mutant m, MutantStatus status)
    {
    }

    public override void WarmPhaseDone()
    {
    }

    public override Task SweepDone() => Task.CompletedTask;

    public override void Summary(RunSummary summary)
    {
    }

    public override void Report(string text)
    {
    }

    public override Task StopAsync() => Task.CompletedTask;
}

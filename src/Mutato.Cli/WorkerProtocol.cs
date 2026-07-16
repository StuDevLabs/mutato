namespace Mutato.Cli;

// Typed views over the reply lines of the worker stdio protocol. The write side lives in
// the workers (MtpWorker / XunitV3Worker / TUnitDirectWorker / VsTestWorker), which all
// emit the same shapes:
//
//   READY <cases> [PRG]                          (parsed in WorkerPool.SpawnAsync)
//   COVERED <mutantsCovered> <passed> <failed>   (ends a COVER pass)
//   RES <mutantId> <passed> <failed> <cancelled(0|1)>
//   PRG <completed>                              (heartbeat; consumed inline by the readers)
//
// Parse returns null for a non-matching or malformed line — callers treat that exactly
// like a missing reply (the conservative "cannot trust this run" path), never as data.

/// <summary>One `RES` reply: the verdict counts for a single mutant run.
/// <see cref="Cancelled"/> is the cooperative-timeout flag — the worker cancelled the run
/// at its budget but is still alive (no respawn needed).</summary>
internal readonly record struct RunResult(int MutantId, int Passed, int Failed, bool Cancelled)
{
    public static RunResult? Parse(string? line)
    {
        if (line is null)
        {
            return null;
        }

        var f = line.Split(' ');
        return f.Length >= 4 && f[0] == "RES"
            && int.TryParse(f[1], out var id)
            && int.TryParse(f[2], out var passed)
            && int.TryParse(f[3], out var failed)
            ? new RunResult(id, passed, failed, Cancelled: f.Length > 4 && f[4] == "1")
            : null;
    }

    /// <summary>A completed, zero-failure run is only trustworthy as a Survivor if it PROVES
    /// every covering test ran: a host silently skips any covering uid it cannot match, so a
    /// zero-/subset-match run (test-id drift between the coverage pass and this run) reports
    /// no failures yet exercised the mutant with fewer tests than covered it — the exact
    /// shape of a false Survived.</summary>
    public bool UnderRan(int coveringTests) => !Cancelled && Failed == 0 && Passed < coveringTests;
}

/// <summary>The `COVERED` reply that ends a coverage pass: how many mutants got any
/// coverage, plus the baseline suite verdict.</summary>
internal readonly record struct CoverageResult(int MutantsCovered, int Passed, int Failed)
{
    public static CoverageResult? Parse(string? line)
    {
        if (line is null)
        {
            return null;
        }

        var f = line.Split(' ');
        return f.Length >= 4 && f[0] == "COVERED"
            && int.TryParse(f[1], out var covered)
            && int.TryParse(f[2], out var passed)
            && int.TryParse(f[3], out var failed)
            ? new CoverageResult(covered, passed, failed)
            : null;
    }
}

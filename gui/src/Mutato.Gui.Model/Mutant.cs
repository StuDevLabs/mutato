namespace Mutato.Gui.Model;

public sealed class Mutant(MutantEntry entry, SourceFile file)
{
    public long Id => entry.Id;

    /// <summary>The file it changes; the unmapped bucket is a file too.</summary>
    public SourceFile File => file;

    public SourceSpan? Span => entry.Span;

    /// <summary>The line its change starts on, or 0 with no source mapping.</summary>
    public int FirstLine => entry.Span?.StartLine ?? 0;

    public string Op => entry.Op;

    public string Symbol => entry.Symbol;

    public string? Replacement => entry.Replacement;

    public Route Route => entry.Route;

    /// <summary>Whether it changes a data table, which the score leaves out.</summary>
    public bool IsData => entry.Data;

    public string? Location => entry.Location;

    public MutantStatus Status
    {
        get; internal set;
    }

    /// <summary>What is running it now, if anything.</summary>
    public Runner? Running
    {
        get; internal set;
    }

    /// <summary>Feed time the current run started, while <see cref="Running"/> is set.</summary>
    public double SinceMs
    {
        get; internal set;
    }

    /// <summary>Whether its full-suite cold run has started.</summary>
    public bool IsColdSuite
    {
        get; internal set;
    }

    /// <summary>How many tests reach it, once the coverage pass says.</summary>
    public int? Covering
    {
        get; internal set;
    }

    public string? KilledBy
    {
        get; internal set;
    }

    public string? Detail
    {
        get; internal set;
    }

    /// <summary>Whether its timeout was stopped from inside the worker.</summary>
    public bool StoppedItself
    {
        get; internal set;
    }

    /// <summary>Whether its timeout took the worker process down.</summary>
    public bool WasHardKilled
    {
        get; internal set;
    }

    /// <summary>Whether the run's final verdicts named it: nothing streamed after overrides that.</summary>
    public bool IsSettled
    {
        get; internal set;
    }
}

/// <summary>What runs a mutant: a warm lane, or a cold process of its own.</summary>
public readonly record struct Runner(int? Lane)
{
    public static Runner Cold => default;
}

/// <summary>A warm worker's place in the run.</summary>
public sealed class Lane
{
    public Mutant? Mutant
    {
        get; internal set;
    }

    public int Respawns
    {
        get; internal set;
    }

    /// <summary>Feed time of its last respawn.</summary>
    public double? RespawnedMs
    {
        get; internal set;
    }
}

/// <summary>A step of the run, as the header shows it.</summary>
public sealed record Phase(string Name, PhaseState State, string? Detail);

/// <summary>The last time-left estimate and the feed time it was given.</summary>
public readonly record struct Eta(double LeftMs, double AtMs);

/// <summary>Mutant counts by what the map shows for them.</summary>
public readonly record struct Tally(
    int Pending = 0, int Running = 0, int Killed = 0, int Survived = 0, int Timeout = 0, int NoCoverage = 0,
    int CompileError = 0)
{
    public int Decided => Killed + Survived + Timeout + NoCoverage + CompileError;

    public int Total => Pending + Running + Decided;

    /// <summary>Killed and timed-out over everything scored, as a percentage; null before anything is.</summary>
    public double? Score => Killed + Timeout + Survived + NoCoverage is > 0 and var scored
        ? (Killed + Timeout) * 100.0 / scored
        : null;

    internal static Tally Of(IEnumerable<Mutant> mutants)
    {
        int pending = 0, running = 0, killed = 0, survived = 0, timeout = 0, noCoverage = 0, compileError = 0;
        foreach (var mutant in mutants)
        {
            _ = mutant switch
            {
                { Running: not null } => running++,
                { Status: MutantStatus.Killed } => killed++,
                { Status: MutantStatus.Survived } => survived++,
                { Status: MutantStatus.Timeout } => timeout++,
                { Status: MutantStatus.NoCoverage } => noCoverage++,
                { Status: MutantStatus.CompileError } => compileError++,
                _ => pending++,
            };
        }
        return new Tally(pending, running, killed, survived, timeout, noCoverage, compileError);
    }
}

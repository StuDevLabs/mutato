using System.Globalization;

namespace Mutato.Gui.Model;

/// <summary>
/// What the window shows, folded from the feed: phases, the mutant catalog grouped by file, what each lane is running,
/// and every mutant's status. It belongs to one thread, and nothing in it knows about the window.
/// </summary>
public sealed class RunModel
{
    /// <summary>The most warm lanes the model holds. A lane is a worker process, and a run has one per core or so; a
    /// feed naming a lane past this is broken (or hand-made), and growing a table to fit it would cost more than the
    /// feed itself.</summary>
    public const int MaxLanes = 4096;

    private readonly List<Phase> _phases = [];
    private readonly List<Lane> _lanes = [];
    private readonly List<Mutant> _coldRunning = [];
    private readonly List<Note> _notes = [];
    private Dictionary<long, Mutant> _byId = [];
    private int? _unreadNote;
    private Tally? _tally;

    public string Title
    {
        get; private set;
    } = "";

    public IReadOnlyList<Phase> Phases => _phases;

    public BuildEvent? Build
    {
        get; private set;
    }

    public CoverageEvent? Coverage
    {
        get; private set;
    }

    public SuiteEvent? Suite
    {
        get; private set;
    }

    /// <summary>In path order, so a folder's files sit together; the unmapped bucket, if any, is last.</summary>
    public IReadOnlyList<SourceFile> Files
    {
        get; private set;
    } = [];

    public IReadOnlyList<Mutant> Mutants
    {
        get; private set;
    } = [];

    public IReadOnlyList<Lane> Lanes => _lanes;

    public int ColdSlots
    {
        get; private set;
    }

    /// <summary>Cold mutants running now, in the order they started.</summary>
    public IReadOnlyList<Mutant> ColdRunning => _coldRunning;

    public long ColdQueued
    {
        get; private set;
    }

    public bool IsSweeping
    {
        get; private set;
    }

    public Eta? Eta
    {
        get; private set;
    }

    public IReadOnlyList<Note> Notes => _notes;

    /// <summary>The part of the run in progress, which the next note belongs to.</summary>
    public Stage Stage
    {
        get; private set;
    }

    public SummaryEvent? Summary
    {
        get; private set;
    }

    public int? ExitCode
    {
        get; private set;
    }

    /// <summary>Whether the feed ended without <c>end</c>: the run died, or the pipe broke.</summary>
    public bool IsCutOff
    {
        get; private set;
    }

    /// <summary>The latest feed time seen.</summary>
    public double NowMs
    {
        get; private set;
    }

    public int HardKills
    {
        get; private set;
    }

    public int Respawns
    {
        get; private set;
    }

    /// <summary>Lines that couldn't be read.</summary>
    public int BadLines
    {
        get; private set;
    }

    public bool IsCatalogKnown => Mutants.Count > 0 || _phases.Exists(static p => p.Name == "mutants");

    public bool IsFinished => ExitCode is not null || IsCutOff;

    /// <summary>The run's counts, less the data mutants the score leaves out.</summary>
    public Tally Tally => _tally ??= Model.Tally.Of(Mutants.Where(static m => !m.IsData));

    public Mutant? Find(long id) => _byId.GetValueOrDefault(id);

    /// <summary>Takes the feed's end: what isn't settled by now never will be.</summary>
    public void End()
    {
        IsCutOff = ExitCode is null;
        foreach (var mutant in Mutants.Where(static m => m.Running is not null))
        {
            mutant.Running = null;
            Touch(mutant);
        }
        foreach (var lane in _lanes)
        {
            lane.Mutant = null;
        }
        _coldRunning.Clear();
        // Nothing is sweeping or queued once the feed is over, whatever it last said.
        IsSweeping = false;
        ColdQueued = 0;
    }

    public void Apply(FeedLine line)
    {
        NowMs = Math.Max(NowMs, line.Ms);
        switch (line.Event)
        {
            case HelloEvent hello:
                Title = hello.Title ?? Title;
                ColdSlots = (int)Math.Min(hello.ColdSlots, int.MaxValue);
                if (hello.Lanes > 0)
                {
                    LaneAt(hello.Lanes - 1);
                }
                break;
            case PhaseEvent phase:
                TakePhase(phase);
                break;
            case BuildEvent build:
                Build = build;
                break;
            case CatalogEvent catalog:
                TakeCatalog(catalog);
                break;
            case SuiteEvent suite:
                Suite = suite;
                break;
            case CoverageEvent coverage:
                Coverage = coverage;
                break;
            case CoveredEvent covered:
                TakeCovered(covered);
                break;
            case SweepEvent sweep:
                IsSweeping = true;
                ColdQueued = sweep.Cold;
                break;
            case WarmEvent warm:
                TakeWarm(line.Ms, warm);
                break;
            case RespawnEvent respawn when LaneAt(respawn.Lane) is { } lane:
                lane.Respawns++;
                lane.RespawnedMs = line.Ms;
                Respawns++;
                break;
            case ColdEvent cold:
                TakeCold(line.Ms, cold);
                break;
            case EtaEvent eta:
                Eta = new Eta(eta.LeftMs, line.Ms);
                break;
            case NoteEvent note:
                TakeNote(line.Ms, note);
                break;
            case VerdictsEvent verdicts:
                TakeVerdicts(verdicts);
                break;
            case SummaryEvent summary:
                Summary = summary;
                break;
            case EndEvent end:
                ExitCode = end.ExitCode;
                End();
                break;
        }
    }

    /// <summary>Counts <paramref name="count"/> more feed lines that couldn't be read, in a single warning.</summary>
    public void AddBadLines(int count)
    {
        if (count == 0)
        {
            return;
        }
        BadLines += count;
        var head = string.Create(
            CultureInfo.InvariantCulture, $"{BadLines} feed line{(BadLines == 1 ? "" : "s")} couldn't be read");
        if (_unreadNote is { } at)
        {
            _notes[at] = _notes[at] with { Head = head };
            return;
        }
        _unreadNote = _notes.Count;
        _notes.Add(new Note(NowMs, Stage, "gui", head, "", [], Warn: true) { Index = _notes.Count });
    }

    private void TakePhase(PhaseEvent phase)
    {
        if (phase.State == PhaseState.Start)
        {
            Stage = phase.Name switch
            {
                "coverage" or "recheck" => Stage.Coverage,
                "sweep" => Stage.Sweep,
                "report" => Stage.Report,
                _ => Stage,
            };
        }
        if (phase.Name == "sweep")
        {
            IsSweeping = phase.State == PhaseState.Start;
        }
        var at = _phases.FindIndex(p => p.Name == phase.Name);
        if (at < 0)
        {
            _phases.Add(new Phase(phase.Name, phase.State, phase.Detail));
        }
        else
        {
            _phases[at] = new Phase(phase.Name, phase.State, phase.Detail ?? _phases[at].Detail);
        }
    }

    private void TakeCovered(CoveredEvent covered)
    {
        foreach (var (id, count) in covered.Covering ?? new Dictionary<string, int>())
        {
            if (!long.TryParse(id, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                || Find(number) is not { } mutant)
            {
                continue;
            }
            mutant.Covering = count;
            // Another suite reached what an earlier one didn't: it's no longer uncovered.
            if (count > 0 && mutant is { Status: MutantStatus.NoCoverage, IsSettled: false, Running: null })
            {
                mutant.Status = MutantStatus.Pending;
                Touch(mutant);
            }
        }
        foreach (var id in covered.Uncovered ?? [])
        {
            if (Find(id) is { IsSettled: false, Running: null, Status.IsFinal: false } mutant)
            {
                mutant.Status = MutantStatus.NoCoverage;
                mutant.Covering = 0;
                Touch(mutant);
            }
        }
    }

    private void TakeVerdicts(VerdictsEvent verdicts)
    {
        foreach (var verdict in verdicts.Mutants ?? [])
        {
            if (Find(verdict.Id) is not { } mutant)
            {
                continue;
            }
            Stop(mutant);
            mutant.Status = verdict.Status;
            mutant.IsSettled = true;
            mutant.KilledBy = verdict.KilledBy ?? mutant.KilledBy;
            mutant.Detail = verdict.Detail ?? verdict.Reason ?? mutant.Detail;
            Touch(mutant);
        }
    }

    /// <summary>Takes one of the run's lines. A continuation line joins the note above it.</summary>
    private void TakeNote(double ms, NoteEvent note)
    {
        if (Note.IsContinuation(note.Text) && _notes is [.., var last])
        {
            _notes[^1] = last with { More = [.. last.More, note.Text.Trim()], Warn = last.Warn || note.Warn };
            return;
        }
        _notes.Add(Note.Parse(ms, Stage, note.Text, note.Warn) with { Index = _notes.Count });
    }

    /// <summary>Lane <paramref name="index"/>, growing the table to hold it, or null past <see cref="MaxLanes"/>.
    /// </summary>
    private Lane? LaneAt(uint index)
    {
        if (index >= MaxLanes)
        {
            return null;
        }
        while (_lanes.Count <= index)
        {
            _lanes.Add(new Lane());
        }
        return _lanes[(int)index];
    }

    private void Touch(Mutant mutant)
    {
        mutant.File.Touch();
        _tally = null;
    }

    /// <summary>Takes a mutant off whatever was running it.</summary>
    private void Stop(Mutant mutant)
    {
        if (mutant.Running is { Lane: { } index })
        {
            if (_lanes[index].Mutant == mutant)
            {
                _lanes[index].Mutant = null;
            }
        }
        else if (mutant.Running is not null)
        {
            _coldRunning.Remove(mutant);
        }
        mutant.Running = null;
        mutant.IsColdSuite = false;
    }

    private void TakeWarm(double ms, WarmEvent warm)
    {
        if (Find(warm.Id) is not { } mutant || warm.State == WarmState.Unknown || LaneAt(warm.Lane) is not { } lane)
        {
            return;
        }
        switch (warm.State)
        {
            case WarmState.Start:
                if (lane.Mutant is { } previous)
                {
                    // A start without the last one's done: that run is over, whatever it decided.
                    previous.Running = null;
                    Touch(previous);
                }
                Stop(mutant);
                mutant.Running = new Runner((int)warm.Lane);
                mutant.SinceMs = ms;
                lane.Mutant = mutant;
                break;
            case WarmState.Done:
                Stop(mutant);
                Decide(mutant, warm.Status);
                mutant.StoppedItself = warm.Coop;
                mutant.WasHardKilled = warm.Hard;
                HardKills += warm.Hard ? 1 : 0;
                break;
            case WarmState.Requeue:
                Stop(mutant);
                Decide(mutant, MutantStatus.Pending);
                break;
        }
        Touch(mutant);
    }

    private void TakeCold(double ms, ColdEvent cold)
    {
        if (Find(cold.Id) is not { } mutant || cold.State == ColdState.Unknown)
        {
            return;
        }
        switch (cold.State)
        {
            case ColdState.Queue:
                ColdQueued++;
                break;
            case ColdState.Start:
                Stop(mutant);
                ColdQueued = Math.Max(0, ColdQueued - 1);
                mutant.Running = Runner.Cold;
                mutant.SinceMs = ms;
                _coldRunning.Add(mutant);
                break;
            case ColdState.Suite:
                mutant.IsColdSuite = true;
                break;
            case ColdState.Done:
                Stop(mutant);
                Decide(mutant, cold.Status);
                break;
        }
        Touch(mutant);
    }

    private static void Decide(Mutant mutant, MutantStatus? status)
    {
        if (!mutant.IsSettled && status is { } decided)
        {
            mutant.Status = decided;
        }
    }

    private void TakeCatalog(CatalogEvent catalog)
    {
        var byCatalogIndex = (catalog.Files ?? []).Select(static f => new SourceFile(f)).ToArray();
        List<SourceFile> files = [.. byCatalogIndex.OrderBy(static f => f.Path, StringComparer.Ordinal)];
        // Folders read from the deepest one every file shares: a target's files all sit under `src/X/`.
        var shared = SourceFile.CommonDir(files.Select(static f => f.Dir));
        foreach (var file in files)
        {
            file.Dir = file.Dir[shared.Length..];
        }

        SourceFile? unmapped = null;
        var mutants = new List<Mutant>();
        foreach (var entry in catalog.Mutants ?? [])
        {
            var file = entry.File >= 0 && entry.File < byCatalogIndex.Length
                ? byCatalogIndex[entry.File]
                : unmapped ??= new SourceFile();
            mutants.Add(new Mutant(entry, file));
        }
        if (unmapped is not null)
        {
            files.Add(unmapped);
        }

        var byFile = mutants.ToLookup(static m => m.File);
        for (var i = 0; i < files.Count; i++)
        {
            files[i].Index = i;
            files[i].SetMutants(byFile[files[i]]);
        }
        (Files, Mutants, _tally) = (files, mutants, null);
        _byId = [];
        foreach (var mutant in mutants)
        {
            _byId[mutant.Id] = mutant;
        }
        // A new catalog replaces what the lanes were running from the last one.
        _coldRunning.Clear();
        foreach (var lane in _lanes)
        {
            lane.Mutant = null;
        }
    }
}

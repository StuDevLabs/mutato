// Mutable run-state shared between the simulator pump (writer) and the
// Hex1b widget builder (reader). Builder reads always go through Snapshot()
// so the UI sees a consistent view.
using E31.Shared;

namespace Hex1bDemo;

public sealed record PhaseRow(SimPhase Phase, PhaseStatus Status, TimeSpan Elapsed, string Detail);

public enum PhaseStatus { Pending, Running, Done }

public sealed record DashboardSnapshot(
    string PhaseLabel,
    TimeSpan Elapsed,
    int Total,
    int Finished,
    int Killed,
    int TimeoutCoop,
    int TimeoutHard,
    int Survived,
    int NoCoverage,
    IReadOnlyList<PhaseRow> Phases,
    IReadOnlyList<SimMutant?> Lanes,
    IReadOnlyList<SimMutant> Recent,
    IReadOnlyList<SimMutant> Survivors,
    RunSummary? Summary);

public sealed class DashboardState
{
    private const int RecentCap = 250;

    private readonly object _gate = new();
    private readonly System.Diagnostics.Stopwatch _clock = new();
    private readonly Dictionary<SimPhase, string> _running = [];
    private readonly Dictionary<SimPhase, (TimeSpan Elapsed, string Detail)> _done = [];
    private readonly SimMutant?[] _lanes = new SimMutant?[SimRun.Workers + 1]; // 0 = cold lane
    private readonly List<SimMutant> _recent = [];
    private readonly List<SimMutant> _survivors = [];
    private readonly int[] _counts = new int[5]; // indexed by MutantOutcome
    private int _finished;
    private RunSummary? _summary;

    public DashboardState(SimRun run)
    {
        Total = run.Catalog.Count;
    }

    public int Total { get; }

    public int Finished
    {
        get
        {
            lock (_gate)
            {
                return _finished;
            }
        }
    }

    public void Start() => _clock.Start();

    public void Apply(SimEvent evt)
    {
        lock (_gate)
        {
            switch (evt)
            {
                case PhaseStarted(var phase, var detail):
                    _running[phase] = detail;
                    break;

                case PhaseCompleted(var phase, var elapsed, var detail):
                    _running.Remove(phase);
                    _done[phase] = (elapsed, detail);
                    break;

                case MutantStarted(var worker, var mutant):
                    _lanes[worker] = mutant;
                    break;

                case MutantFinished(var worker, var mutant):
                    if (_lanes[worker]?.Id == mutant.Id)
                    {
                        _lanes[worker] = null;
                    }
                    _finished++;
                    _counts[(int)mutant.Outcome]++;
                    _recent.Insert(0, mutant);
                    if (_recent.Count > RecentCap)
                    {
                        _recent.RemoveAt(_recent.Count - 1);
                    }
                    if (mutant.Outcome == MutantOutcome.Survived)
                    {
                        _survivors.Add(mutant);
                    }
                    break;

                case RunCompleted(var summary):
                    _summary = summary;
                    _clock.Stop();
                    Array.Clear(_lanes);
                    break;
            }
        }
    }

    public DashboardSnapshot Snapshot()
    {
        lock (_gate)
        {
            var phases = new List<PhaseRow>(5);
            foreach (var phase in Enum.GetValues<SimPhase>())
            {
                if (_done.TryGetValue(phase, out var done))
                {
                    phases.Add(new(phase, PhaseStatus.Done, done.Elapsed, done.Detail));
                }
                else if (_running.TryGetValue(phase, out var detail))
                {
                    phases.Add(new(phase, PhaseStatus.Running, TimeSpan.Zero, detail));
                }
                else
                {
                    phases.Add(new(phase, PhaseStatus.Pending, TimeSpan.Zero, ""));
                }
            }

            var phaseLabel = _summary is not null
                ? "complete"
                : _running.Count > 0
                    ? string.Join("+", _running.Keys)
                    : "starting";

            return new DashboardSnapshot(
                phaseLabel,
                _clock.Elapsed,
                Total,
                _finished,
                _counts[(int)MutantOutcome.Killed],
                _counts[(int)MutantOutcome.TimeoutCoop],
                _counts[(int)MutantOutcome.TimeoutHard],
                _counts[(int)MutantOutcome.Survived],
                _counts[(int)MutantOutcome.NoCoverage],
                phases,
                [.. _lanes],
                [.. _recent],
                [.. _survivors],
                _summary);
        }
    }
}

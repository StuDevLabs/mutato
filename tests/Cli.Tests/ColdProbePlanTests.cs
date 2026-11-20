using Mutato.Cli;

namespace Cli.Tests;

public class ColdProbePlanTests
{
    private static readonly Dictionary<string, double> CaseMs = new()
    {
        ["fast"] = 10,
        ["mid"] = 200,
        ["slow"] = 4_000,
        ["killer"] = 6_000,
    };

    [Test]
    public async Task Likely_killers_go_first_then_the_fastest()
    {
        var kills = new Dictionary<string, int> { ["killer"] = 3, ["slow"] = 1 };
        var ranked = ColdProbePlan.Rank(["mid", "slow", "fast", "killer"], u => kills.GetValueOrDefault(u), CaseMs,
            _ => false);
        await Assert.That(string.Join(",", ranked)).IsEqualTo("killer,slow,fast,mid");
    }

    [Test]
    public async Task A_test_that_fails_alone_unmutated_is_never_ranked()
    {
        var ranked = ColdProbePlan.Rank(["mid", "fast"], _ => 0, CaseMs, u => u == "fast");
        await Assert.That(string.Join(",", ranked)).IsEqualTo("mid");
    }

    [Test]
    public async Task Ties_break_by_name_so_the_order_is_stable()
    {
        var ranked = ColdProbePlan.Rank(["b", "a", "c"], _ => 0, CaseMs, _ => false);
        await Assert.That(string.Join(",", ranked)).IsEqualTo("a,b,c");
    }

    [Test]
    public async Task The_set_stops_at_half_a_cold_run()
    {
        // 10 + 200 + 4,000 ms fit in 5 s of a 10 s cold run; the 6 s after them would not.
        var set = ColdProbePlan.Within(["fast", "mid", "slow", "killer"], CaseMs, coldRunMs: 10_000);
        await Assert.That(string.Join(",", set)).IsEqualTo("fast,mid,slow");
    }

    [Test]
    public async Task The_first_test_always_runs_however_long_it_takes()
    {
        var set = ColdProbePlan.Within(["killer", "fast"], CaseMs, coldRunMs: 1_000);
        await Assert.That(string.Join(",", set)).IsEqualTo("killer");
    }

    [Test]
    public async Task A_test_with_no_recorded_time_costs_nothing()
    {
        var set = ColdProbePlan.Within(["fast", "unknown", "mid"], CaseMs, coldRunMs: 1_000);
        await Assert.That(set.Length).IsEqualTo(3);
    }

    [Test]
    [Arguments(0.0, 95_000, 10_000)] // no reading yet: the floor
    [Arguments(280.0, 95_000, 10_000)] // Kevlar: 20 × 0.28 s is under the floor
    [Arguments(2_000.0, 95_000, 40_000)] // a slow start scales
    [Arguments(2_000.0, 25_000, 25_000)] // never past the cold run's own hard kill
    public async Task A_probe_worker_gets_far_less_than_the_cold_hard_kill_to_start(double firstReadyMs, int hardKillMs,
        int expected)
    {
        await Assert.That(ColdProbePlan.ReadyTimeoutMs(firstReadyMs, hardKillMs)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(7, 0, false)] // too few misses to judge
    [Arguments(8, 0, true)]
    [Arguments(8, 8, false)] // as many kills as misses: still paying
    [Arguments(11, 0, true)] // Dekaf's resilience suite
    [Arguments(6, 70, false)] // Kevlar
    public async Task The_probe_stops_once_most_tries_miss(int misses, int kills, bool shelved)
    {
        await Assert.That(ColdProbePlan.Shelved(misses, kills)).IsEqualTo(shelved);
    }
}

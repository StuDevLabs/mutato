using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// "baseline green (…)" counts test cases, as the baseline progress line before it does (#574:
/// FluentValidation's progress counted to 843, then the green line said 894). A VSTest theory whose rows aren't
/// discovered one by one is one case with a result per row.
/// </summary>
public class BaselineCountTests
{
    [Test]
    [Arguments(474, 474, "474 tests")] // one result per case
    [Arguments(894, 843, "843 tests, 894 passing results")] // FluentValidation: theory rows report apart
    [Arguments(25072, 25082, "25082 tests, 25072 passing results")] // NodaTime: skipped cases pass nothing
    [Arguments(149, 0, "149 tests")] // MTP cannot count cases up front: the results are all there is
    public async Task Green_baseline_counts_cases_like_its_progress_line(int passed, int cases, string said)
    {
        await Assert.That(RunUi.BaselineCount(passed, cases)).IsEqualTo(said);
    }
}

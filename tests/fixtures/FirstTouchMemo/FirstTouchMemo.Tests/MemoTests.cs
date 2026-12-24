using FirstTouchMemo;
using Xunit.Sdk;
using Xunit.v3;

namespace FirstTouchMemo.Tests;

// One class, so the tests run one after another in a fixed order: A_Values_are_read runs first and fills both
// caches. See ../FirstTouchMemo/Memo.cs for what each test is for.
[TestCaseOrderer(typeof(ByName))]
public class MemoTests
{
    private static int s_passes;

    [Fact]
    public void A_Values_are_read() => _ = Memo.Rate() + Rates.Double();

    [Fact]
    public void B_Rate_is_doubled() => Assert.Equal(120, Memo.Rate());

    [Fact]
    public void C_Double_is_doubled() => Assert.Equal(120, Rates.Double());

    // Holds up the second unmutated pass alone, when the run asks for it: that pass is the only thing that runs this
    // test twice in one process, since it reaches no mutant and so no warm run includes it.
    [Fact]
    public void D_Second_pass_can_be_slow()
    {
        if (Interlocked.Increment(ref s_passes) == 2
            && int.TryParse(Environment.GetEnvironmentVariable("SECOND_PASS_MS"), out var ms))
        {
            Thread.Sleep(ms);
        }
    }
}

public sealed class ByName : ITestCaseOrderer
{
    public IReadOnlyCollection<TTestCase> OrderTestCases<TTestCase>(IReadOnlyCollection<TTestCase> testCases)
        where TTestCase : notnull, ITestCase =>
        testCases.OrderBy(t => t.TestMethodName, StringComparer.Ordinal).ToList();
}

namespace Cli.Tests;

public class BudgetedTestsTests
{
    private static readonly BudgetedTests Abc = new([("a", 1), ("b", 2), ("c", 3)], 100, 50, 0);

    [Test]
    [Arguments("a", "a b c")]
    [Arguments("c", "c a b")]
    [Arguments("other", "a b c")]
    public async Task Starting_with_a_test_moves_it_first_and_keeps_the_rest_in_order(string first, string order) =>
        await Assert.That(string.Join(' ', Abc.StartingWith(first).Uids)).IsEqualTo(order);

    [Test]
    public async Task One_test_alone_keeps_its_own_budget_and_a_stranger_gets_the_whole_runs()
    {
        await Assert.That(Abc.Only("b").Tests).IsEquivalentTo([("b", 2)]);
        await Assert.That(Abc.Only("other").Tests).IsEquivalentTo([("other", 100)]);
        await Assert.That(Abc.Only("b").InactivityMs).IsEqualTo(50);
    }
}

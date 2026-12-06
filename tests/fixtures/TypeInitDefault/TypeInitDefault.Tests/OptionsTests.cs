using TypeInitDefault;
using Xunit.Sdk;
using Xunit.v3;

namespace TypeInitDefault.Tests;

// One class, so the tests run one after another in a fixed order: A_Default_name_is_app runs
// first and builds Default. See ../TypeInitDefault/Options.cs for what each test is for.
[TestCaseOrderer(typeof(ByName))]
public class OptionsTests
{
    [Fact]
    public void A_Default_name_is_app() => Assert.Equal("app", Options.Default.Name);

    [Fact]
    public void B_Own_options_can_relax() => Assert.Equal(0, Parser.Parse("--x", new Options { Strict = false }));

    [Fact]
    public void C_Own_options_keep_their_name() => Assert.Equal("x", new Options { Name = "x" }.Name);

    [Fact]
    public void D_Unknown_option_is_an_error_by_default() => Assert.Equal(1, Parser.Parse("--x"));

    [Fact]
    public void E_A_plain_argument_is_not_an_option() => Assert.Equal(0, Parser.Parse("x"));
}

public sealed class ByName : ITestCaseOrderer
{
    public IReadOnlyCollection<TTestCase> OrderTestCases<TTestCase>(IReadOnlyCollection<TTestCase> testCases)
        where TTestCase : notnull, ITestCase =>
        testCases.OrderBy(t => t.TestMethodName, StringComparer.Ordinal).ToList();
}

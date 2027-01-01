namespace Rewriter.Tests;

/// <summary>A constant that has to stay one gets no schema, and its neighbours that don't keep theirs.</summary>
public class ConstantSlotTests
{
    [Test]
    // The constant converts to the narrow target only because it is a constant.
    [Arguments("sbyte a = 1; a += 15 - 4; return a;", 0)]
    [Arguments("byte? a = 1; a += 15 - 4; return a;", 0)]
    // It fits without the constant conversion, or the operator takes it as it is.
    [Arguments("int a = 1; a += 15 - 4; return a;", 1)]
    [Arguments("long a = 1; a += 15 - 4; return a;", 1)]
    [Arguments("int? a = 1; a += 15 - 4; return a;", 1)]
    [Arguments("sbyte a = 1; a <<= 3 - 1; return a;", 1)]
    [Arguments("string a = \"\"; a += 15 - 4; return a;", 1)]
    [Arguments("DayOfWeek a = 0; a += 15 - 14; return a;", 1)]
    // An array's size is a constant only when an initializer has to match it.
    [Arguments("return new int[2 + 1] { 4, 5, 6 };", 0)]
    [Arguments("return new int[2 + 1];", 1)]
    public async Task A_constant_operand_is_mutated_only_where_it_may_stop_being_one(string body, int mutants)
    {
        var r = Snippets.Rewrite($$"""
            namespace Probe;

            public static class Slots
            {
                public static object? M() { {{body}} }
            }
            """);

        await Snippets.AssertMutatedCompiles(r);
        await Assert.That(r.Catalog.Count(m => m.Category == "Arithmetic")).IsEqualTo(mutants).Because(r.Dump());
    }
}

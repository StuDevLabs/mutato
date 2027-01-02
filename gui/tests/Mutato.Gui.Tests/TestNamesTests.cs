using Mutato.Gui.Model;

namespace Mutato.Gui.Tests;

public sealed class TestNamesTests
{
    [Test]
    [Arguments(
        "SampleLib.Tests.MathsTests.1.1.InRange_is_inclusive(System.Int32, System.Int32, System.Boolean).4.1.0",
        "MathsTests.InRange_is_inclusive(Int32, Int32, Boolean)")]
    [Arguments("Lunr.Tests.TrimmerTests.Trims_both_ends", "TrimmerTests.Trims_both_ends")]
    [Arguments("T.Kills", "T.Kills")]
    [Arguments("Ns.C.M(x: 1.5, s: \"a.b\")", "C.M(x: 1.5, s: \"a.b\")")]
    public async Task A_test_id_loses_its_namespace_and_numbering(string id, string name) =>
        await Assert.That(TestNames.Short(id)).IsEqualTo(name);

    [Test]
    [Arguments("T.Kills", true)]
    [Arguments("0123456789abcdef0123", false)]
    public async Task A_hash_is_no_name(string id, bool readable) =>
        await Assert.That(TestNames.IsReadable(id)).IsEqualTo(readable);
}

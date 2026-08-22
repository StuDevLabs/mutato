using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// What `msbuild -getProperty:` can put on stdout, and which of it is a VALUE. A failed
/// evaluation writes its diagnostic where the value would be, so "parses" is the only
/// thing separating a property read from an error report.
/// </summary>
public class PropertyReadTests
{
    [Test]
    public async Task Several_names_read_the_json_object()
    {
        var ok = BuildTooling.TryReadProps(
            ["TargetFileName", "IntermediateOutputPath"],
            """{"Properties":{"TargetFileName":"a.dll","IntermediateOutputPath":"obj/mutato/"}}""",
            out var values);

        await Assert.That(ok).IsTrue();
        await Assert.That(values).IsEquivalentTo(new[] { "a.dll", "obj/mutato/" });
    }

    [Test]
    public async Task A_name_the_object_omits_reads_as_empty()
    {
        var ok = BuildTooling.TryReadProps(["A", "B"], """{"Properties":{"A":"x"}}""", out var values);

        await Assert.That(ok).IsTrue();
        await Assert.That(values).IsEquivalentTo(new[] { "x", "" });
    }

    [Test]
    public async Task One_name_reads_the_bare_value_msbuild_prints()
    {
        var ok = BuildTooling.TryReadProps(["TargetFramework"], "net10.0", out var values);

        await Assert.That(ok).IsTrue();
        await Assert.That(values).IsEquivalentTo(new[] { "net10.0" });
    }

    [Test]
    public async Task One_name_may_legitimately_be_empty()
    {
        // An unset TargetFrameworks — DetectTfms reads exactly this and falls through.
        var ok = BuildTooling.TryReadProps(["TargetFrameworks"], "", out var values);

        await Assert.That(ok).IsTrue();
        await Assert.That(values).IsEquivalentTo(new[] { "" });
    }

    [Test]
    // The stdout of a broken evaluation, verbatim — this used to reach JsonNode.Parse and
    // surface as "'M' is an invalid start of a value" from inside System.Text.Json.
    [Arguments("MSBUILD : error MSB4025: The project file could not be loaded.")]
    [Arguments("MSBUILD : error MSB1009: Project file does not exist.\nSwitch: /tmp/nope.csproj")]
    [Arguments("")]
    public async Task An_error_report_is_not_a_property_set(string stdout)
    {
        var ok = BuildTooling.TryReadProps(["TargetFileName", "IntermediateOutputPath"], stdout, out var values);

        await Assert.That(ok).IsFalse();
        await Assert.That(values).IsNull();
    }

    [Test]
    public async Task Json_without_a_Properties_object_is_not_a_property_set()
    {
        var ok = BuildTooling.TryReadProps(["A", "B"], """{"Items":{}}""", out _);

        await Assert.That(ok).IsFalse();
    }
}

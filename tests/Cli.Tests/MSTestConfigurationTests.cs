using Mutato.Cli.Setup;

namespace Cli.Tests;

/// <summary>A testconfig.json minimum-expected-tests that is not a whole number of tests is refused as a settings
/// error, the way a malformed file is, rather than escaping as an unexpected exception.</summary>
public class MSTestConfigurationTests
{
    readonly string dir = Directory.CreateTempSubdirectory("mutato-mstest-config-").FullName;

    [After(Test)]
    public void DeleteDir() => Directory.Delete(dir, recursive: true);

    [Test]
    [Arguments("99999999999")]
    [Arguments("-1")]
    [Arguments("\"many\"")]
    [Arguments("1.5")]
    public async Task A_minimum_that_is_not_a_test_count_is_a_settings_error(string value)
    {
        var tests = Path.Combine(dir, "Suite.dll");
        File.WriteAllText(Path.ChangeExtension(tests, ".testconfig.json"),
            $$"""{ "commandLineOptions": { "minimum-expected-tests": {{value}} } }""");

        await Assert.That(() => MSTestConfiguration.Prepare(tests, null, null))
            .Throws<FormatException>()
            .WithMessageContaining("minimum-expected-tests");
    }
}

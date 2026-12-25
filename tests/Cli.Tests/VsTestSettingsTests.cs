using System.Xml.Linq;

namespace Cli.Tests;

/// <summary>The run settings mutato hands VSTest adapters, which vstest.console would otherwise have written.</summary>
public class VsTestSettingsTests
{
    [Test]
    public async Task They_name_the_framework_as_vstest_does()
    {
        // xunit.runner.visualstudio 2.3 reads this with no null check, and finds no tests when it is missing.
        var run = XDocument.Parse(Mutato.VsTestDriver.VsTestDriver.SettingsXml).Root!.Element("RunConfiguration")!;

        await Assert.That((string?)run.Element("TargetFrameworkVersion"))
            .IsEqualTo($".NETCoreApp,Version=v{Environment.Version.Major}.{Environment.Version.Minor}");
    }
}

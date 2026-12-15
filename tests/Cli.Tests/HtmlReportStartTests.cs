using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// The report starts where its page is put in place as markup, as a pull request's Artifacts tab does: its script
/// elements don't run there, but an open <c>details</c> element's toggle handler does, and swaps them for copies that
/// run.
/// </summary>
public class HtmlReportStartTests
{
    [Test]
    public async Task The_starter_follows_every_script_and_stays_inside_its_attribute()
    {
        var html = HtmlReport.Render(new VerdictLedger().Snapshot([]), "Calc.dll", TimeProvider.System);

        var starter = html.IndexOf($"<details open hidden ontoggle=\"{HtmlReport.StartScripts}\"></details>",
            StringComparison.Ordinal);
        await Assert.That(starter).IsGreaterThan(html.LastIndexOf("</script>", StringComparison.Ordinal));
        await Assert.That(HtmlReport.StartScripts).DoesNotContain("\"").And.DoesNotContain("&");
        await Assert.That(HtmlReport.StartScripts).StartsWith("if(!window.REPORT)");
    }
}

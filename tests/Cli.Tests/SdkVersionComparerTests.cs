using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Pins the SDK folder-name ordering FindCsc's newest-SDK fallback sorts by. An
/// off-by-one here silently picks the wrong Roslyn (CS9057), so the prerelease rules
/// get a row each.
/// </summary>
public class SdkVersionComparerTests
{
    static int Compare(string a, string b) => SdkVersionComparer.Instance.Compare(a, b);

    [Test]
    [Arguments("11.0.100-preview.4.1", "11.0.100-preview.5.1")]     // numeric ordinal, not string order
    [Arguments("11.0.100-preview.5.1", "11.0.100-preview.10.1")]    // preview.10 after preview.5 (the string-compare trap)
    [Arguments("11.0.100-preview.10.1", "11.0.100-rc.1.1")]         // label beats ordinal: rc.1 is newer than preview.10
    [Arguments("11.0.100-preview.5.26302.115", "11.0.100")]         // GA outranks any prerelease of its band
    [Arguments("11.0.100-rc.2.1", "11.0.100")]                      // …including an RC
    [Arguments("10.0.404", "11.0.100-preview.1.1")]                 // base version first, prerelease or not
    [Arguments("10.0.100", "10.0.200")]                             // bands within a major
    public async Task Older_sorts_before_newer(string older, string newer)
    {
        await Assert.That(Compare(older, newer)).IsLessThan(0);
        await Assert.That(Compare(newer, older)).IsGreaterThan(0);
    }

    [Test]
    public async Task Full_ordering_of_a_realistic_sdk_directory()
    {
        string[] folders =
        [
            "11.0.100",
            "10.0.200",
            "11.0.100-preview.10.26404.1",
            "11.0.100-preview.4.26210.1",
            "11.0.100-preview.5.26302.115",
            "11.0.100-rc.1.26451.2",
        ];
        var sorted = string.Join(" ", folders.Order(SdkVersionComparer.Instance));
        // Newest-last is the contract: FindCsc takes LastOrDefault.
        await Assert.That(sorted).IsEqualTo(
            "10.0.200 11.0.100-preview.4.26210.1 11.0.100-preview.5.26302.115 11.0.100-preview.10.26404.1 11.0.100-rc.1.26451.2 11.0.100");
    }

    [Test]
    public async Task Malformed_folder_names_sort_lowest_and_never_throw()
    {
        // A stray non-version folder under sdk/ must lose to every real SDK, not crash the scan.
        await Assert.That(Compare("NuGetFallbackFolder", "10.0.100")).IsLessThan(0);
        await Assert.That(SdkVersionComparer.Instance.Compare(null, "10.0.100")).IsLessThan(0);
        await Assert.That(Compare("garbage", "garbage")).IsEqualTo(0);
    }

    [Test]
    public async Task A_shorter_prerelease_tag_sorts_before_its_extension()
    {
        await Assert.That(Compare("11.0.100-preview.5", "11.0.100-preview.5.1")).IsLessThan(0);
        await Assert.That(Compare("11.0.100-preview.5.1", "11.0.100-preview.5.1")).IsEqualTo(0);
    }
}

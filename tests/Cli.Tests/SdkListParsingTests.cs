using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Pins how FindCsc reads `dotnet --list-sdks`. This is the only thing standing between
/// mutato and a wrapper-shim install (asdf, mise): for those the host on PATH is a script
/// with no sdk/ anywhere near it, so the SDK location can only come from the host itself.
/// </summary>
public class SdkListParsingTests
{
    [Test]
    public async Task A_shim_install_reports_an_sdk_directory_nowhere_near_the_host_on_path()
    {
        // Verbatim `~/.asdf/shims/dotnet --list-sdks`: the shims directory it was invoked
        // through appears nowhere in the answer, which is the whole point of asking.
        var sdks = BuildTooling.ParseSdkList("9.0.100 [/home/u/.asdf/installs/dotnet/9.0.100/sdk]\n");

        await Assert.That(sdks["9.0.100"]).IsEqualTo("/home/u/.asdf/installs/dotnet/9.0.100/sdk");
    }

    [Test]
    public async Task Every_listed_sdk_is_kept_so_the_pinned_one_can_be_picked_out()
    {
        var sdks = BuildTooling.ParseSdkList(
            "8.0.404 [/usr/share/dotnet/sdk]\n9.0.100 [/usr/share/dotnet/sdk]\n11.0.100-preview.5.25 [/opt/preview/sdk]\n");

        await Assert.That(string.Join(" ", sdks.Keys)).IsEqualTo("8.0.404 9.0.100 11.0.100-preview.5.25");
        await Assert.That(sdks["11.0.100-preview.5.25"]).IsEqualTo("/opt/preview/sdk");
    }

    // Split on the FIRST " [", never the last: an install path may contain either bracket.
    [Test]
    public async Task An_install_path_with_spaces_and_brackets_survives_intact()
    {
        var sdks = BuildTooling.ParseSdkList(@"9.0.100 [C:\Program Files [x86]\dotnet\sdk]");

        await Assert.That(sdks["9.0.100"]).IsEqualTo(@"C:\Program Files [x86]\dotnet\sdk");
    }

    // Windows line endings, and the blank trailing line every real invocation ends with.
    [Test]
    public async Task Carriage_returns_and_blank_lines_are_not_mistaken_for_entries()
    {
        var sdks = BuildTooling.ParseSdkList("9.0.100 [C:\\dotnet\\sdk]\r\n\r\n");

        await Assert.That(sdks.Count).IsEqualTo(1);
        await Assert.That(sdks["9.0.100"]).IsEqualTo(@"C:\dotnet\sdk");
    }

    // A muxer too old for the verb prints usage text to stderr and exits non-zero, so
    // RunDotnet hands us null. FindCsc still has its beside-the-host fallbacks.
    [Test]
    public async Task A_failed_or_unparseable_query_lists_nothing_rather_than_throwing()
    {
        await Assert.That(BuildTooling.ParseSdkList(null)).IsEmpty();
        await Assert.That(BuildTooling.ParseSdkList("Unknown option: --list-sdks")).IsEmpty();
    }

    // Two roots on PATH can list the same version; last wins, and nothing blows up.
    [Test]
    public async Task A_version_listed_twice_does_not_take_the_run_down()
    {
        var sdks = BuildTooling.ParseSdkList("9.0.100 [/a/sdk]\n9.0.100 [/b/sdk]\n");

        await Assert.That(sdks["9.0.100"]).IsEqualTo("/b/sdk");
    }
}

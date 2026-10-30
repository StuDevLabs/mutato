using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Pins the .NET root search order FindCsc probes for csc.dll. It has to mirror how the
/// Csc task finds its own host (DOTNET_HOST_PATH → PATH), because a root this misses is an
/// SDK mutato cannot compile with even though `dotnet build` in the same shell can. Order
/// is the point, so every expectation is a joined string, not a set.
/// </summary>
public class CandidateDotnetRootsTests
{
    // These describe the Unix layout, which is every OS the engine tests run on.
    const string Host = "dotnet";

    // No real filesystem: `existingFiles` is the whole world, and `links` the only symlinks
    // in it. Without the injected resolver this would read the host's /usr/bin and drift.
    static string Roots(
        Dictionary<string, string?> env,
        string[] existingFiles,
        Dictionary<string, string>? links = null)
    {
        var present = new HashSet<string>(existingFiles);
        return string.Join(" ", BuildTooling.CandidateDotnetRoots(
            k => env.GetValueOrDefault(k),
            present.Contains,
            p => links is not null && links.TryGetValue(p, out var target) ? target : p));
    }

    static string Roots(Dictionary<string, string?> env, params string[] existingFiles) => Roots(
        env,
        existingFiles,
        null);

    static Dictionary<string, string?> Env(
        string? hostPath = null,
        string? dotnetRoot = null,
        params string[] path) => new()
    {
        ["DOTNET_HOST_PATH"] = hostPath,
        ["DOTNET_ROOT"] = dotnetRoot,
        ["PATH"] = string.Join(Path.PathSeparator, path),
    };

    [Test]
    public async Task Host_path_wins_over_every_other_source()
    {
        var roots = Roots(
            Env(hostPath: $"/opt/sdk/{Host}", dotnetRoot: "/manual", path: ["/usr/bin"]),
            $"/opt/sdk/{Host}", $"/manual/{Host}", $"/usr/bin/{Host}");

        await Assert.That(roots).IsEqualTo("/opt/sdk /usr/bin /manual");
    }

    // The regression this search order exists for: a side-by-side install (dotnetup, asdf,
    // a CI tarball) reachable only through PATH, with DOTNET_ROOT unset. The old probe read
    // DOTNET_ROOT and two fixed paths, so this case found nothing and the run died.
    [Test]
    public async Task Path_alone_is_enough_when_no_env_var_points_at_the_sdk()
    {
        var dotnetup = "/home/u/.local/share/dotnetup/dotnet";

        await Assert.That(Roots(Env(path: ["/home/u/.dotnetup", dotnetup, "/usr/bin"]), $"{dotnetup}/{Host}"))
            .IsEqualTo(dotnetup);
    }

    [Test]
    public async Task Path_entries_keep_their_order_and_skip_directories_with_no_host()
    {
        await Assert.That(Roots(Env(path: ["/empty", "/first", "/second"]), $"/first/{Host}", $"/second/{Host}"))
            .IsEqualTo("/first /second");
    }

    [Test]
    public async Task Dotnet_root_is_honoured_but_only_after_the_real_chain()
    {
        await Assert.That(Roots(Env(dotnetRoot: "/manual", path: ["/usr/bin"]), $"/manual/{Host}", $"/usr/bin/{Host}"))
            .IsEqualTo("/usr/bin /manual");
    }

    [Test]
    public async Task A_root_reachable_three_ways_is_listed_once()
    {
        await Assert.That(Roots(Env($"/shared/{Host}", "/shared", "/shared"), $"/shared/{Host}"))
            .IsEqualTo("/shared");
    }

    // sdk/ sits beside the symlink's TARGET, never beside the link, so /usr/bin is not the
    // root — /usr/share/dotnet is. Resolving also collapses it onto the same root the
    // hardcoded fallback would have offered, instead of probing a directory with no sdk/.
    [Test]
    public async Task A_dotnet_on_path_that_is_a_symlink_resolves_to_the_root_it_points_into()
    {
        var roots = Roots(
            Env(path: ["/usr/bin"]),
            [$"/usr/bin/{Host}", $"/usr/share/dotnet/{Host}"],
            new() { [$"/usr/bin/{Host}"] = $"/usr/share/dotnet/{Host}" });

        await Assert.That(roots).IsEqualTo("/usr/share/dotnet");
    }

    // A version manager puts a wrapper SHIM on PATH — an executable script, not a symlink,
    // so there is nothing to resolve and the directory recorded holds shims, not an SDK.
    // It is still a usable host (it execs the real muxer), so it stays first and FindCsc
    // asks IT where its SDKs live rather than looking for sdk/ beside it. See
    // SdkListParsingTests.
    [Test]
    public async Task A_wrapper_shim_on_path_is_kept_as_a_host_even_though_no_sdk_sits_beside_it()
    {
        var shims = "/home/u/.asdf/shims";

        await Assert.That(Roots(Env(path: [shims, "/usr/bin"]), $"{shims}/{Host}")).IsEqualTo(shims);
    }

    [Test]
    public async Task A_host_path_pointing_at_nothing_contributes_no_root()
    {
        await Assert.That(Roots(Env(hostPath: "/gone/dotnet", path: ["/usr/bin"]))).IsEmpty();
    }
}

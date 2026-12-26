using Mutato.Cli.Presentation;

namespace Cli.Tests;

public class BuildProgressTests
{
    [Test]
    public async Task Short_pipe_name_fits_typical_long_unix_temp_dirs()
    {
        var pipe = BuildProgress.ShortPipeName();
        await Assert.That(pipe.Length).IsEqualTo(12);
        // 62-char TMPDIR (e.g. ~/.cache/.../tmp-...) overflows the 107-byte Linux sun_path cap with a 39-char name,
        // but fits comfortably with the 12-char name.
        var longTemp = "/" + new string('a', 61);
        await Assert.That(BuildProgress.SocketPathFits(longTemp, pipe, isWindows: false, isLinux: true)).IsTrue();
        await Assert.That(BuildProgress.SocketPathFits(longTemp, pipe, isWindows: false, isLinux: false)).IsTrue();
    }

    [Test]
    public async Task Oversized_unix_temp_dir_is_rejected_before_binding_socket()
    {
        var pipe = BuildProgress.ShortPipeName();
        var tooLongLinux = "/" + new string('a', 90);
        await Assert.That(BuildProgress.SocketPathFits(tooLongLinux, pipe, isWindows: false, isLinux: true)).IsFalse();
        await Assert.That(BuildProgress.SocketPathFits(tooLongLinux, pipe, isWindows: false, isLinux: false)).IsFalse();
        await Assert.That(BuildProgress.SocketPathFits(tooLongLinux, pipe, isWindows: true, isLinux: false)).IsTrue();
    }
}

using System.Text;
using Mutato.Cli;

namespace Cli.Tests;

/// <summary>
/// Worker.StderrDigest must surface the line that names a crash wherever it sits in a
/// large stderr. The incident (FastEndpoints, #~CoverageCrash): the runtime's crash
/// banner appeared ~9 KB into request-logging noise, and a fixed head/tail window
/// elided exactly the banner. The digest anchors on the .NET host's fixed banners —
/// host markers, not knowledge of any exception type. The CoverageCrash E2E fixture
/// keeps one run pinning the orchestrator wiring (exit 1 + "coverage pass crashed");
/// the anchoring behaviour itself lives here.
/// </summary>
public class StderrDigestTests
{
    [Test]
    public async Task Short_stderr_passes_through_verbatim()
    {
        var err = "System.InvalidOperationException: boom\n   at Target.Method()";
        await Assert.That(Worker.StderrDigest(err)).IsEqualTo(err);
    }

    [Test]
    public async Task Crash_banner_buried_in_noise_anchors_the_digest()
    {
        // The incident shape: ~9 KB of suite logging, THEN the banner + frames.
        var sb = new StringBuilder();
        for (var i = 0; i < 200; i++)
        {
            sb.AppendLine($"info: request {i} handled in 3ms by /api/things/{i}");
        }

        sb.AppendLine("Stack overflow.");
        sb.AppendLine("   at Target.RecurseForever()");
        sb.AppendLine("   at Target.RecurseForever()");
        var digest = Worker.StderrDigest(sb.ToString());

        await Assert.That(digest).Contains("Stack overflow.");
        await Assert.That(digest).Contains("RecurseForever");
        // The elision is announced, never silent…
        await Assert.That(digest).Contains("lines of pre-crash output omitted");
        // …and the noise is actually gone (a head-window implementation would keep it).
        await Assert.That(digest).DoesNotContain("request 0 handled");
    }

    [Test]
    public async Task Banner_detection_is_case_insensitive_and_tolerates_indentation()
    {
        var noise = string.Join(
            '\n',
            Enumerable.Repeat("log line padding the buffer well past the digest threshold", 120));
        var digest = Worker.StderrDigest(noise + "\n   UNHANDLED EXCEPTION: System.Exception: x\n   at A.B()");
        await Assert.That(digest).Contains("UNHANDLED EXCEPTION");
    }

    [Test]
    public async Task Without_a_banner_both_ends_are_kept_and_the_elision_is_announced()
    {
        var err = "FIRST-LINE " + new string('x', 10_000) + " LAST-LINE";
        var digest = Worker.StderrDigest(err);

        await Assert.That(digest).Contains("FIRST-LINE");
        await Assert.That(digest).Contains("LAST-LINE");
        await Assert.That(digest).Contains("chars elided");
        await Assert.That(digest.Length < err.Length).IsTrue();
    }
}

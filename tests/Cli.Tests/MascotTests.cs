using Mutato.Cli;
using SkiaSharp;

namespace Cli.Tests;

/// <summary>
/// The mascot's load-bearing properties, none of which are about how he looks — no CI terminal
/// draws images, so the visual half is unverifiable here by construction.
/// <para>
/// What is left is worth pinning: that the embedded asset survives packaging and decodes, that the
/// resample produces the geometry the protocol headers will claim (a mismatch between the declared
/// s=/v= and the actual byte count renders as garbage on a real terminal), and that the gates hold.
/// </para>
/// </summary>
public class MascotTests
{
    [Test]
    public async Task The_embedded_artwork_is_packaged_and_decodable()
    {
        // Guards the resource name and the csproj EmbeddedResource entry together — both are
        // silent failures that only show up as a missing potato on someone else's machine.
        var art = Mascot.LoadArt();
        await Assert.That(art).IsNotNull();
        await Assert.That(art!.Width).IsGreaterThan(0);
        await Assert.That(art.Height).IsGreaterThan(0);
    }

    [Test]
    [Arguments(160, 192)]
    [Arguments(64, 76)]
    [Arguments(1, 1)]        // degenerate box: must not throw or return null
    public async Task Resampling_yields_exactly_the_requested_geometry(int w, int h)
    {
        // kitty is told s=<w>,v=<h> and then handed image.Bytes; if those disagree the terminal
        // reads past the payload and draws noise. Same numbers, one assertion.
        using var scaled = Mascot.LoadArt()!.Resize(
            new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul),
            new SKSamplingOptions(SKCubicResampler.Mitchell));

        await Assert.That(scaled).IsNotNull();
        await Assert.That(scaled!.Width).IsEqualTo(w);
        await Assert.That(scaled.Height).IsEqualTo(h);
        await Assert.That(scaled.Bytes.Length).IsEqualTo(w * h * 4);
        await Assert.That(scaled.Info.AlphaType).IsEqualTo(SKAlphaType.Unpremul);
    }

    [Test]
    public async Task Resampling_keeps_the_mascot_rather_than_averaging_him_away()
    {
        // Geometry can be right while the pixels are ruined (wrong alpha handling being the
        // classic way), so assert on coverage too: a good chunk of the frame must stay opaque.
        using var scaled = Mascot.LoadArt()!.Resize(
            new SKImageInfo(160, 192, SKColorType.Rgba8888, SKAlphaType.Unpremul),
            new SKSamplingOptions(SKCubicResampler.Mitchell))!;

        var bytes = scaled.Bytes;
        var opaque = 0;
        for (var i = 3; i < bytes.Length; i += 4)
        {
            if (bytes[i] > 200)
            {
                opaque++;
            }
        }

        await Assert.That(opaque).IsGreaterThan(160 * 192 / 10);
    }

    [Test]
    public async Task The_iTerm2_payload_re_encodes_as_a_readable_PNG()
    {
        // iTerm2 refuses raw pixels, so the PNG round-trip is the only thing between the artwork
        // and that terminal. Encode then decode: a corrupt encode fails the decode.
        using var scaled = Mascot.LoadArt()!.Resize(
            new SKImageInfo(64, 76, SKColorType.Rgba8888, SKAlphaType.Unpremul),
            new SKSamplingOptions(SKCubicResampler.Mitchell))!;

        using var data = scaled.Encode(SKEncodedImageFormat.Png, 100);
        await Assert.That(data).IsNotNull();

        var png = data!.ToArray();
        await Assert.That(png[..8]).IsEquivalentTo(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A });

        using var round = SKBitmap.Decode(png);
        await Assert.That(round).IsNotNull();
        await Assert.That(round!.Width).IsEqualTo(64);
        await Assert.That(round.Height).IsEqualTo(76);
    }

    [Test]
    [Arguments("never", false)]
    [Arguments("off", false)]
    [Arguments("0", false)]
    [Arguments("always", true)]
    [Arguments("on", true)]
    [Arguments(null, false)]        // auto — the CI env var this suite runs under forces plain
    [Arguments("nonsense", false)]  // unparseable degrades to auto, never to an error
    public async Task The_plain_gate_beats_every_mode(string? flag, bool _)
    {
        // Whatever the flag says, --plain wins: the mascot must never write escape bytes into
        // output nobody is watching. (`always` skips the capability heuristics, not this.)
        await Assert.That(Mascot.ShouldShow(Mascot.ParseMode(flag), plain: true)).IsFalse();
    }

    [Test]
    public async Task Never_beats_an_otherwise_capable_terminal()
    {
        await Assert.That(Mascot.ShouldShow(Mascot.Mode.Never, plain: false)).IsFalse();
    }

    [Test]
    public async Task Drawing_into_redirected_output_writes_nothing()
    {
        // The byte-stability guarantee, enforced rather than trusted: Write is reachable even when
        // the gate says no (a caller could skip ShouldShow), and under a redirected stdout it must
        // emit nothing rather than a stream of escape bytes.
        //
        // TERM_PROGRAM is forced so protocol detection SUCCEEDS — otherwise this passes merely
        // because the test host looks like a dumb terminal, which is the same green tick an
        // entirely unguarded implementation would get.
        var priorOut = Console.Out;
        var priorTerm = Environment.GetEnvironmentVariable("TERM_PROGRAM");
        try
        {
            Environment.SetEnvironmentVariable("TERM_PROGRAM", "ghostty");
            var sw = new StringWriter();
            Console.SetOut(sw);
            var drew = Mascot.Write(captionMarkup: "[bold]x[/]");
            Console.SetOut(priorOut);

            await Assert.That(drew).IsFalse();
            await Assert.That(sw.ToString()).IsEmpty();
        }
        finally
        {
            Console.SetOut(priorOut);
            Environment.SetEnvironmentVariable("TERM_PROGRAM", priorTerm);
        }
    }

    [Test]
    public async Task The_flag_overrides_the_environment_variable()
    {
        var prior = Environment.GetEnvironmentVariable("MUTATO_MASCOT");
        try
        {
            Environment.SetEnvironmentVariable("MUTATO_MASCOT", "always");
            await Assert.That(Mascot.ParseMode("never")).IsEqualTo(Mascot.Mode.Never);
            await Assert.That(Mascot.ParseMode(null)).IsEqualTo(Mascot.Mode.Always);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUTATO_MASCOT", prior);
        }
    }
}

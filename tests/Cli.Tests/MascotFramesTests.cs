using MascotBake;
using Mutato.Cli;
using SkiaSharp;

namespace Cli.Tests;

/// <summary>
/// The shipped half of the mascot: the CLI plays back frames baked by <c>assets/mascot-bake</c>,
/// fitting each to the terminal's cell box and background in managed code. Skia appears here only
/// as the reference to hold that playback to; it is a test dependency, never the tool's.
/// </summary>
public class MascotFramesTests
{
    [Test]
    [Arguments(160, 178)]
    [Arguments(64, 76)]
    [Arguments(600, 666)] // above the bake size: upsampled, not refused
    [Arguments(1, 1)] // degenerate box: must not throw or return null
    public async Task Playback_yields_exactly_the_requested_geometry(int w, int h)
    {
        // kitty is told s=<w>,v=<h> and then handed the bytes; if those disagree the terminal
        // reads past the payload and draws noise.
        var frame = First(w, h);

        await Assert.That(frame.Width).IsEqualTo(w);
        await Assert.That(frame.Height).IsEqualTo(h);
        await Assert.That(frame.Rgba.Length).IsEqualTo(w * h * 4);
    }

    [Test]
    public async Task The_checked_in_frames_are_what_the_bake_renders_today()
    {
        // The blob is a build product checked in beside its source. Change MascotArt.cs or the
        // schedule without re-running assets/bake-mascot.sh and this fails. The comparison
        // tolerates rasteriser noise between platforms (a few antialiased edge pixels), not an
        // edit: recolouring even the blush moves well over a thousand pixels past the threshold.
        var schedule = MascotBake.Program.Schedule();
        using var frames = MascotFrames.Open();

        await Assert.That(frames.FrameCount).IsEqualTo(schedule.Count);
        await Assert.That(frames.FrameIntervalMs).IsEqualTo(MascotBake.Program.FrameIntervalMs);
        await Assert.That(frames.Width).IsEqualTo(MascotBake.Program.BakeWidth);
        await Assert.That(frames.Height).IsEqualTo(MascotBake.Program.BakeHeight);
        await Assert.That(frames.CanvasWidth).IsEqualTo(MascotArt.CanvasWidth);
        await Assert.That(frames.CanvasHeight).IsEqualTo(MascotArt.CanvasHeight);

        int[] spotChecks = [0, schedule.Count / 4, schedule.Count / 2 - 2, schedule.Count * 2 / 3, schedule.Count - 1];
        for (var i = 0; i < schedule.Count; i++)
        {
            var baked = frames.ReadNextLayers();
            await Assert.That(baked).IsNotNull();
            if (!spotChecks.Contains(i))
            {
                continue;
            }

            var (figure, shadow) = MascotBake.Program.RenderFrame(schedule[i]);
            var off = PixelsOff(Premultiplied(baked!.Value.Figure), Premultiplied(figure), 4) + PixelsOff(
                baked.Value.Shadow,
                shadow,
                1);
            if (off > figure.Length / 4 / 2000)
            {
                Assert.Fail($"frame {i}: {off} pixels differ from today's bake; run assets/bake-mascot.sh");
            }
        }

        await Assert.That(frames.ReadNextLayers()).IsNull();
    }

    [Test]
    [Arguments(160, 178, true)]
    [Arguments(200, 222, true)]
    [Arguments(320, 355, true)]
    [Arguments(320, 355, false)]
    [Arguments(400, 444, false)]
    public async Task Playback_matches_rendering_at_the_target_size(int w, int h, bool opaque)
    {
        // Resampling a bake must not visibly differ from rasterising at the box's own size, which
        // is what the CLI did before the bake. Compared on premultiplied values, since a straight
        // colour under alpha ~0 is meaningless and differs freely.
        SKColor? bg = opaque ? new SKColor(0x2b, 0x2e, 0x38) : null;
        var played = First(w, h, opaque ? new Rgb(0x2b, 0x2e, 0x38) : null);
        using var reference = MascotArt.Render(w, h, MascotArt.Pose.Neutral, bg);
        var want = reference.Bytes;

        double total = 0;
        var far = 0;
        for (var p = 0; p < w * h; p++)
        {
            var worst = 0;
            for (var c = 0; c < 4; c++)
            {
                var a = c == 3 ? played.Rgba[p * 4 + 3] : played.Rgba[p * 4 + c] * played.Rgba[p * 4 + 3] / 255;
                var b = c == 3 ? want[p * 4 + 3] : want[p * 4 + c] * want[p * 4 + 3] / 255;
                worst = Math.Max(worst, Math.Abs(a - b));
                total += Math.Abs(a - b);
            }

            if (worst > 48)
            {
                far++;
            }
        }

        // Resampling a raster softens edges by a fraction of a pixel where Skia's analytic
        // coverage stays crisp, so outline pixels can differ a lot one by one (~0.3% of a
        // 320x355 frame does) while the picture is the same. A misplaced or mis-scaled frame
        // moves every edge: thousands of pixels and a mean several times this bound.
        var mean = total / (w * h * 4);
        await Assert.That(mean).IsLessThan(1.0);
        await Assert.That(far).IsLessThan(w * h / 200);
    }

    [Test]
    public async Task The_performance_is_not_a_slideshow_of_one_slide()
    {
        // A wobble or blink that plays back identically to neutral means the animation silently
        // stopped; most frames must differ from each other at a typical size.
        using var frames = MascotFrames.Open();
        var seen = new HashSet<string>();
        while (frames.RenderNext(160, 178, null) is { } frame)
        {
            seen.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(frame.Rgba)));
        }

        await Assert.That(seen.Count).IsGreaterThan(frames.FrameCount / 2);
    }

    [Test]
    public async Task A_background_colour_makes_every_pixel_opaque()
    {
        // The Ghostty translucency defence: when the terminal reveals its background (OSC 11), the
        // frame is pre-composited over it and nothing translucent is left for the terminal's
        // compositor to amplify. All alpha 255, and the corners are exactly the background.
        var bg = new Rgb(0x2b, 0x2e, 0x38);
        var frame = First(160, 178, bg);

        for (var i = 3; i < frame.Rgba.Length; i += 4)
        {
            if (frame.Rgba[i] != 255)
            {
                Assert.Fail($"translucent pixel (alpha {frame.Rgba[i]}) at byte {i}");
            }
        }

        await Assert.That(frame.At(0, 0, out _)).IsEqualTo(bg);
        await Assert.That(frame.At(159, 0, out _)).IsEqualTo(bg);
    }

    [Test]
    public async Task The_shadow_survives_a_dark_ground()
    {
        // The shadow is the one layer the bake cannot finish: its strength depends on the ground.
        // On a dark background the pool under him must still differ from the ground it lies on.
        var bg = new Rgb(0x28, 0x2c, 0x34);
        var frame = First(320, 355, bg);

        // shadow centre: view (120, 210) -> canvas ((120+8)*1.25, (210+52)*1.25) = (160, 327)
        var atShadow = frame.At(160, 327, out _);
        var delta = Math.Abs(atShadow.R - bg.R) + Math.Abs(atShadow.G - bg.G) + Math.Abs(atShadow.B - bg.B);
        await Assert.That(delta).IsGreaterThan(6);
    }

    [Test]
    public async Task Low_alpha_pixels_keep_their_true_colour()
    {
        // The banded-aura regression, on the shipped path: resampling straight-alpha pixels (or
        // premultiplying into 8 bits) wrecks the colour of the gradient's soft tail, which
        // Ghostty's linear-space blending shows as hard concentric rings. Every translucent pixel
        // of a pure-aura patch must still be the aura's own green.
        var frame = First(320, 355);

        var checked_ = 0;
        for (var y = 84; y < 96; y++)
        {
            for (var x = 135; x < 154; x++) // aura-only patch, clear of leaves, stems and stalk
            {
                var px = frame.At(x, y, out var alpha);
                if (alpha is < 6 or > 250)
                {
                    continue;
                }

                checked_++;
                await Assert.That(Math.Abs(px.R - 120)).IsLessThan(9);
                await Assert.That(Math.Abs(px.G - 220)).IsLessThan(9);
                await Assert.That(Math.Abs(px.B - 40)).IsLessThan(9);
            }
        }

        await Assert.That(checked_).IsGreaterThan(50); // the patch must actually be translucent aura
    }

    [Test]
    public async Task The_frame_payload_encodes_as_a_lossless_PNG()
    {
        // iTerm2 refuses raw pixels, so the hand-rolled PNG writer is the only thing between the
        // artwork and that terminal. Decode it with a real codec, unpremultiplied, and require
        // the exact bytes back: a bad CRC, filter byte or stride fails the decode or the compare.
        var frame = First(64, 76);
        var png = Png.Encode(frame);

        using var codec = SKCodec.Create(new SKMemoryStream(png));
        await Assert.That(codec).IsNotNull();
        var info = new SKImageInfo(64, 76, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var decoded = new SKBitmap(info);
        await Assert.That(codec!.GetPixels(info, decoded.GetPixels())).IsEqualTo(SKCodecResult.Success);
        // Byte for byte, in order: an equivalence check ignores order, and a PNG with its rows
        // shuffled or its channels swapped holds the same multiset of bytes.
        await Assert.That(decoded.Bytes.AsSpan().SequenceEqual(frame.Rgba)).IsTrue();
    }

    private static MascotFrame First(int w, int h, Rgb? background = null)
    {
        using var frames = MascotFrames.Open();
        return frames.RenderNext(w, h, background)!;
    }

    /// <summary>Straight RGBA with each colour scaled by its alpha: under an alpha near zero the straight colour is
    /// arbitrary, and differs between platforms.</summary>
    private static byte[] Premultiplied(byte[] rgba)
    {
        var scaled = (byte[])rgba.Clone();
        for (var i = 0; i < scaled.Length; i++)
        {
            if (i % 4 != 3)
            {
                scaled[i] = (byte)(scaled[i] * scaled[i | 3] / 255);
            }
        }

        return scaled;
    }

    /// <summary>Pixels where any channel is more than 16 apart.</summary>
    private static int PixelsOff(byte[] a, byte[] b, int channels)
    {
        var off = 0;
        for (var p = 0; p < a.Length / channels; p++)
        {
            for (var c = 0; c < channels; c++)
            {
                if (Math.Abs(a[p * channels + c] - b[p * channels + c]) > 16)
                {
                    off++;
                    break;
                }
            }
        }

        return off;
    }
}

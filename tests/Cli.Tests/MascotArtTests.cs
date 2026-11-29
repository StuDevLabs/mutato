using MascotBake;
using SkiaSharp;

namespace Cli.Tests;

/// <summary>
/// The artwork's load-bearing properties, at bake time: <c>assets/mascot-bake</c> draws him with
/// SkiaSharp and bakes the frames the CLI embeds, so these hold the drawing code itself. None of
/// them are about how he looks (no CI terminal draws images): that the render produces the
/// geometry asked for, that a pose actually reaches the pixels (a wobble or blink that renders
/// identically to neutral means the animation silently became a slideshow of one slide), and that
/// the precision and background rules hold. The shipped playback is <see cref="MascotFramesTests"/>.
/// </summary>
public class MascotArtTests
{
    [Test]
    [Arguments(160, 192)]
    [Arguments(64, 76)]
    [Arguments(1, 1)] // degenerate box: must not throw or return null
    public async Task Rendering_yields_exactly_the_requested_geometry(int w, int h)
    {
        // kitty is told s=<w>,v=<h> and then handed frame.Bytes; if those disagree the terminal
        // reads past the payload and draws noise. Same numbers, one assertion. Straight alpha is
        // part of the same contract: f=32 means non-premultiplied, and a premul leak here renders
        // as darkened translucency on every terminal.
        using var frame = MascotArt.Render(w, h, MascotArt.Pose.Neutral);

        await Assert.That(frame).IsNotNull();
        await Assert.That(frame.Width).IsEqualTo(w);
        await Assert.That(frame.Height).IsEqualTo(h);
        await Assert.That(frame.Bytes.Length).IsEqualTo(w * h * 4);
        await Assert.That(frame.Info.AlphaType).IsEqualTo(SKAlphaType.Unpremul);
    }

    [Test]
    public async Task Rendering_draws_the_mascot_rather_than_a_blank_frame()
    {
        // Geometry can be right while the pixels are missing (a transform that flings the art off
        // canvas being the classic way), so assert on coverage: a good chunk of the frame must be
        // opaque potato, not transparent background.
        await Assert.That(OpaquePixels(MascotArt.Pose.Neutral)).IsGreaterThan(160 * 192 / 10);
    }

    [Test]
    public async Task Every_pose_axis_reaches_the_pixels()
    {
        // Each Pose field must visibly change the render, or the animation loop is emitting ~40
        // identical frames and nobody notices except the user who was promised a blink.
        var neutral = Bytes(MascotArt.Pose.Neutral);

        await Assert.That(Bytes(new MascotArt.Pose(3f, 1f, 1f)).AsSpan().SequenceEqual(neutral)).IsFalse();
        await Assert.That(Bytes(new MascotArt.Pose(0f, 0.1f, 1f)).AsSpan().SequenceEqual(neutral)).IsFalse();
        await Assert.That(Bytes(new MascotArt.Pose(0f, 1f, 0.1f)).AsSpan().SequenceEqual(neutral)).IsFalse();
    }

    [Test]
    public async Task A_blink_squashes_the_eye_not_the_potato()
    {
        // The squash is centred on the eye, so a blink must not move the body: the frames may
        // differ only near the eye. Cheap proxy: the opaque-pixel count barely changes (the eye
        // whites close, everything else stays put), where a whole-figure squash would erase rows.
        var neutral = OpaquePixels(MascotArt.Pose.Neutral);
        var blink = OpaquePixels(new MascotArt.Pose(0f, 0.1f, 0.1f));

        await Assert.That(Math.Abs(neutral - blink)).IsLessThan(neutral / 10);
    }

    [Test]
    public async Task Low_alpha_pixels_keep_their_true_colour()
    {
        // The banded-aura regression, pinned. On an 8-bit premul surface the colour channels hold
        // only alpha+1 levels, so the gradient's soft tail unpremultiplies to colours up to ~30
        // off true — invisible to an sRGB compositor, hard concentric rings under Ghostty's
        // linear-space blending. The F16 render surface exists to make this pass; sample a patch
        // of pure aura and require every translucent pixel to still be the aura's own green.
        using var frame = MascotArt.Render(320, 355, MascotArt.Pose.Neutral);

        var checked_ = 0;
        for (var y = 84; y < 96; y++)
        {
            for (var x = 135; x < 154; x++) // aura-only patch, clear of leaves, stems and stalk
            {
                var px = frame.GetPixel(x, y);
                if (px.Alpha is < 6 or > 250)
                {
                    continue;
                }

                checked_++;
                await Assert.That(Math.Abs(px.Red - 120)).IsLessThan(9);
                await Assert.That(Math.Abs(px.Green - 220)).IsLessThan(9);
                await Assert.That(Math.Abs(px.Blue - 40)).IsLessThan(9);
            }
        }

        await Assert.That(checked_).IsGreaterThan(50); // the patch must actually be translucent aura
    }

    [Test]
    public async Task A_background_colour_makes_every_pixel_opaque()
    {
        // The Ghostty translucency defence: when the terminal reveals its background (OSC 11), the
        // frame is pre-composited over it and nothing translucent is left for the terminal's
        // compositor to amplify. All alpha 255, and the corners are exactly the background.
        var bg = new SKColor(0x2b, 0x2e, 0x38);
        using var frame = MascotArt.Render(160, 178, MascotArt.Pose.Neutral, bg);

        var bytes = frame.Bytes;
        for (var i = 3; i < bytes.Length; i += 4)
        {
            if (bytes[i] != 255)
            {
                Assert.Fail($"translucent pixel (alpha {bytes[i]}) at byte {i}");
            }
        }

        await Assert.That(frame.GetPixel(0, 0)).IsEqualTo(bg);
        await Assert.That(frame.GetPixel(159, 0)).IsEqualTo(bg);
    }

    [Test]
    public async Task The_shadow_survives_a_dark_ground()
    {
        // The site's 12% shadow blends to within a rounding error of a dark background — correct
        // and invisible. The pre-composited path deepens it with falling ground luminance; assert
        // the pool under him actually differs from the ground it lies on.
        var bg = new SKColor(0x28, 0x2c, 0x34);
        using var frame = MascotArt.Render(320, 355, MascotArt.Pose.Neutral, bg);

        // shadow centre: view (120, 210) -> canvas ((120+8)*1.25, (210+52)*1.25) = (160, 327)
        var atShadow = frame.GetPixel(160, 327);
        var delta = Math.Abs(atShadow.Red - bg.Red) + Math.Abs(atShadow.Green - bg.Green) + Math.Abs(
            atShadow.Blue - bg.Blue);
        await Assert.That(delta).IsGreaterThan(6);
    }

    [Test]
    public async Task The_same_pose_renders_the_same_bytes()
    {
        // Determinism is what makes the final neutral frame land exactly the resting artwork —
        // and it is the property that would break first if the drawing ever grew hidden state.
        var pose = new MascotArt.Pose(1.5f, 0.55f, 1f);

        await Assert.That(Bytes(pose).AsSpan().SequenceEqual(Bytes(pose))).IsTrue();
    }

    private static byte[] Bytes(MascotArt.Pose pose)
    {
        using var frame = MascotArt.Render(160, 192, pose);
        return frame.Bytes;
    }

    private static int OpaquePixels(MascotArt.Pose pose)
    {
        var bytes = Bytes(pose);
        var opaque = 0;
        for (var i = 3; i < bytes.Length; i += 4)
        {
            if (bytes[i] > 200)
            {
                opaque++;
            }
        }

        return opaque;
    }
}

using SkiaSharp;

namespace MascotBake;

/// <summary>
/// The mascot artwork as Skia draw calls — a faithful port of <c>assets/mutato-mascot.svg</c>
/// (itself the static copy of the website's <c>Mascot.astro</c>), parameterised by exactly the two
/// things the site animates: the idle wobble and the eye blinks. Path data, colours, stroke widths
/// and paint order are transplanted verbatim from the SVG so the terminal potato and the website
/// potato stay the same potato.
/// <para>
/// Being procedural is what buys the animation: a pre-rendered PNG can only ever be scaled, but
/// draw calls can wobble the figure and squash the eyes per frame. It also deletes the
/// pre-render step the PNG needed (SkiaSharp's core package has no SVG support, so the old asset
/// was rasterised offline by a node script).
/// </para>
/// <para>
/// It runs at bake time only. <see cref="Program"/> renders every animation frame once, as layers,
/// into the compressed blob the CLI embeds (<c>MascotFrames</c> in Mutato.Cli), so the shipped tool
/// carries no SkiaSharp and no native library: that was ~12 MB per RID package, plus a 100 MB
/// native pdb on Windows, for a splash screen.
/// </para>
/// </summary>
public static class MascotArt
{
    /// <summary>The SVG viewBox is "0 -52 240 284": x spans 0..240, y spans -52..232 (the bonus
    /// eye on its stalk pokes above y=0).</summary>
    private const float ViewWidth = 240f;
    private const float ViewHeight = 284f;
    private const float ViewTop = -52f;

    /// <summary>Swing room for the wobble. The SVG's leaves reach the viewBox edges, so at ±3° the
    /// outermost tips rotate ~6 units past them — on the website that clips invisibly against the
    /// page background, in a terminal it clips against a hard image edge mid-sway. Eight units each
    /// side clears it, stroke width included.</summary>
    private const float WobblePad = 8f;

    /// <summary>The drawable region <see cref="Render"/> maps into a pixel box: the viewBox plus
    /// the wobble padding. Callers derive the terminal cell box from this aspect ratio.</summary>
    public const float CanvasWidth = ViewWidth + 2 * WobblePad;
    public const float CanvasHeight = ViewHeight;

    private static readonly SKColor Outline = new(0x23, 0x20, 0x1c);
    private static readonly SKColor StemGreen = new(0x2f, 0x8c, 0x3c);
    private static readonly SKColor LeafGreen = new(0x3f, 0xa3, 0x4d);
    private static readonly SKColor BodyGold = new(0xe7, 0xa9, 0x4e);

    private static readonly SKPath[] SproutStems =
    [
        SKPath.ParseSvgPathData("M96 44 C88 20 74 12 60 16")!,
        SKPath.ParseSvgPathData("M150 50 C160 30 178 26 190 32")!,
        SKPath.ParseSvgPathData("M62 96 C40 90 28 96 24 108")!,
        SKPath.ParseSvgPathData("M196 118 C214 112 222 122 220 134")!,
    ];

    private static readonly SKPath[] Leaves =
    [
        SKPath.ParseSvgPathData("M60 16 C46 6 30 14 34 30 C50 34 60 26 60 16 Z")!,
        SKPath.ParseSvgPathData("M190 32 C204 24 218 34 212 48 C198 50 190 42 190 32 Z")!,
        SKPath.ParseSvgPathData("M24 108 C10 104 2 116 10 128 C22 126 26 118 24 108 Z")!,
        SKPath.ParseSvgPathData("M220 134 C234 130 240 142 232 152 C222 150 218 142 220 134 Z")!,
    ];

    private static readonly SKPath StalkStem = SKPath.ParseSvgPathData("M122 42 C118 20 130 0 140 -12")!;
    private static readonly SKPath Body = SKPath.ParseSvgPathData(
        "M52 128 C40 84 68 46 122 42 C166 39 202 66 198 116 C195 158 156 190 108 186 C70 183 62 164 52 128 Z")!;
    private static readonly SKPath Smile = SKPath.ParseSvgPathData("M99 166 Q124 190 149 166")!;

    /// <summary>One animation frame's worth of state, in the site's terms: the CSS wobble is a
    /// whole-figure rotate (±3°) and each blink is a vertical squash of an eye group towards its
    /// own centre (scaleY 1 → 0.1 → 1).</summary>
    public readonly record struct Pose(float WobbleDegrees, float MainEyeScaleY, float StalkEyeScaleY)
    {
        public static readonly Pose Neutral = new(0f, 1f, 1f);
    }

    /// <summary>Rasterises the mascot at the given pixel size. The caller owns the bitmap, which
    /// is straight (non-premultiplied) 8-bit RGBA: kitty's f=32 takes those bytes verbatim, and
    /// PNG encodes correctly from them for iTerm2.
    /// <para>
    /// Drawing happens on a premultiplied HALF-FLOAT surface, and the F16 is load-bearing, not a
    /// nicety. An SKCanvas only composites correctly onto premul, and 8-bit premul storage is
    /// where the aura died: at alpha a the colour channels can only hold a+1 distinct levels, so
    /// unpremultiplying the gradient's soft tail (alpha 40 and below) yields colours up to ~30/255
    /// off true — measured. An sRGB-space compositor cancels that error on the way back down,
    /// which is why local previews looked smooth, but Ghostty blends in linear space where it
    /// renders as hard concentric bands with colour-fringed edges. F16 premul keeps the precision;
    /// the conversion to straight 8-bit at the end is then exact to the half-float's resolution.
    /// </para>
    /// <para>
    /// The art is uniform-scaled to FIT the box, never stretched to fill it. The caller's box is a
    /// whole number of terminal cells while the art's ideal height almost never is, and kitty
    /// stretches the transmitted image to exactly the declared cell area — so filling the box would
    /// bake the row-rounding error into his proportions (a visibly taller potato at some cell
    /// sizes). The remainder becomes a sliver of transparent letterbox instead: bottom-anchored so
    /// the ground line stays put, centred horizontally.
    /// </para></summary>
    /// <param name="background">When given, the mascot is pre-composited over this colour and
    /// every pixel ships fully opaque. This exists because Ghostty displays kitty-image
    /// translucency far stronger than authored (measured across every element: the alpha-0.12
    /// shadow renders like ~0.6, the 0.42 aura like a solid disc) while opaque pixels are immune —
    /// so when the terminal will tell us its background (OSC 11), we do the compositing ourselves
    /// in verified sRGB math and hand it nothing translucent to ruin. Null keeps the transparent
    /// render for terminals that do not answer.</param>
    public static SKBitmap Render(int pixelWidth, int pixelHeight, Pose pose, SKColor? background = null) =>
        Render(pixelWidth, pixelHeight, pose, background, Layers.Shadow | Layers.Figure, shadowAlpha: null);

    /// <summary>Which elements <see cref="Render(int, int, Pose, SKColor?, Layers, byte?)"/> draws.
    /// The bake splits the shadow from the figure because the shadow's strength is the one thing
    /// that depends on the terminal's background, and that is only known at runtime.</summary>
    [Flags]
    public enum Layers
    {
        Shadow = 1,
        Figure = 2,
    }

    /// <summary>The ground shadow's colour; its alpha is <see cref="ShadowAlpha"/>.</summary>
    public static readonly SKColor ShadowColour = new(35, 32, 28);

    /// <summary>
    /// The site's 12% shadow darkening is authored for a light page and blends to within a
    /// rounding error of an already-dark terminal background: a vanished shadow, not a subtle one.
    /// When the background is known (the pre-composited path), the shadow deepens as the ground's
    /// luminance falls; on a light ground this converges to the site's own value. The CLI repeats
    /// this formula at runtime (MascotFrames.ShadowAlpha), since the bake cannot know the ground.
    /// </summary>
    public static byte ShadowAlpha(SKColor? background)
    {
        if (background is not { } ground)
        {
            return 31;
        }

        var luminance = (0.2126f * ground.Red + 0.7152f * ground.Green + 0.0722f * ground.Blue) / 255f;
        return (byte)(31 + (1f - luminance) * 65f);
    }

    /// <summary>Renders the chosen layers. <paramref name="shadowAlpha"/> overrides the shadow's
    /// alpha: the bake draws it at 255 so the layer's alpha channel is pure coverage.</summary>
    public static SKBitmap Render(
        int pixelWidth,
        int pixelHeight,
        Pose pose,
        SKColor? background,
        Layers layers,
        byte? shadowAlpha)
    {
        using var premul = new SKBitmap(
            new SKImageInfo(pixelWidth, pixelHeight, SKColorType.RgbaF16, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(premul))
        {
            canvas.Clear(background ?? SKColors.Transparent);
            var scale = MathF.Min(pixelWidth / CanvasWidth, pixelHeight / CanvasHeight);
            canvas.Translate((pixelWidth - CanvasWidth * scale) / 2f, pixelHeight - CanvasHeight * scale);
            canvas.Scale(scale);
            canvas.Translate(WobblePad, -ViewTop);
            Draw(canvas, pose, layers, shadowAlpha ?? ShadowAlpha(background));
            canvas.Flush();
        }

        var straight = new SKBitmap(
            new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var src = premul.PeekPixels();
        if (src is null || !src.ReadPixels(straight.Info, straight.GetPixels(), straight.RowBytes))
        {
            throw new InvalidOperationException("premul->straight conversion failed");
        }

        return straight;
    }

    /// <summary>Draws in viewBox coordinates, elements in the SVG's document order (paint order is
    /// meaning: the body overlaps the sprout stems, the eyes ride on the body).</summary>
    private static void Draw(SKCanvas canvas, Pose pose, Layers layers, byte shadowAlpha)
    {
        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var stroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round
        };

        // ground shadow — outside the wobble on purpose: a cast shadow lies flat on the ground and
        // slides sideways under the sway; rotating it with the body reads as the floor rocking.
        // The slide tracks the body's centre of mass, ~118 units above the wobble pivot. Its
        // strength scales with the ground, see ShadowAlpha.
        if (layers.HasFlag(Layers.Shadow))
        {
            fill.Color = ShadowColour.WithAlpha(shadowAlpha);
            canvas.Save();
            canvas.Translate(118f * MathF.Sin(pose.WobbleDegrees * MathF.PI / 180f), 0f);
            canvas.DrawOval(120, 210, 78, 15, fill);
            canvas.Restore();
        }

        if (!layers.HasFlag(Layers.Figure))
        {
            return;
        }

        // Everything else wobbles together about bottom-centre, like the site's figure group.
        canvas.Save();
        canvas.RotateDegrees(pose.WobbleDegrees, ViewWidth / 2, ViewHeight + ViewTop);

        // aura + orbit ring. The aura runs at the site's exact stop opacities: verified pixel-along-
        // side-pixel that Skia's source-over produces the same glow a browser does over the same
        // dark background. (An earlier "dial it down" halved these alphas, which is the one thing
        // this gradient cannot survive on dark — half of 0.42 lands on desaturated olive mud, not a
        // fainter glow. Full strength or nothing.)
        // The aura gets its own paint, not the shared fill: Skia modulates a shader by the paint
        // COLOUR's alpha, and the shared paint's colour is whatever the previous element set it to
        // (the shadow's alpha-31 grey once rode along here, silently rendering the whole aura at
        // 12% — the banded near-invisible glow took two wrong fixes to trace back to this line).
        using (var aura = SKShader.CreateRadialGradient(
            new SKPoint(120, 112), 130,
            [new SKColor(120, 220, 40, 107), new SKColor(120, 220, 40, 36), new SKColor(120, 220, 40, 0)],
            [0f, 0.55f, 1f],
            SKShaderTileMode.Clamp,
            SKMatrix.CreateScale(1f, 128f / 130f, 120, 112))) // rx 130, ry 128: barely elliptical
        using (var auraPaint = new SKPaint { IsAntialias = true, Shader = aura })
        {
            canvas.DrawOval(120, 112, 130, 128, auraPaint);
        }

        stroke.Color = StemGreen.WithAlpha(128);
        stroke.StrokeWidth = 3;
        canvas.Save();
        canvas.RotateDegrees(-16, 118, 120);
        canvas.DrawOval(118, 120, 118, 56, stroke);
        canvas.Restore();

        fill.Color = LeafGreen;
        canvas.DrawCircle(22, 80, 4.5f, fill);
        canvas.DrawCircle(214, 150, 4f, fill);
        canvas.DrawCircle(202, 60, 3.4f, fill);
        canvas.DrawCircle(30, 172, 3f, fill);

        // leafy sprouts
        stroke.Color = StemGreen;
        stroke.StrokeWidth = 7;
        foreach (var stem in SproutStems)
        {
            canvas.DrawPath(stem, stroke);
        }

        stroke.Color = Outline;
        stroke.StrokeWidth = 4;
        fill.Color = LeafGreen;
        foreach (var leaf in Leaves)
        {
            canvas.DrawPath(leaf, fill);
            canvas.DrawPath(leaf, stroke);
        }

        // bonus eye on a stalk
        stroke.Color = StemGreen;
        stroke.StrokeWidth = 7;
        canvas.DrawPath(StalkStem, stroke);

        canvas.Save();
        canvas.Scale(1f, pose.StalkEyeScaleY, 143, -18);
        DrawEye(canvas, fill, stroke, cx: 143, cy: -18, radius: 16, outlineWidth: 5,
            pupilX: 146, pupilY: -15, pupilRadius: 7, glintX: 143, glintY: -18, glintRadius: 2.6f);
        canvas.Restore();

        // body
        fill.Color = BodyGold;
        canvas.DrawPath(Body, fill);
        stroke.Color = Outline;
        stroke.StrokeWidth = 6;
        canvas.DrawPath(Body, stroke);

        fill.Color = new SKColor(0xff, 0x9a, 0x7a, 179); // blush, opacity .7
        canvas.DrawOval(82, 152, 11, 6.5f, fill);
        canvas.DrawOval(166, 152, 11, 6.5f, fill);

        // main eye
        canvas.Save();
        canvas.Scale(1f, pose.MainEyeScaleY, 124, 110);
        DrawEye(canvas, fill, stroke, cx: 124, cy: 110, radius: 37, outlineWidth: 6,
            pupilX: 124, pupilY: 112, pupilRadius: 16, glintX: 116, glintY: 104, glintRadius: 5.5f);
        canvas.Restore();

        // smile
        stroke.Color = Outline;
        stroke.StrokeWidth = 6;
        canvas.DrawPath(Smile, stroke);

        canvas.Restore();
    }

    /// <summary>White of the eye with its outline, the pupil, and the glint — three circles, all at
    /// the SVG's own coordinates (the pupil/glint offsets differ between the two eyes, so they are
    /// data, not a formula).</summary>
    private static void DrawEye(SKCanvas canvas, SKPaint fill, SKPaint stroke,
        float cx, float cy, float radius, float outlineWidth,
        float pupilX, float pupilY, float pupilRadius, float glintX, float glintY, float glintRadius)
    {
        fill.Color = SKColors.White;
        canvas.DrawCircle(cx, cy, radius, fill);
        stroke.Color = Outline;
        stroke.StrokeWidth = outlineWidth;
        canvas.DrawCircle(cx, cy, radius, stroke);

        fill.Color = Outline;
        canvas.DrawCircle(pupilX, pupilY, pupilRadius, fill);
        fill.Color = SKColors.White;
        canvas.DrawCircle(glintX, glintY, glintRadius, fill);
    }
}

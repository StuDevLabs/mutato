using System.Buffers.Binary;
using System.IO.Compression;

namespace Mutato.Cli;

/// <summary>An 8-bit sRGB colour: the terminal background OSC 11 reports.</summary>
internal readonly record struct Rgb(byte R, byte G, byte B);

/// <summary>A frame ready to transmit: straight (non-premultiplied) 8-bit RGBA, row-major.</summary>
internal sealed class MascotFrame(int width, int height, byte[] rgba)
{
    public int Width
    {
        get;
    } = width;
    public int Height
    {
        get;
    } = height;
    public byte[] Rgba
    {
        get;
    } = rgba;

    public Rgb At(int x, int y, out byte alpha)
    {
        var i = (y * Width + x) * 4;
        alpha = Rgba[i + 3];
        return new Rgb(Rgba[i], Rgba[i + 1], Rgba[i + 2]);
    }
}

/// <summary>
/// The init mascot's animation, pre-rendered at bake time (<c>assets/mascot-bake</c>, which holds
/// the artwork as SkiaSharp draw calls) and embedded as <c>Assets/mascot-frames.bin</c>; the blob
/// format is documented on that project's <c>Program</c>. Baking is what keeps SkiaSharp out of
/// the tool: its native library was ~12 MB of every RID package, plus a 100 MB pdb on Windows,
/// for a once-per-repo splash.
/// <para>
/// What the bake cannot know is done here, in managed code, per frame: the size (the terminal's
/// cell box), the background (OSC 11), and therefore the shadow's strength. Each frame is
/// area-resampled from the bake size to the exact box in premultiplied float, so edges and the
/// aura's soft tail average correctly. That is the same reason the render surface used to be
/// half-float: unpremultiplying 8-bit premul at low alpha is off by up to ~30/255, which Ghostty's
/// linear-space blending shows as hard concentric bands. Then the shadow and figure are
/// composited over the background in sRGB math, the same arithmetic Skia's legacy blending did.
/// </para>
/// </summary>
internal sealed class MascotFrames : IDisposable
{
    private const string ResourceName = "Mutato.Cli.Assets.mascot-frames.bin";
    private const int HeaderBytes = 20;

    /// <summary>The ground shadow's colour; its alpha comes from <see cref="ShadowAlpha"/>.</summary>
    private static readonly Rgb ShadowColour = new(35, 32, 28);

    private readonly Stream _source;
    private readonly BrotliStream _frames;
    private readonly byte[] _figure;
    private readonly byte[] _shadow;
    private int _read;

    private MascotFrames(Stream source)
    {
        _source = source;
        Span<byte> header = stackalloc byte[HeaderBytes];
        source.ReadExactly(header);
        if (!header[..4].SequenceEqual("MTMF"u8) || BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) != 1)
        {
            throw new InvalidDataException("mascot-frames.bin: unknown format");
        }

        Width = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        Height = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
        FrameCount = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
        FrameIntervalMs = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]);
        CanvasWidth = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
        CanvasHeight = BinaryPrimitives.ReadUInt16LittleEndian(header[16..]);
        _figure = new byte[Width * Height * 4];
        _shadow = new byte[Width * Height];
        _frames = new BrotliStream(source, CompressionMode.Decompress);
    }

    /// <summary>Opens the embedded animation. Frames decode sequentially, one at a time, in play
    /// order; frame 0 is the neutral pose, which is also the settled frame.</summary>
    public static MascotFrames Open() =>
        new(typeof(MascotFrames).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"missing embedded resource {ResourceName}"));

    /// <summary>Bake size in pixels.</summary>
    public int Width
    {
        get;
    }

    public int Height
    {
        get;
    }

    public int FrameCount
    {
        get;
    }

    public int FrameIntervalMs
    {
        get;
    }

    /// <summary>The art's own canvas, in its units: what callers derive the cell box's aspect from.</summary>
    public float CanvasWidth
    {
        get;
    }

    public float CanvasHeight
    {
        get;
    }

    public int AnimationMs => FrameCount * FrameIntervalMs;

    /// <summary>Decodes the next frame and renders it into a <paramref name="pixelWidth"/> x
    /// <paramref name="pixelHeight"/> box. Null once every frame has been read.</summary>
    public MascotFrame? RenderNext(int pixelWidth, int pixelHeight, Rgb? background) =>
        Advance() ? Render(pixelWidth, pixelHeight, background) : null;

    /// <summary>The next frame's layers exactly as baked (figure RGBA, shadow coverage), for the
    /// test that holds the checked-in blob to what the bake project renders today.</summary>
    internal (byte[] Figure, byte[] Shadow)? ReadNextLayers() =>
        Advance() ? ((byte[])_figure.Clone(), (byte[])_shadow.Clone()) : null;

    private bool Advance()
    {
        if (_read == FrameCount)
        {
            return false;
        }

        _frames.ReadExactly(_figure);
        _frames.ReadExactly(_shadow);
        _read++;
        return true;
    }

    /// <summary>
    /// The site's 12% shadow darkening is authored for a light page and blends to within a
    /// rounding error of an already-dark terminal background: a vanished shadow, not a subtle one.
    /// With the background known, the shadow deepens as the ground's luminance falls; on a light
    /// ground this converges to the site's own value. The same formula as the bake's
    /// <c>MascotArt.ShadowAlpha</c>.
    /// </summary>
    public static byte ShadowAlpha(Rgb? background)
    {
        if (background is not { } ground)
        {
            return 31;
        }

        var luminance = (0.2126f * ground.R + 0.7152f * ground.G + 0.0722f * ground.B) / 255f;
        return (byte)(31 + (1f - luminance) * 65f);
    }

    /// <summary>
    /// Fits the canvas into the box uniformly, bottom-anchored and centred, never stretched: the
    /// box is a whole number of terminal cells while the art's ideal height almost never is, and
    /// kitty stretches the image to exactly the declared cell area, so filling the box would bake
    /// the row-rounding error into his proportions. The remainder is a sliver of letterbox.
    /// </summary>
    private MascotFrame Render(int pixelWidth, int pixelHeight, Rgb? background)
    {
        // Pixel p of an image fitted at scale s maps to canvas unit (p - offset) / s, so a target
        // pixel maps to bake pixels by one affine step per axis.
        var targetScale = MathF.Min(pixelWidth / CanvasWidth, pixelHeight / CanvasHeight);
        var bakeScale = MathF.Min(Width / CanvasWidth, Height / CanvasHeight);
        var ratio = bakeScale / targetScale;
        var cols = Taps.For(
            pixelWidth, Width, ratio, (pixelWidth - CanvasWidth * targetScale) / 2f, (Width - CanvasWidth * bakeScale) / 2f);
        var rows = Taps.For(
            pixelHeight, Height, ratio, pixelHeight - CanvasHeight * targetScale, Height - CanvasHeight * bakeScale);

        // Horizontal pass over premultiplied channels plus shadow coverage (5 floats a pixel).
        const int C = 5;
        var wide = new float[pixelWidth * Height * C];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < pixelWidth; x++)
            {
                float r = 0, g = 0, b = 0, a = 0, k = 0;
                foreach (var (i, w) in cols[x])
                {
                    var p = y * Width + i;
                    var pa = _figure[p * 4 + 3] * (w / 255f);
                    r += _figure[p * 4] * pa;
                    g += _figure[p * 4 + 1] * pa;
                    b += _figure[p * 4 + 2] * pa;
                    a += pa;
                    k += _shadow[p] * w;
                }

                var o = (y * pixelWidth + x) * C;
                wide[o] = r / 255f;
                wide[o + 1] = g / 255f;
                wide[o + 2] = b / 255f;
                wide[o + 3] = a;
                wide[o + 4] = k / 255f;
            }
        }

        var shadowAlpha = ShadowAlpha(background) / 255f;
        var (sr, sg, sb) = (ShadowColour.R / 255f, ShadowColour.G / 255f, ShadowColour.B / 255f);
        var (br, bg, bb) = background is { } ground
            ? (ground.R / 255f, ground.G / 255f, ground.B / 255f)
            : (0f, 0f, 0f);
        var groundAlpha = background is null ? 0f : 1f;

        var rgba = new byte[pixelWidth * pixelHeight * 4];
        for (var y = 0; y < pixelHeight; y++)
        {
            for (var x = 0; x < pixelWidth; x++)
            {
                float r = 0, g = 0, b = 0, a = 0, k = 0;
                foreach (var (i, w) in rows[y])
                {
                    var o = (i * pixelWidth + x) * C;
                    r += wide[o] * w;
                    g += wide[o + 1] * w;
                    b += wide[o + 2] * w;
                    a += wide[o + 3] * w;
                    k += wide[o + 4] * w;
                }

                // Source-over is associative, so the flattened figure over (shadow over ground) is
                // the same picture as drawing each element in turn onto the ground.
                var shadowA = Math.Clamp(k, 0f, 1f) * shadowAlpha;
                var underA = shadowA + (1f - shadowA) * groundAlpha;
                var underR = sr * shadowA + (1f - shadowA) * br * groundAlpha;
                var underG = sg * shadowA + (1f - shadowA) * bg * groundAlpha;
                var underB = sb * shadowA + (1f - shadowA) * bb * groundAlpha;

                a = Math.Clamp(a, 0f, 1f);
                var outA = a + (1f - a) * underA;
                var outR = r + (1f - a) * underR;
                var outG = g + (1f - a) * underG;
                var outB = b + (1f - a) * underB;

                var p = (y * pixelWidth + x) * 4;
                if (background is not null)
                {
                    outA = 1f; // exact: every pixel ships opaque on the pre-composited path
                }

                if (outA > 0f)
                {
                    rgba[p] = ToByte(outR / outA);
                    rgba[p + 1] = ToByte(outG / outA);
                    rgba[p + 2] = ToByte(outB / outA);
                    rgba[p + 3] = ToByte(outA);
                }
            }
        }

        return new MascotFrame(pixelWidth, pixelHeight, rgba);

        static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);
    }

    public void Dispose()
    {
        _frames.Dispose();
        _source.Dispose();
    }

    /// <summary>Per-axis resampling weights. Downsampling (ratio ≥ 1) is an exact box average of the
    /// bake pixels the target pixel covers; upsampling interpolates linearly between the two
    /// nearest. Bake pixels outside the image are transparent, so they take weight without adding
    /// colour, and edges fade the way they would have rendered at that size.</summary>
    private static class Taps
    {
        public static (int Index, float Weight)[][] For(
            int targetLength,
            int sourceLength,
            float ratio,
            float targetOffset,
            float sourceOffset)
        {
            var taps = new (int, float)[targetLength][];
            for (var t = 0; t < targetLength; t++)
            {
                var start = (t - targetOffset) * ratio + sourceOffset;
                var end = start + ratio;
                var list = new List<(int, float)>(4);
                if (ratio >= 1f)
                {
                    for (var i = (int)MathF.Floor(start); i < end; i++)
                    {
                        var overlap = MathF.Min(end, i + 1) - MathF.Max(start, i);
                        if (overlap > 0f && i >= 0 && i < sourceLength)
                        {
                            list.Add((i, overlap / ratio));
                        }
                    }
                }
                else
                {
                    var centre = (start + end) / 2f - 0.5f;
                    var i0 = (int)MathF.Floor(centre);
                    var f = centre - i0;
                    if (i0 >= 0 && i0 < sourceLength)
                    {
                        list.Add((i0, 1f - f));
                    }

                    if (i0 + 1 >= 0 && i0 + 1 < sourceLength)
                    {
                        list.Add((i0 + 1, f));
                    }
                }

                taps[t] = [.. list];
            }

            return taps;
        }
    }
}

/// <summary>
/// The smallest PNG writer iTerm2 needs (it takes encoded image files, never raw pixels): 8-bit
/// RGBA, one IDAT, filter type 0 on every row. The payload is a one-shot splash, so compression
/// ratio matters less than having no image library.
/// </summary>
internal static class Png
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] Encode(MascotFrame frame)
    {
        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)frame.Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)frame.Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // colour type: truecolour with alpha
        Chunk(png, "IHDR"u8, ihdr);

        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
        {
            var stride = frame.Width * 4;
            for (var y = 0; y < frame.Height; y++)
            {
                z.WriteByte(0); // filter: none
                z.Write(frame.Rgba, y * stride, stride);
            }
        }

        Chunk(png, "IDAT"u8, idat.ToArray());
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        s.Write(word);
        s.Write(type);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFFu, type), data) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(word, crc);
        s.Write(word);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}

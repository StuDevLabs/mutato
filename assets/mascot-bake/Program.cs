using System.Buffers.Binary;
using System.IO.Compression;

namespace MascotBake;

/// <summary>
/// Bakes the init mascot's animation into the blob the CLI embeds:
/// <c>dotnet run --project assets/mascot-bake -c Release -- src/Mutato.Cli/Assets/mascot-frames.bin</c>
/// (or <c>assets/bake-mascot.sh</c>).
/// <para>
/// The format is the one <c>MascotFrames</c> in Mutato.Cli reads. A 20-byte little-endian header
/// stays uncompressed so the reader learns the geometry without decoding anything: the magic
/// <c>MTMF</c>, then u16 version, width, height, frame count, frame interval (ms), and the art's
/// canvas width and height in its own units (the frame is the canvas fitted into width*height,
/// bottom-anchored and centred, the same fit the CLI applies to the terminal's box), then two
/// reserved bytes. A brotli stream follows with each frame in play order. A frame is
/// width*height straight-alpha RGBA bytes for the figure, then width*height bytes of ground-shadow
/// coverage (the shadow drawn at alpha 255, so its alpha channel is coverage alone). The shadow is
/// its own layer because its strength depends on the terminal background, which only the runtime
/// knows (<see cref="MascotArt.ShadowAlpha"/>).
/// </para>
/// <para>
/// Frame 0 is the neutral pose, which is also the settled frame the CLI emits last.
/// </para>
/// </summary>
public static class Program
{
    /// <summary>One wobble cycle with two blinks, then he settles. The website loops forever, but a
    /// terminal splash blocks the command that drew it, so he gets one compressed performance (the
    /// site takes 4s per cycle; he takes 2.4).</summary>
    public const int AnimationMs = 2400;

    /// <summary>~18 fps: comfortably smooth for a ±3° sway.</summary>
    public const int FrameIntervalMs = 55;

    /// <summary>Bake width in pixels. The CLI area-resamples each frame to the terminal's exact cell
    /// box (20 cells of 8..20 px), so this covers a 2x display at 20 px per cell and downsamples
    /// everywhere else. Larger boxes are upsampled by interpolation.</summary>
    public const int BakeWidth = 400;

    public static readonly int BakeHeight = (int)Math.Round(
        BakeWidth * (MascotArt.CanvasHeight / (double)MascotArt.CanvasWidth));

    public static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("usage: MascotBake <output .bin>");
            return 2;
        }

        var poses = Schedule();
        if (poses[0] != MascotArt.Pose.Neutral)
        {
            Console.Error.WriteLine("frame 0 must be the neutral pose: the CLI emits it as the settled frame");
            return 1;
        }

        // Written beside the target and moved over it only once complete: the output is a tracked
        // file, and a failed or interrupted bake must leave the previous copy intact. The staging
        // name is per run, so two bakes at once never share (or clean up) each other's file.
        var output = Path.GetFullPath(args[0]);
        var partial = $"{output}.{Guid.NewGuid():N}.partial";
        try
        {
            using (var file = File.Create(partial))
            {
                WriteHeader(file, poses.Count);
                using var brotli = new BrotliStream(file, new BrotliCompressionOptions { Quality = 11 });
                foreach (var pose in poses)
                {
                    var (figure, shadow) = RenderFrame(pose);
                    brotli.Write(figure);
                    brotli.Write(shadow);
                }
            }

            File.Move(partial, output, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }

        Console.WriteLine(
            $"{args[0]}: {poses.Count} frames at {BakeWidth}x{BakeHeight}, {new FileInfo(output).Length:N0} bytes");
        return 0;
    }

    /// <summary>The website's choreography, compressed to one pass of t in [0,1): the wobble is a
    /// full sine cycle (so he starts and ends upright; CSS oscillates ±3° forever and never has to
    /// land), and each eye gets one blink, offset like the site's out-of-phase 4.2s/3.8s cycles.</summary>
    public static List<MascotArt.Pose> Schedule()
    {
        var poses = new List<MascotArt.Pose>();
        for (var due = 0; due < AnimationMs; due += FrameIntervalMs)
        {
            poses.Add(PoseAt(due / (float)AnimationMs));
        }

        return poses;
    }

    public static MascotArt.Pose PoseAt(float t)
    {
        return new(
            WobbleDegrees: 3f * MathF.Sin(MathF.Tau * t),
            MainEyeScaleY: Blink(t, centre: 0.45f),
            StalkEyeScaleY: Blink(t, centre: 0.68f));

        // A linear dip to the site's scaleY(0.1) and back, ~290ms wide. At 18fps a triangle and an
        // eased curve are indistinguishable; the triangle needs no tuning.
        static float Blink(float t, float centre)
        {
            const float halfWidth = 0.06f;
            var d = MathF.Abs(t - centre) / halfWidth;
            return d >= 1f ? 1f : 0.1f + 0.9f * d;
        }
    }

    /// <summary>One frame's two layers at bake size: the figure as straight RGBA, the shadow as
    /// coverage.</summary>
    public static (byte[] Figure, byte[] Shadow) RenderFrame(MascotArt.Pose pose)
    {
        using var figure = MascotArt.Render(
            BakeWidth, BakeHeight, pose, background: null, MascotArt.Layers.Figure, shadowAlpha: null);
        using var shadow = MascotArt.Render(
            BakeWidth, BakeHeight, pose, background: null, MascotArt.Layers.Shadow, shadowAlpha: 255);

        var rgba = shadow.Bytes;
        var coverage = new byte[BakeWidth * BakeHeight];
        for (var i = 0; i < coverage.Length; i++)
        {
            coverage[i] = rgba[i * 4 + 3];
        }

        return (figure.Bytes, coverage);
    }

    private static void WriteHeader(Stream s, int frames)
    {
        Span<byte> header = stackalloc byte[20];
        "MTMF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)BakeWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], (ushort)BakeHeight);
        BinaryPrimitives.WriteUInt16LittleEndian(header[10..], (ushort)frames);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], (ushort)FrameIntervalMs);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], (ushort)MascotArt.CanvasWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(header[16..], (ushort)MascotArt.CanvasHeight);
        s.Write(header);
    }
}

using SkiaSharp;
using XenoAtom.Ansi;
using XenoAtom.Terminal;

namespace Mutato.Cli;

/// <summary>
/// The mutato mascot, drawn with real pixels on terminals that can take them — kitty graphics
/// (Ghostty, kitty, WezTerm) or iTerm2 inline images.
/// <para>
/// <b>He is decoration, so he is never allowed to cost the user anything.</b> Two rules, neither
/// negotiable:
/// </para>
/// <list type="number">
/// <item>Nothing is written unless the terminal really takes images — a half-supported protocol
/// dumps its payload on screen as literal garbage, which is far worse than no potato. See
/// <see cref="ShouldShow"/>.</item>
/// <item>Plain/piped/CI output stays byte-identical. <see cref="RunUi.IsPlain"/> is the same gate
/// the live dashboard and the build progress bar use, so all three agree on "is anyone watching",
/// and <see cref="Write"/> re-checks it rather than trusting callers.</item>
/// </list>
/// <para>
/// <b>The split of responsibilities.</b> SkiaSharp does the imaging — decode, resample, re-encode —
/// because that is exactly the well-trodden work not worth hand-rolling. The two protocol escapes
/// are ours, and deliberately so: driving XenoAtom's Image control instead needs a
/// <c>Terminal.Live</c> region, and for a one-shot splash that machinery lost outright (measured on
/// Ghostty: it reserved its cell area correctly but painted the frame twice and landed zero
/// pixels). Writing the escapes directly is ~40 lines and worked first try. The control would still
/// be the right tool for a <i>changing</i> image inside the live dashboard — a different feature.
/// </para>
/// </summary>
internal static class Mascot
{
    private const string ResourceName = "Mutato.Cli.Assets.mascot.png";

    /// <summary>Below this the mascot is competing with content for columns, and content wins.</summary>
    private const int MinTerminalWidth = 56;

    /// <summary>Kitty's per-escape payload limit.</summary>
    private const int ChunkChars = 4096;

    private static SKBitmap? _art;

    public enum Mode
    {
        /// <summary>Show him when the terminal is comfortably able to draw him. The default.</summary>
        Auto,
        /// <summary>Skip the capability heuristics (but never the plain/piped gate) — for trying
        /// him out on a terminal whose support is real but undetected.</summary>
        Always,
        Never,
        /// <summary>Draw him like <see cref="Always"/>, but first print every input to the
        /// decision and stop swallowing errors. Exists because everything here is best-effort and
        /// silent by design, which makes "nothing happened" indistinguishable from "the terminal
        /// said no", "the write threw" and "the payload went out and was ignored".</summary>
        Debug,
    }

    private enum Protocol
    {
        None,
        Kitty,
        ITerm2,
    }

    /// <summary>`--mascot`, else MUTATO_MASCOT, else auto. An unrecognised value is auto rather
    /// than an error: a mascot is not worth failing a run over.</summary>
    public static Mode ParseMode(string? flag) =>
        (flag ?? Environment.GetEnvironmentVariable("MUTATO_MASCOT"))?.Trim().ToLowerInvariant() switch
        {
            "never" or "off" or "no" or "false" or "0" => Mode.Never,
            "always" or "on" or "yes" or "true" or "1" => Mode.Always,
            "debug" or "diag" => Mode.Debug,
            _ => Mode.Auto,
        };

    /// <summary>
    /// Whether to draw him at all. <paramref name="plain"/> is the caller's --plain flag; the rest
    /// of the "nobody is watching" cases (redirection, NO_COLOR, CI, non-interactive) come from
    /// <see cref="RunUi.IsPlain"/>.
    /// <para>
    /// The auto heuristics past that are deliberately pessimistic. A multiplexer (tmux/screen)
    /// needs passthrough configured for graphics escapes to reach the real terminal, and when it is
    /// not, the payload lands on screen as text. A remote session pays for every byte of the image
    /// over the wire. Both are reachable with `--mascot always`, neither is worth defaulting on.
    /// </para>
    /// </summary>
    public static bool ShouldShow(Mode mode, bool plain)
    {
        if (mode == Mode.Never)
        {
            return false;
        }

        // Debug still refuses to write escape bytes into a pipe — it reports why instead.
        if (RunUi.IsPlain(plain))
        {
            return false;
        }

        // Before the probe, not after. `always` means "skip the capability heuristics", and the
        // probe IS the heuristics' source — consulting it first meant a probe that merely threw
        // could veto an explicit --mascot always, silently, which is the one mode whose entire job
        // is to not be silently vetoed.
        if (mode is Mode.Always or Mode.Debug)
        {
            return true;
        }

        TerminalGraphicsCapabilities caps;
        try
        {
            caps = Terminal.Capabilities.Graphics;
        }
        catch
        {
            return false;   // capability probe is best-effort; no answer means no.
        }

        return DetectProtocol() != Protocol.None
            && caps.SupportState is not (TerminalGraphicsSupportState.Unsupported or TerminalGraphicsSupportState.Disabled)
            && !caps.IsMultiplexer
            && !caps.IsRemoteSession
            && Terminal.Size.Columns >= MinTerminalWidth;
    }

    /// <summary>
    /// Prints every input to the show/hide decision. The point is that each gate independently
    /// produces the same user-visible result — nothing at all — so the only way to tell them apart
    /// is to ask. Written to stderr so it never pollutes the command's output.
    /// </summary>
    public static void Diagnose(Mode mode, bool plain, TextWriter w)
    {
        w.WriteLine("mascot diagnostics");
        w.WriteLine($"  mode                    : {mode}");
        w.WriteLine("  -- plain gate (any true suppresses him, in every mode) --");
        w.WriteLine($"  --plain flag            : {plain}");
        w.WriteLine($"  stdout redirected       : {Console.IsOutputRedirected}");
        w.WriteLine($"  NO_COLOR                : {Fmt(Environment.GetEnvironmentVariable("NO_COLOR"))}");
        w.WriteLine($"  CI                      : {Fmt(Environment.GetEnvironmentVariable("CI"))}");
        w.WriteLine($"  Terminal.IsInteractive  : {Safe(() => Terminal.IsInteractive.ToString())}");
        w.WriteLine($"  => RunUi.IsPlain        : {RunUi.IsPlain(plain)}");

        w.WriteLine("  -- environment --");
        foreach (var name in (string[])["TERM", "TERM_PROGRAM", "COLORTERM", "TMUX", "STY", "SSH_CONNECTION", "SSH_TTY", "KITTY_WINDOW_ID", "MUTATO_MASCOT"])
        {
            w.WriteLine($"  {name,-23} : {Fmt(Environment.GetEnvironmentVariable(name))}");
        }

        w.WriteLine("  -- terminal graphics capabilities --");
        try
        {
            var c = Terminal.Capabilities.Graphics;
            w.WriteLine($"  TerminalName            : {Fmt(c.TerminalName)}");
            w.WriteLine($"  DetectionSource         : {Fmt(c.DetectionSource)}");
            w.WriteLine($"  SupportState            : {c.SupportState}");
            w.WriteLine($"  PreferredProtocol       : {c.PreferredProtocol}");
            w.WriteLine($"  SupportedProtocols      : {(c.SupportedProtocols is { Count: > 0 } p ? string.Join(", ", p) : "(none)")}");
            w.WriteLine($"  IsMultiplexer           : {c.IsMultiplexer}");
            w.WriteLine($"  IsRemoteSession         : {c.IsRemoteSession}");
            w.WriteLine($"  PixelMetrics            : {(c.PixelMetrics is { } m ? $"{m.CellPixelWidth}x{m.CellPixelHeight}/cell" : "(unknown — assuming 8x16)")}");
            w.WriteLine($"  terminal columns        : {Safe(() => Terminal.Size.Columns.ToString())}");
            foreach (var d in c.Diagnostics ?? [])
            {
                w.WriteLine($"  note                    : {d}");
            }
        }
        catch (Exception ex)
        {
            w.WriteLine($"  !! capability probe threw: {ex.GetType().Name}: {ex.Message}");
        }

        w.WriteLine($"  => mascot protocol       : {DetectProtocol()}");
        w.WriteLine($"  => ShouldShow            : {ShouldShow(mode, plain)}");
        w.WriteLine();

        static string Fmt(string? v) => string.IsNullOrEmpty(v) ? "(unset)" : v;
        static string Safe(Func<string> f) { try { return f(); } catch (Exception ex) { return $"(threw {ex.GetType().Name})"; } }
    }

    /// <summary>
    /// Draws the mascot inline at the cursor, with an optional markup caption laid out beside him.
    /// Returns whether anything was drawn.
    /// <para>
    /// The layout is the fiddly part and the order matters: reserve the rows with newlines FIRST
    /// (which scrolls, if we are at the bottom of the window), then come back up. Emitting the
    /// image before making room for it is what leaves it half-drawn off the bottom edge.
    /// </para>
    /// Any failure is swallowed unless <paramref name="debug"/> — there is no error worth showing a
    /// user in place of a potato they did not ask for.
    /// </summary>
    public static bool Write(int cellWidth = 20, string? captionMarkup = null, bool debug = false)
    {
        try
        {
            // Defended here and not only in ShouldShow. Protocol detection is environment-based, so
            // in a real kitty terminal with stdout piped to a file this method would happily write
            // 120 KB of escape bytes into that file — and "piped output stays byte-identical" is a
            // guarantee that should not depend on every caller remembering to ask first.
            if (RunUi.IsPlain(false))
            {
                return false;
            }

            var protocol = DetectProtocol();
            if (protocol == Protocol.None)
            {
                if (debug)
                {
                    Console.Error.WriteLine("  draw: no supported image protocol for this terminal");
                }

                return false;
            }

            if (LoadArt() is not { } art)
            {
                if (debug)
                {
                    Console.Error.WriteLine($"  !! embedded artwork '{ResourceName}' missing or undecodable");
                }

                return false;
            }

            // Cell metrics are usually unknown, and the exact value barely matters: both protocols
            // are told the target box in CELLS and scale to fit, so a wrong pixel guess costs a
            // little resampling quality, never a wrong size.
            var (cw, ch) = CellPixelSize();
            var rows = Math.Max(1, (int)Math.Round(cellWidth * (art.Height / (double)art.Width) * cw / ch));
            var (px, py) = (cellWidth * cw, rows * ch);

            // Unpremultiplied RGBA is what kitty's f=32 expects, and it is also the honest input for
            // a PNG encode. Mitchell cubic because this is always a downscale (the asset is
            // rendered oversized on purpose) and it keeps the mascot's outlines from aliasing.
            using var scaled = art.Resize(
                new SKImageInfo(px, py, SKColorType.Rgba8888, SKAlphaType.Unpremul),
                new SKSamplingOptions(SKCubicResampler.Mitchell))
                ?? throw new InvalidOperationException($"resample to {px}x{py} failed");

            var o = Console.Out;
            o.Write(new string('\n', rows));
            o.Write($"\e[{rows}A");
            o.Write("\e7");                                      // DECSC — anchor for the caption

            var payloadChars = protocol == Protocol.Kitty
                ? WriteKitty(o, scaled, px, py, cellWidth, rows)
                : WriteITerm2(o, scaled, cellWidth, rows);

            if (captionMarkup is { } caption)
            {
                var lines = caption.Split('\n');
                var top = Math.Max(0, (rows - lines.Length) / 2);   // vertically centred beside him
                for (var i = 0; i < lines.Length; i++)
                {
                    o.Write("\e8");                                 // back to the anchor
                    if (top + i > 0)
                    {
                        o.Write($"\e[{top + i}B");
                    }

                    o.Write($"\e[{cellWidth + 3}G");
                    o.Write(AnsiMarkup.Render(lines[i]));
                }
            }

            o.Write("\e8");
            o.Write($"\e[{rows}B\e[1G");                            // land below the image
            o.Flush();

            if (debug)
            {
                Console.Error.WriteLine(
                    $"  draw: {protocol}, {cellWidth}x{rows} cells, {px}x{py}px, {payloadChars} base64 chars");
            }

            return true;
        }
        catch (Exception ex)
        {
            if (debug)
            {
                Console.Error.WriteLine($"  !! mascot threw: {ex}");
            }

            return false;
        }
    }

    /// <summary>
    /// Kitty graphics: transmit-and-display raw RGBA (f=32) in 4 KB base64 chunks. Control keys
    /// ride on the first chunk only; continuations carry just m=. <c>c=</c>/<c>r=</c> give the
    /// target box in cells so the terminal does the final fit, and <c>C=1</c> stops it moving the
    /// cursor — we position the caption ourselves.
    /// </summary>
    private static int WriteKitty(TextWriter o, SKBitmap image, int px, int py, int cols, int rows)
    {
        var payload = Convert.ToBase64String(image.Bytes);
        var keys = $"a=T,f=32,s={px},v={py},c={cols},r={rows},C=1";
        for (var i = 0; i < payload.Length; i += ChunkChars)
        {
            var chunk = payload.AsSpan(i, Math.Min(ChunkChars, payload.Length - i));
            var more = i + ChunkChars < payload.Length ? 1 : 0;
            o.Write(i == 0 ? $"\e_G{keys},m={more};" : $"\e_Gm={more};");
            o.Write(chunk);
            o.Write("\e\\");
        }

        return payload.Length;
    }

    /// <summary>
    /// iTerm2 inline image: one OSC 1337 sequence carrying an encoded image FILE — unlike kitty it
    /// will not take raw pixels, hence the PNG round-trip. Sizes are in cells; preserveAspectRatio
    /// letterboxes rather than distorts.
    /// </summary>
    private static int WriteITerm2(TextWriter o, SKBitmap image, int cols, int rows)
    {
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("PNG encode failed");

        var payload = Convert.ToBase64String(data.AsSpan());
        o.Write($"\e]1337;File=inline=1;width={cols};height={rows};preserveAspectRatio=1;size={data.Size}:");
        o.Write(payload);
        o.Write('\a');
        return payload.Length;
    }

    /// <summary>
    /// Which image protocol to speak, by capability report where the library detected one and by
    /// terminal identity otherwise. The env sniff is the same signal the library's own detector
    /// uses, and keeping it here means the draw path does not depend on the probe having run.
    /// </summary>
    private static Protocol DetectProtocol()
    {
        try
        {
            var supported = Terminal.Capabilities.Graphics.SupportedProtocols;
            if (supported is { Count: > 0 })
            {
                if (supported.Contains(TerminalGraphicsProtocol.Kitty))
                {
                    return Protocol.Kitty;
                }

                if (supported.Contains(TerminalGraphicsProtocol.ITerm2))
                {
                    return Protocol.ITerm2;
                }
            }
        }
        catch
        {
            // fall through to the environment
        }

        if (Environment.GetEnvironmentVariable("KITTY_WINDOW_ID") is { Length: > 0 })
        {
            return Protocol.Kitty;
        }

        var program = Environment.GetEnvironmentVariable("TERM_PROGRAM") ?? "";
        var term = Environment.GetEnvironmentVariable("TERM") ?? "";
        if (program.Contains("ghostty", StringComparison.OrdinalIgnoreCase)
            || program.Contains("WezTerm", StringComparison.OrdinalIgnoreCase)
            || term.Contains("kitty", StringComparison.OrdinalIgnoreCase)
            || term.Contains("ghostty", StringComparison.OrdinalIgnoreCase))
        {
            return Protocol.Kitty;
        }

        return program.Contains("iTerm", StringComparison.OrdinalIgnoreCase) ? Protocol.ITerm2 : Protocol.None;
    }

    private static (int Width, int Height) CellPixelSize()
    {
        try
        {
            if (Terminal.Capabilities.Graphics.PixelMetrics is { } m && m.CellPixelWidth > 0 && m.CellPixelHeight > 0)
            {
                return (m.CellPixelWidth, m.CellPixelHeight);
            }
        }
        catch
        {
            // fall through
        }

        return (8, 16);
    }

    /// <summary>The embedded artwork, decoded once. Null if the resource is missing or Skia cannot
    /// read it — both of which are build/packaging faults, and neither worth throwing over.</summary>
    internal static SKBitmap? LoadArt()
    {
        if (_art is not null)
        {
            return _art;
        }

        using var stream = typeof(Mascot).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return _art = SKBitmap.Decode(buffer.ToArray());
    }
}

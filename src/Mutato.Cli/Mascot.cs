using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;
using XenoAtom.Ansi;
using XenoAtom.Terminal;

namespace Mutato.Cli;

/// <summary>
/// The mutato mascot, drawn with real pixels on terminals that can take them — kitty graphics
/// (Ghostty, kitty, WezTerm) or iTerm2 inline images — and, where the protocol allows, animated
/// with the website's idle wobble and blinks.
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
/// <b>The split of responsibilities.</b> <see cref="MascotArt"/> owns what he looks like (the
/// website SVG as Skia draw calls, posable per frame); SkiaSharp rasterises and PNG-encodes; the
/// protocol escapes are ours, and deliberately so: driving XenoAtom's Image control instead needs
/// a <c>Terminal.Live</c> region, and for a one-shot splash that machinery lost outright (measured
/// on Ghostty: it reserved its cell area correctly but painted the frame twice and landed zero
/// pixels). Writing the escapes directly is ~40 lines and worked first try — and it turns out to
/// animate, too: kitty re-transmission with a fixed image id atomically replaces the previous
/// frame, which is exactly how terminal video players work.
/// </para>
/// </summary>
internal static class Mascot
{
    /// <summary>Below this the mascot is competing with content for columns, and content wins.</summary>
    private const int MinTerminalWidth = 56;

    /// <summary>Kitty's per-escape payload limit.</summary>
    private const int ChunkChars = 4096;

    /// <summary>One wobble cycle with two blinks, then he settles. The website loops forever, but
    /// a terminal splash blocks the command that drew it, so he gets one compressed performance
    /// (the site takes 4s per cycle; he takes 2.4) and then init proceeds.</summary>
    private const int AnimationMs = 2400;

    /// <summary>~18 fps: comfortably smooth for a ±3° sway. At raw-RGBA payloads (~150 KB of
    /// base64 per frame at typical sizes) the whole performance is a few MB of escape bytes —
    /// noticeable but fine for a local tty, and the remote-session gate already keeps him off
    /// metered wires.</summary>
    private const int FrameIntervalMs = 55;

    /// <summary>
    /// kitty image ids are terminal-wide state shared with every other program that ever drew in
    /// this window — and an id is not merely a handle: re-transmitting one atomically replaces the
    /// pixels behind <i>every</i> placement of it still on screen. That is exactly the animation
    /// mechanism (see <see cref="WriteKitty"/>), and with a fixed id it was also a bug. Every run
    /// left a placement of the same id in scrollback, so starting the next run repainted all of
    /// them: the whole column of past potatoes wobbled and blinked in unison, which is a lovely
    /// effect and entirely not the one anyone asked for.
    /// <para>
    /// A fresh id per process fixes it by construction — earlier runs' placements are addressed by
    /// ids nobody will ever transmit again, so they are frozen art. Random rather than pid-derived
    /// because pids recycle and a terminal window outlives them, and because a random 32-bit id is
    /// also the better neighbour to whatever else is drawing here. The cost is one stored image per
    /// run in the terminal's graphics cache, LRU-evicted against a quota measured in hundreds of
    /// megabytes; init is a once-per-repo ceremony, so that is thousands of runs of headroom.
    /// </para>
    /// </summary>
    private static readonly int KittyImageId = Random.Shared.Next(1, int.MaxValue);

    /// <summary>Columns of breathing room before the image, matching the two-space indent of the
    /// init lines that print under him — flush against the window edge he looks parked, not
    /// floating.</summary>
    private const int LeftMarginCells = 2;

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

    /// <summary>What <see cref="Write"/> did — the caller needs to tell "he was drawn" from "the
    /// user pressed Ctrl-C through him", because the latter is an abort of whatever the splash was
    /// introducing, not just of the splash.</summary>
    public enum WriteResult
    {
        NotDrawn,
        Drawn,
        Interrupted,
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
            return false; // capability probe is best-effort; no answer means no.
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
        foreach (var name in (string[])[
            "TERM",
            "TERM_PROGRAM",
            "COLORTERM",
            "TMUX",
            "STY",
            "SSH_CONNECTION",
            "SSH_TTY",
            "KITTY_WINDOW_ID",
            "MUTATO_MASCOT"
        ])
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
            w.WriteLine(
                $"  SupportedProtocols      : {(c.SupportedProtocols is { Count: > 0 } p ? string.Join(", ", p) : "(none)")}");
            w.WriteLine($"  IsMultiplexer           : {c.IsMultiplexer}");
            w.WriteLine($"  IsRemoteSession         : {c.IsRemoteSession}");
            w.WriteLine(
                $"  PixelMetrics            : {(c.PixelMetrics is { } m ? $"{m.CellPixelWidth}x{m.CellPixelHeight}/cell" : "(unknown — assuming 8x16)")}");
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

        static string Safe(Func<string> f)
        {
            try
            {
                return f();
            }
            catch (Exception ex)
            {
                return $"(threw {ex.GetType().Name})";
            }
        }
    }

    /// <summary>
    /// Draws the mascot inline at the cursor, with an optional markup caption laid out beside him.
    /// On kitty-protocol terminals he performs first — one wobble cycle, a blink from each eye —
    /// then settles into the neutral pose and returns. Returns whether anything was drawn.
    /// <para>
    /// The layout is the fiddly part and the order matters: reserve the rows with newlines FIRST
    /// (which scrolls, if we are at the bottom of the window), then come back up. Emitting the
    /// image before making room for it is what leaves it half-drawn off the bottom edge. Those
    /// newlines are also the first irreversible thing this method does, so nothing reaches stdout
    /// until a frame has actually been rasterised — see the preflight render below.
    /// </para>
    /// Any failure is swallowed unless <paramref name="debug"/> — there is no error worth showing a
    /// user in place of a potato they did not ask for.
    /// <para>
    /// <b>Ctrl-C mid-performance is a layout problem, not a lifetime one.</b> While he animates the
    /// cursor is parked at his top-left anchor, so a signal death there hands the shell a prompt
    /// <i>inside</i> his cells — and a kitty placement paints above the text, so the prompt is
    /// simply invisible under a potato that then sits over everything typed next. So the interrupt
    /// is caught, the show cut short, and the exit taken through the same settle-and-park path a
    /// finished run uses: he lands in scrollback, above the cursor, and scrolls away with it.
    /// </para>
    /// </summary>
    public static WriteResult Write(
        int cellWidth = 20,
        string? captionMarkup = null,
        bool debug = false,
        bool animate = true)
    {
        // The handler deliberately does nothing but raise a flag. The drawing thread owns
        // Console.Out, and a second writer interleaving escape bytes into a half-sent 500 KB frame
        // would leave a far worse mess than the one being fixed; the loop below checks the flag
        // every frame, so the teardown starts within ~55ms of the press.
        var interrupted = 0;
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            // First press: stay alive the few frames it takes to leave the terminal tidy. A second
            // press is the user asking twice and falls through to the default kill.
            if (Interlocked.Exchange(ref interrupted, 1) == 0)
            {
                e.Cancel = true;
            }
        };

        try
        {
            // Defended here and not only in ShouldShow. Protocol detection is environment-based, so
            // in a real kitty terminal with stdout piped to a file this method would happily write
            // a megabyte of escape bytes into that file — and "piped output stays byte-identical"
            // is a guarantee that should not depend on every caller remembering to ask first.
            if (RunUi.IsPlain(false))
            {
                return WriteResult.NotDrawn;
            }

            var protocol = DetectProtocol();
            if (protocol == Protocol.None)
            {
                if (debug)
                {
                    Console.Error.WriteLine("  draw: no supported image protocol for this terminal");
                }

                return WriteResult.NotDrawn;
            }

            // Armed before the first byte goes out — including before the OSC 11 probe, whose
            // timeout is a fifth of a second of the user pressing Ctrl-C and nothing happening.
            Console.CancelKeyPress += onCancel;

            // The image is rendered at the canvas's own aspect ratio, full stop — its shape never
            // involves the cell-height guess. That guess (metrics are often unreported, and the
            // 8x16 fallback's 2.0 height:width is only near the truth — Ghostty measures ~2.2)
            // decides just how many rows to reserve, where being wrong costs a blank line. Ceil
            // rather than round: under-reserving means the image overlaps the output printed after
            // it, over-reserving is indistinguishable from deliberate spacing.
            var (cw, ch) = CellPixelSize();
            var px = cellWidth * cw;
            var py = (int)Math.Round(px * (MascotArt.CanvasHeight / (double)MascotArt.CanvasWidth));
            var rows = Math.Max(1, (int)Math.Ceiling(py / (double)ch));

            // Ask the terminal its background colour so the frames can ship pre-composited and
            // fully opaque (see MascotArt.Render). No answer within the timeout means he stays
            // transparent and the terminal's own compositing is trusted.
            var background = QueryBackground(debug);

            // Preflight, and the reason it is here rather than anywhere later: everything below
            // mutates the terminal (newlines scroll it, the caption lands in cells), while Skia is
            // a native dependency that fails on its FIRST render — a missing or incompatible
            // libSkiaSharp would otherwise leave blank rows and a stranded caption behind a method
            // that reports it drew nothing. Render before writing layout bytes and that failure
            // costs exactly nothing. It is not a wasted frame either: the settled pose is the one
            // every path ends on, so this bitmap is the one emitted last.
            using var settled = MascotArt.Render(px, py, MascotArt.Pose.Neutral, background);

            var o = Console.Out;
            o.Write(new string('\n', rows));
            o.Write($"\e[{rows}A");
            o.Write("\e7"); // DECSC — the anchor every frame returns to

            // The caption goes down first and once: it lives in columns the image never touches,
            // so it can sit still while the frames replace the cells beside it.
            if (captionMarkup is { } caption)
            {
                var lines = caption.Split('\n');
                var top = Math.Max(0, (rows - lines.Length) / 2); // vertically centred beside him
                for (var i = 0; i < lines.Length; i++)
                {
                    o.Write("\e8"); // back to the anchor
                    if (top + i > 0)
                    {
                        o.Write($"\e[{top + i}B");
                    }

                    o.Write($"\e[{LeftMarginCells + cellWidth + 3}G");
                    o.Write(AnsiMarkup.Render(lines[i]));
                }
            }

            var payloadChars = 0L;
            var frames = 0;

            // Only kitty animates. Its protocol makes each frame an atomic replace (same image id,
            // see WriteKitty); iTerm2's has no id and no replacement — every frame would be one
            // more inline image retained in scrollback state, stacking ~40 of them per run — so
            // iTerm2 gets the neutral pose and none of the choreography.
            if (animate && protocol == Protocol.Kitty)
            {
                var clock = Stopwatch.StartNew();
                for (var due = 0; due < AnimationMs; due += FrameIntervalMs)
                {
                    var wait = due - (int)clock.ElapsedMilliseconds;
                    if (wait > 0)
                    {
                        Thread.Sleep(wait);
                    }

                    // A keypress skips the show. The key is peeked, not read: whoever pressed it
                    // was typing at the prompt that comes next, and it belongs to that prompt.
                    // Ctrl-C skips it the same way — the difference is only in what happens after
                    // the settled pose lands, and that is the caller's call, not ours.
                    if (Volatile.Read(ref interrupted) != 0 || KeyPressed())
                    {
                        break;
                    }

                    payloadChars += EmitFrame(
                        o,
                        protocol,
                        PoseAt(due / (float)AnimationMs),
                        px,
                        py,
                        cellWidth,
                        rows,
                        background);
                    frames++;
                }
            }

            // Where he ends up in scrollback, animated or not, skipped or not: eyes open, upright.
            payloadChars += EmitFrame(o, protocol, settled, cellWidth, rows);
            frames++;

            o.Write("\e8");
            o.Write($"\e[{rows}B\e[1G"); // land below the image
            o.Flush();

            if (debug)
            {
                Console.Error.WriteLine(
                    $"  draw: {protocol}, {cellWidth}x{rows} cells, {px}x{py}px, {frames} frame(s), {payloadChars} base64 chars, "
                    + (background is { } b
                        ? $"opaque over #{b.Red:x2}{b.Green:x2}{b.Blue:x2}"
                        : "transparent (no OSC 11 reply)"));
            }

            return Volatile.Read(ref interrupted) != 0 ? WriteResult.Interrupted : WriteResult.Drawn;
        }
        catch (Exception ex)
        {
            if (debug)
            {
                Console.Error.WriteLine($"  !! mascot threw: {ex}");
            }

            return WriteResult.NotDrawn;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>
    /// The website's choreography, compressed to one pass of t in [0,1]: the wobble is a full sine
    /// cycle (so he starts and ends upright — CSS oscillates ±3° forever and never has to land),
    /// and each eye gets one blink, offset like the site's out-of-phase 4.2s/3.8s cycles.
    /// </summary>
    private static MascotArt.Pose PoseAt(float t)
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

    /// <summary>Renders one pose and sends it from the anchor. Rasterising at the exact target size
    /// per frame (rather than resampling a big master) is what the procedural art buys: every frame
    /// is vector-crisp and there is no scaling pass to pay for.</summary>
    private static long EmitFrame(
        TextWriter o,
        Protocol protocol,
        MascotArt.Pose pose,
        int px,
        int py,
        int cols,
        int rows,
        SKColor? background)
    {
        using var frame = MascotArt.Render(px, py, pose, background);
        return EmitFrame(o, protocol, frame, cols, rows);
    }

    /// <summary>Sends an already-rendered frame — the settle frame, which was rasterised up front
    /// as <see cref="Write"/>'s preflight.</summary>
    private static long EmitFrame(TextWriter o, Protocol protocol, SKBitmap frame, int cols, int rows)
    {
        o.Write("\e8");
        o.Write($"\e[{LeftMarginCells + 1}G");
        var n = protocol == Protocol.Kitty
            ? WriteKitty(o, frame, cols)
            : WriteITerm2(o, frame, cols, rows);
        o.Flush();
        return n;
    }

    /// <summary>
    /// OSC 11: ask the terminal for its window background colour; the reply arrives on stdin as
    /// <c>ESC]11;rgb:RRRR/GGGG/BBBB ST</c> (channels are 8-, 12- or 16-bit hex; the top byte is
    /// the 8-bit value). The raw-mode scope must open BEFORE the query is written: a fast terminal
    /// answers before the first ReadKey call would have configured the tty, and in cooked mode the
    /// line discipline echoes the reply onto the screen as literal <c>^[]11;rgb:…</c> garbage
    /// (observed on Ghostty). The timeout is generous against a slow terminal but short enough
    /// that one that never answers costs a blink, and the read stops the moment the reply
    /// terminator (ST or BEL) arrives rather than sitting out the window.
    /// <para>
    /// The one real cost here is input: the parser cannot tell the terminal's answer from a user
    /// typing ahead, so anything they press inside the window is eaten. So the query is skipped
    /// outright when input is already pending — the common type-ahead case, and the only one where
    /// keystrokes are known to be at stake. He simply stays transparent, which is the same
    /// fallback a silent terminal gets. (The residual race — a key pressed after the check but
    /// before the reply lands — is a few milliseconds wide and not fixable from this side of the
    /// tty; the reply and the keystroke arrive on one stream.)
    /// </para>
    /// </summary>
    private static SKColor? QueryBackground(bool debug)
    {
        try
        {
            if (Console.IsInputRedirected)
            {
                return null;
            }

            using var raw = Terminal.UseRawMode(); // CBreak: no echo, no line buffering, Ctrl-C intact

            // After the raw-mode switch, not before: in cooked mode the line discipline holds typed
            // characters back until a newline, so the check would miss exactly the type-ahead it
            // exists to protect. Reported under --mascot debug because the outcome — transparent —
            // is byte-identical to a terminal that simply never answered.
            if (Console.KeyAvailable)
            {
                if (debug)
                {
                    Console.Error.WriteLine(
                        "  osc11: skipped, a keystroke was already queued (keeping it for whoever asked)");
                }

                return null;
            }

            var o = Console.Out;
            o.Write("\e]11;?\e\\");
            o.Flush();

            var reply = new StringBuilder();
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 200)
            {
                if (!Console.KeyAvailable)
                {
                    Thread.Sleep(5);
                    continue;
                }

                var ch = Console.ReadKey(intercept: true).KeyChar;
                reply.Append(ch);
                if (ch == '\a' || (reply.Length >= 2 && reply[^2] == '\e' && reply[^1] == '\\'))
                {
                    break;
                }
            }

            var m = Regex.Match(reply.ToString(), @"11;rgb:([0-9a-fA-F]{2,4})/([0-9a-fA-F]{2,4})/([0-9a-fA-F]{2,4})");
            if (!m.Success)
            {
                return null;
            }

            return new SKColor(Chan(m.Groups[1].Value), Chan(m.Groups[2].Value), Chan(m.Groups[3].Value));

            static byte Chan(string hex) => Convert.ToByte(hex[..2], 16);
        }
        catch
        {
            return null; // no answer means transparent, never an error
        }
    }

    private static bool KeyPressed()
    {
        try
        {
            return !Console.IsInputRedirected && Console.KeyAvailable;
        }
        catch
        {
            return false; // no answer means no key; never let a probe kill the show
        }
    }

    /// <summary>
    /// Kitty graphics: transmit-and-display raw straight-alpha RGBA (f=32) in 4 KB base64 chunks.
    /// Control keys ride on the first chunk only; continuations carry just m=. Raw and not f=100
    /// PNG, for transparency of the pipeline: what MascotArt rendered is byte-for-byte what the
    /// terminal composites, with no encoder in between to suspect. (That suspicion was earned: a
    /// banded aura was once pinned on the PNG path, and the real culprit — 8-bit premul rounding
    /// in the render surface, see MascotArt.Render — hid behind it through three wrong fixes.)
    /// <c>c=</c> gives the target width in cells and <c>r=</c> is deliberately absent:
    /// given both, the terminal stretches the image to that exact cell box, which bakes in however
    /// wrong our cell-metrics guess was (the potato shipped ~10% tall on Ghostty this way). Given
    /// only <c>c=</c>, the terminal computes the rows itself from the image's aspect and its OWN
    /// cell size, which it knows exactly. <c>C=1</c> stops it moving the cursor — we position the
    /// caption ourselves.
    /// <para>
    /// The reused <c>i=</c> is the animation mechanism: re-transmitting an id replaces that image
    /// and its placement atomically, no clear, no flicker (the same technique terminal video
    /// players use) — reused within a run and never across them, for the reason
    /// <see cref="KittyImageId"/> explains. An id-bearing transmission also makes kitty ACK on
    /// stdin, and those replies
    /// would sit in the input buffer for the project picker to misread as keystrokes — <c>q=2</c>
    /// suppresses them.
    /// </para>
    /// </summary>
    private static int WriteKitty(TextWriter o, SKBitmap image, int cols)
    {
        var payload = Convert.ToBase64String(image.Bytes);
        var keys = $"a=T,f=32,i={KittyImageId},q=2,s={image.Width},v={image.Height},c={cols},C=1";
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
    /// iTerm2 inline image: one OSC 1337 sequence carrying an encoded image FILE — it will not
    /// take raw pixels, hence the PNG round-trip. Sizes are in cells; preserveAspectRatio
    /// letterboxes rather than distorts.
    /// </summary>
    private static int WriteITerm2(TextWriter o, SKBitmap image, int cols, int rows)
    {
        using var png = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("PNG encode failed");

        var payload = Convert.ToBase64String(png.AsSpan());
        o.Write($"\e]1337;File=inline=1;width={cols};height={rows};preserveAspectRatio=1;size={png.Size}:");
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
}

# The README demo. Re-record it with:  ./assets/record-demo.sh
#
# Needs the SVG-capable VHS fork: https://github.com/agentstation/vhs
#   brew install agentstation/tap/vhs   (or: go install github.com/agentstation/vhs@latest)
#
# The tape runs against sample/ with no arguments at all — mutato discovers the
# target/test pair itself. --no-html prints the survivors as source diffs right
# in the terminal instead of writing .mutato/reports/mutation-report.html.

Output assets/demo.svg

Require mutato

Set Shell bash
Set FontFamily "monospace"
Set FontSize 14
Set Width 1140
Set Height 752       # final frame opens on the sweep card: results + survivors, no scroll-cut card
Set Padding 22
Set Margin 18
# The recorder always paints the margin as an opaque full-canvas rect, and there's no
# "none" it accepts here — record-demo.sh strips that rect afterwards so the margin (and
# the window's rounded corners) stay transparent. This colour never reaches demo.svg.
Set MarginFill "#181614"
Set BorderRadius 10
Set WindowBar Colorful
Set WindowBarTitle "mutato — sample/"
Set TypingSpeed 25ms
Set CursorBlink false
Set Framerate 24

# Mutato's own palette: warm dark brown, potato green.
Set Theme { "name": "mutato", "background": "#23201c", "foreground": "#e6ded2", "cursor": "#3fa34d", "selection": "#3a352e", "black": "#23201c", "red": "#e2685f", "green": "#3fa34d", "yellow": "#e7a94e", "blue": "#6fa8d6", "magenta": "#c48bd9", "cyan": "#5fb8a8", "white": "#e6ded2", "brightBlack": "#7d7367", "brightRed": "#ff8b7a", "brightGreen": "#68c96f", "brightYellow": "#f0c072", "brightBlue": "#93c2e6", "brightMagenta": "#d7a8e8", "brightCyan": "#84d3c4", "brightWhite": "#fffaf2" }

# xterm.js is 24-bit capable, but says so only if asked, and the UI layer faithfully
# downsamples to the 256-palette when it isn't told (Colors.Green #008000 goes out as
# `38;5;28`). This recorder drops every palette index >= 16 — the `isFgPalette` branch
# in the fork's svg.go maps 0-15 through the theme and silently ignores the rest — which
# left the run legend's ■ swatches as blank default-foreground blocks while their labels,
# plain `[green]`/`[red]` markup on the basic-16 codes, stayed coloured. Advertising the
# truecolor support the terminal genuinely has keeps the swatches as `38;2;r;g;b`, which
# the recorder does capture.
#
# This has to sit BELOW every `Set`: the evaluator applies Set/Output/Require only up to
# the first command of another type, so an `Env` above them silently drops the lot.
Env COLORTERM "truecolor"

# ── setup (not recorded) ───────────────────────────────────────────────
Hide
Type "cd sample" Enter
Type "clear" Enter
Show

# ── the question ───────────────────────────────────────────────────────
Sleep 0.6s
Type "# 22 tests, all green. Every line of Maths.cs covered. But is it tested?" Enter
Sleep 1.2s

# ── the answer: no config, no arguments ────────────────────────────────
Type "mutato --no-html" Enter
Wait@120s
Sleep 4.5s

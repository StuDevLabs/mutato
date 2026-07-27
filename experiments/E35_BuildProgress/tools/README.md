# Driving the live build region from a script

The build progress region is **interactive-only** — piped, `CI`, `NO_COLOR` and `--plain` runs
attach no logger at all — so the engine harness cannot see it and neither can a plain
`mutato … > log`. These two scripts are what makes it observable.

```bash
# 1. run mutato on a real PTY of a known size, capture the raw byte stream
python3 tools/ptyrun.py --cols 130 -- dotnet …/Mutato.Cli.dll --project … --tests … > /tmp/run.log

# 2. replay that stream through a terminal emulator and print the frames a human saw
python3 -m venv /tmp/ptyvenv && /tmp/ptyvenv/bin/pip install pyte
/tmp/ptyvenv/bin/python tools/frames.py /tmp/run.log 130
```

Two traps, both of which silently produce a *blank* result rather than an error:

- **`script -q /dev/null …` gives a 0×0 window on macOS.** Any width-aware TUI then measures to
  nothing and draws nothing, which reads exactly like "the feature is broken". `ptyrun.py` sets the
  size explicitly with `TIOCSWINSZ`.
- **The renderer emits only changed cells.** Grepping the raw capture returns fragments spliced
  together, not frames. `frames.py` cuts on the host's synchronized-update end marker
  (`CSI ?2026 l`) so every snapshot is one complete frame.

`ptyrun.py --send-after 4:03` writes `0x03` (Ctrl-C) into the PTY four seconds in — that is how the
build-phase abort path (kill the child, exit 130, terminal restored before "build aborted." prints)
gets exercised.

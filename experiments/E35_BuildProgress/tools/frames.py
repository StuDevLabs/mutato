#!/usr/bin/env python3
"""Replay a captured PTY stream through a terminal emulator and print every distinct frame.

Diff-rendering means the raw capture only carries changed CELLS, so grepping it shows fragments,
not frames. This reconstructs what a human actually saw, cutting on the host's synchronized-update
end marker (CSI ?2026 l) so every snapshot is a complete frame rather than a half-drawn one.
"""
import re, sys, pyte

path = sys.argv[1]
cols = int(sys.argv[2]) if len(sys.argv) > 2 else 130
screen = pyte.Screen(cols, 40)
stream = pyte.ByteStream(screen)
data = open(path, "rb").read()

END = b"\x1b[?2026l"
parts = [p + END for p in data.split(END)]
out = []
for part in parts:
    stream.feed(part)
    live = [r.rstrip() for r in screen.display if r.strip()]
    if live and (not out or out[-1] != live):
        out.append(live)

for i, frame in enumerate(out):
    print(f"--- frame {i}")
    for r in frame:
        print(r)

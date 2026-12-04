#!/usr/bin/env bash
# Re-record the README demo (assets/demo.tape -> assets/demo.svg).
#
#   assets/record-demo.sh               record, post-process, copy to web/public/
#   assets/record-demo.sh --post-only   just redo the post-processing on the committed
#                                       recording (it is idempotent) and copy it across
#
# Recording needs the SVG-capable VHS fork:
#   brew install agentstation/tap/vhs      # or: go install github.com/agentstation/vhs@latest
#
# Everything else is built from this repo: the tape drives the locally built CLI
# through a `mutato` shim on PATH, against sample/.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
repo="$PWD"

post_only=false
case "${1:-}" in
  "") ;;
  --post-only) post_only=true ;;
  *) echo "usage: $0 [--post-only]" >&2; exit 2 ;;
esac

record() {
  if ! vhs --help 2>&1 | grep -q -- '--no-svg-opt'; then
    echo "error: the vhs on PATH can't write SVG — install the fork:" >&2
    echo "       brew install agentstation/tap/vhs" >&2
    exit 1
  fi

  echo "==> building the CLI"
  dotnet build src/Mutato.Cli -c Release -v quiet --nologo

  echo "==> shimming it onto PATH as 'mutato'"
  shim="$repo/.demo-bin"
  trap 'rm -rf "$shim" "$repo/sample/.mutato"' EXIT
  mkdir -p "$shim"
  ln -sf "$repo/src/Mutato.Cli/bin/Release/net10.0/Mutato.Cli" "$shim/mutato"
  export PATH="$shim:$PATH"

  # Prime NuGet/MSBuild so the recording shows the tool working, not a cold restore
  # — then dirty a source file so the recorded run really does build + instrument
  # (rather than reporting its instrumentation cache as up-to-date).
  echo "==> priming sample/"
  prime=$(cd sample && mutato --plain 2>&1) || true   # exit 2 = survivors, which is the point
  # ...but forget the run history it saved, so the recording is a first run rather
  # than one that replays last run's killers ("history  N mutant(s) → <file>").
  history=$(sed -n 's/^ *history  *[0-9]* mutant(s) → //p' <<<"$prime" | tail -1)
  if [[ -n "$history" ]]; then rm -f "${history/#\~/$HOME}"; fi
  touch sample/SampleLib/Maths.cs

  echo "==> recording"
  # VHS drives a headless Chrome, which blocks every HTTP request (ttyd's page
  # included) until the desktop keyring answers over D-Bus — forever, on a box
  # whose keyring is locked or absent. No session bus, no keyring lookup.
  DBUS_SESSION_BUS_ADDRESS=disabled: vhs assets/demo.tape
}

if ! $post_only; then record; fi

echo "==> post-processing"
# Three fixes, each skipped when already applied, so --post-only can rerun them:
#
#  1. VHS writes width/height but no viewBox, and an SVG without one can't scale
#     when it's rendered through an <img> at any other size — Firefox and Safari
#     crop it instead. Both the README (width="900") and the website's responsive
#     frame do exactly that, so put the viewBox back.
#
#  2. The tag is followed by a full-canvas rect of the MarginFill colour: an opaque
#     mat that squares off the margin and shows through the window chrome's rounded
#     corners. Drop it, so the recording sits on whatever is behind it — GitHub's
#     page background in either theme, the landing page's cream.
#
#  3. The frames play as one `slide` animation that loops forever, which ignores a
#     reader's reduced-motion setting and has no pause control (WCAG 2.2.2). Add a
#     prefers-reduced-motion rule that stops it on the last frame, the finished run.
#     The query is evaluated inside the SVG, so it holds when the page shows the
#     recording through an <img> too.
python3 - <<'PY'
import pathlib, re

p = pathlib.Path("assets/demo.svg")
s = p.read_text()

head = re.match(
    r'<svg xmlns="http://www\.w3\.org/2000/svg" width="(\d+)" height="(\d+)">'
    r'<rect width="\1" height="\2" fill="#[0-9a-fA-F]{6}"/>',
    s,
)
if head:
    w, h = head[1], head[2]
    s = (
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" '
        f'viewBox="0 0 {w} {h}">' + s[head.end():]
    )
elif not re.match(r'<svg [^>]*viewBox="[^"]*"><g ', s):
    raise SystemExit("error: unexpected root <svg> tag — add the viewBox and drop the margin mat by hand")

if "prefers-reduced-motion" not in s:
    slide = re.search(r"@keyframes slide \{(.*?)\}\}", s, re.S)
    if not slide or ".animation-container {" not in s or s.count("</style>") != 1:
        raise SystemExit("error: no `slide` animation where VHS writes it — add the reduced-motion rule by hand")
    last = re.findall(r"translateX\((-?\d+(?:\.\d+)?)px\)", slide[1])[-1]
    s = s.replace(
        "</style>",
        "@media (prefers-reduced-motion: reduce) {"
        f"  .animation-container {{ animation: none; transform: translateX({last}px); }}"
        '  [class^="typing_"] { animation: none; }'
        "}</style>",
    )

p.write_text(s)
PY

# The landing page serves the same recording; public/ is what Astro publishes.
cp assets/demo.svg web/public/demo.svg

ls -lh assets/demo.svg web/public/demo.svg

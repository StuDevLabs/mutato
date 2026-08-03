#!/usr/bin/env bash
# Re-record the README demo (assets/demo.tape -> assets/demo.svg).
#
# Needs the SVG-capable VHS fork:
#   brew install agentstation/tap/vhs      # or: go install github.com/agentstation/vhs@latest
#
# Everything else is built from this repo: the tape drives the locally built CLI
# through a `mutato` shim on PATH, against sample/.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
repo="$PWD"

if ! vhs --help 2>&1 | grep -q -- '--no-svg-opt'; then
  echo "error: the vhs on PATH can't write SVG — install the fork:" >&2
  echo "       brew install agentstation/tap/vhs" >&2
  exit 1
fi

echo "==> building the CLI"
dotnet build src/Mutato.Cli -c Release -v quiet --nologo

echo "==> shimming it onto PATH as 'mutato'"
shim="$repo/.demo-bin"
trap 'rm -rf "$shim" "$repo/sample/mutation-report.html"' EXIT
mkdir -p "$shim"
ln -sf "$repo/src/Mutato.Cli/bin/Release/net10.0/Mutato.Cli" "$shim/mutato"
export PATH="$shim:$PATH"

# Prime NuGet/MSBuild so the recording shows the tool working, not a cold restore
# — then dirty a source file so the recorded run really does build + instrument
# (rather than reporting its instrumentation cache as up-to-date).
echo "==> priming sample/"
(cd sample && mutato --plain >/dev/null 2>&1) || true   # exit 2 = survivors, which is the point
touch sample/SampleLib/Maths.cs

echo "==> recording"
vhs assets/demo.tape

# VHS writes width/height but no viewBox, and an SVG without one can't scale when
# it's rendered through an <img> at any other size — Firefox and Safari crop it
# instead. Both the README (width="900") and the website's responsive frame do
# exactly that, so put the viewBox back.
python3 - <<'PY'
import pathlib
p = pathlib.Path("assets/demo.svg")
s = p.read_text()
old = '<svg xmlns="http://www.w3.org/2000/svg" width="1176" height="636">'
if s.startswith(old):
    p.write_text(old[:-1] + ' viewBox="0 0 1176 636">' + s[len(old):])
elif "viewBox" not in s[:200]:
    raise SystemExit("error: unexpected root <svg> tag — add the viewBox by hand")
PY

# The landing page serves the same recording; public/ is what Astro publishes.
cp assets/demo.svg web/public/demo.svg

ls -lh assets/demo.svg web/public/demo.svg

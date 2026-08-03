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

ls -lh assets/demo.svg

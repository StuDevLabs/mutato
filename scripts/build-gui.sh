#!/usr/bin/env bash
# Builds mutato-gui (the `--gui` window, gui/) in release and puts it where `dotnet pack src/Mutato.Cli` bundles it
# from: gui/dist/<rid>/, the program with the native libraries it loads and the licences of both. With no argument it
# builds for this machine. Native AOT compiles for another architecture of the same system, never for another system:
# macOS builds both of its own RIDs, and so does Windows with the ARM64 C++ tools.
#
#   scripts/build-gui.sh                    # this machine's RID
#   scripts/build-gui.sh osx-arm64 osx-x64
#
# A RID with no window in gui/dist packs without it; `mutato --gui` then says so and runs on.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# In gui/, whose global.json asks for the SDK the window is built with.
cd "$root/gui"

rids=("$@")
if [ ${#rids[@]} -eq 0 ]; then
  rids=("$(dotnet msbuild src/Mutato.Gui -getProperty:NETCoreSdkPortableRuntimeIdentifier)")
fi

for rid in "${rids[@]}"; do
  echo "build-gui: gui/dist/$rid"
  rm -rf "dist/$rid"
  dotnet publish src/Mutato.Gui -c Release -r "$rid" -o "dist/$rid" -nologo
  exe=mutato-gui
  case "$rid" in win-*) exe=mutato-gui.exe ;; esac
  test -f "dist/$rid/$exe" || { echo "build-gui: no $exe in gui/dist/$rid" >&2; exit 1; }
  ls -lR "dist/$rid"
  # Everything in the folder ships in mutato's package, and symbols would double its size.
  symbols="$(find "dist/$rid" -name '*.pdb' -o -name '*.dSYM' -o -name '*.dbg')"
  test -z "$symbols" || { echo "build-gui: debug symbols in the window: $symbols" >&2; exit 1; }
done

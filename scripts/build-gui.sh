#!/usr/bin/env bash
# Builds mutato-gui (the `--gui` window, gui/) in release and puts it where `dotnet pack src/Mutato.Cli`
# bundles it from: gui/dist/<rid>/mutato-gui[.exe]. With no argument it builds for this machine; name rust
# targets to cross-build (macOS builds both of its own: aarch64-apple-darwin and x86_64-apple-darwin).
#
#   scripts/build-gui.sh                              # this machine's RID
#   scripts/build-gui.sh aarch64-apple-darwin x86_64-apple-darwin
#
# A RID with no binary in gui/dist packs without the window; `mutato --gui` then says so and runs on.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root/gui"

rid_of() {
  case "$1" in
    aarch64-apple-darwin) echo osx-arm64 ;;
    x86_64-apple-darwin) echo osx-x64 ;;
    x86_64-pc-windows-msvc) echo win-x64 ;;
    aarch64-pc-windows-msvc) echo win-arm64 ;;
    x86_64-unknown-linux-gnu) echo linux-x64 ;;
    aarch64-unknown-linux-gnu) echo linux-arm64 ;;
    *) echo "build-gui: no RID for rust target $1" >&2; return 1 ;;
  esac
}

targets=("$@")
if [ ${#targets[@]} -eq 0 ]; then
  targets=("$(rustc -vV | sed -n 's/^host: //p')")
fi

for target in "${targets[@]}"; do
  rid="$(rid_of "$target")"
  rustup target add "$target" >/dev/null 2>&1 || true
  echo "build-gui: $target -> gui/dist/$rid"
  cargo build --release --locked -p mutato-gui --target "$target"
  exe=mutato-gui
  case "$target" in *windows*) exe=mutato-gui.exe ;; esac
  mkdir -p "dist/$rid"
  cp "target/$target/release/$exe" "dist/$rid/$exe"
  ls -l "dist/$rid/$exe"
done

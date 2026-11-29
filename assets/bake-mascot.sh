#!/usr/bin/env bash
# Re-bake the init mascot's animation frames (assets/mascot-bake -> src/Mutato.Cli/Assets/mascot-frames.bin).
# Run after changing assets/mascot-bake/MascotArt.cs or its frame schedule; Cli.Tests fails until you do.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
dotnet run --project assets/mascot-bake -c Release -- src/Mutato.Cli/Assets/mascot-frames.bin

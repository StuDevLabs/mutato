#!/usr/bin/env bash
# Pack this worktree's mutato and install it as a private tool, one directory per source state:
#
#   ~/realworld/tools/mutato-<sha>[-dirty-<hash>]/mutato
#
# Prints that path (and nothing else on stdout), so a trial can pin it:
#
#   M=$(scripts/realworld/install-mutato.sh)
#   $M --version
#
# An existing install for the same source state is reused, so call it as often as you like. Each
# pack gets its own package version (<Version>-dev.g<sha>...), never src/Directory.Build.props' plain <Version>:
# NuGet caches a package by id+version, so repacking under the same version silently reinstalls the
# stale build from ~/.nuget/packages. A dirty tree is keyed by a hash of its diff and untracked
# files, so an edit gets a fresh install too.
#
# Options: --force (repack and reinstall even if present). Env: MUTATO_TOOLS_DIR (default
# ~/realworld/tools).
set -euo pipefail

force=0
for a in "$@"; do
  case $a in
    --force) force=1 ;;
    -h|--help) sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown argument: $a" >&2; exit 64 ;;
  esac
done

repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
cd "$repo"
sha=$(git rev-parse --short=9 HEAD)
key=$sha
if [ -n "$(git status --porcelain)" ]; then
  # Diff against HEAD plus the content of every untracked, non-ignored file.
  dirty=$( { git diff HEAD --binary; git ls-files --others --exclude-standard -z | xargs -0r sha1sum; } \
           | sha1sum | cut -c1-8)
  key=$sha-dirty-$dirty
fi

tools=${MUTATO_TOOLS_DIR:-$HOME/realworld/tools}
dest=$tools/mutato-$key
if [ $force = 0 ] && [ -x "$dest/mutato" ]; then
  echo "reusing $dest" >&2
  echo "$dest/mutato"
  exit 0
fi

release=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Directory.Build.props)
version=$release-dev.g$key
rid=$(dotnet --info | awk '/^ *RID:/ {print $2; exit}')
pkgs=$tools/.pack-$key
rm -rf "$pkgs" "$dest"
mkdir -p "$pkgs"

echo "packing mutato $version for $rid ..." >&2
# One RID instead of the csproj's six: a pack for the host is all an install here needs, and is
# several times faster.
dotnet pack src/Mutato.Cli -c Release -o "$pkgs" -p:Version="$version" \
  -p:RuntimeIdentifiers="$rid" -nologo -v q >&2

echo "installing to $dest ..." >&2
dotnet tool install dotnet-mutato --tool-path "$dest" --add-source "$pkgs" --version "$version" >&2
rm -rf "$pkgs"

echo "$dest/mutato"

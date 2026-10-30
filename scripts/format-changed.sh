#!/usr/bin/env bash
# Format the C# files that differ from HEAD (modified, staged or untracked) with Curb.
# Run as the Claude Code Stop hook (.claude/settings.json), so agent edits land formatted
# at the end of each turn; also fine to run by hand before committing.
#
#   scripts/format-changed.sh
#
# Formatting the whole repo is `dotnet curb format .`; CI gates on `dotnet curb check .`.
# Files under tests/fixtures/ and experiments/ are skipped by .editorconfig, not here.
# Never fails the caller: a formatter problem is reported on stderr and the turn goes on.
set -uo pipefail

cd "$(git rev-parse --show-toplevel)" || exit 0

files=()
while IFS= read -r f; do
    [ -f "$f" ] && files+=(-f "$f")
done < <({ git diff --name-only HEAD -- '*.cs'; git ls-files --others --exclude-standard -- '*.cs'; } | sort -u)

[ ${#files[@]} -eq 0 ] && exit 0

# A fresh clone or worktree has not restored the local tool yet; do it once and retry.
if ! out=$(dotnet curb format "${files[@]}" 2>&1); then
    if ! dotnet tool restore >/dev/null 2>&1 || ! out=$(dotnet curb format "${files[@]}" 2>&1); then
        echo "format-changed: curb failed:" >&2
        echo "$out" >&2
    fi
fi
exit 0

#!/usr/bin/env bash
# Claude Code PreToolUse hook (.claude/settings.json, matcher Bash): format what a `git commit`
# is about to commit, so an agent's mid-turn commit can't reach CI unformatted. The Stop hook
# (scripts/format-changed.sh) only runs at the end of a turn, after such commits are made.
#
# Reads the hook JSON on stdin; does nothing unless the command runs `git commit`.
# - A staged file with no unstaged edits is formatted and re-staged.
# - A file staged only in part is checked, not touched: if Curb would change it, the commit is
#   blocked (exit 2) with the list, since re-staging it would sweep in the unstaged hunks.
# - With `git commit -a`/`--all`, every modified tracked file counts as staged.
# A Curb failure (tool not restored, crash) never blocks: it is reported on stderr.
set -uo pipefail

input=$(cat)
cmd=$(jq -r '.tool_input.command // empty' <<<"$input" 2>/dev/null) || exit 0
[[ "$cmd" =~ (^|[[:space:]\;\&\|\(])git([[:space:]]+-C[[:space:]]+[^[:space:]]+)?[[:space:]]+commit([[:space:]]|$) ]] || exit 0

cd "${CLAUDE_PROJECT_DIR:-.}" 2>/dev/null || exit 0
cd "$(git rev-parse --show-toplevel 2>/dev/null)" || exit 0

patterns=('*.cs' '*.fs' '*.fsi' '*.fsx' '*.csproj' '*.fsproj' '*.props' '*.targets' '*.slnx' '*nuget.config')
all=0
[[ "$cmd" =~ commit([^\;\&\|]*)[[:space:]](-[a-zA-Z]*a[a-zA-Z]*|--all)([[:space:]]|$) ]] && all=1

staged=$(git diff --cached --name-only --diff-filter=ACMR -- "${patterns[@]}")
unstaged=$(git diff --name-only --diff-filter=ACMR -- "${patterns[@]}")
if ((all)); then staged=$(printf '%s\n%s\n' "$staged" "$unstaged" | sort -u); unstaged=""; fi

whole=(); partial=()
while IFS= read -r f; do
    [[ -z "$f" || ! -f "$f" ]] && continue
    if grep -qxF -- "$f" <<<"$unstaged"; then partial+=(-f "$f"); else whole+=(-f "$f"); fi
done <<<"$staged"

curb() {
    dotnet curb "$@" 2>&1 || { dotnet tool restore >/dev/null 2>&1 && dotnet curb "$@" 2>&1; }
}

if ((${#whole[@]})); then
    if out=$(curb format "${whole[@]}"); then
        ((all)) || for ((i = 1; i < ${#whole[@]}; i += 2)); do git add -- "${whole[i]}"; done
    else
        echo "format-before-commit: curb format failed (commit not blocked):" >&2
        echo "$out" >&2
    fi
fi

if ((${#partial[@]})); then
    list=$(mktemp)
    if ! curb check --unformatted-list-file "$list" "${partial[@]}" >/dev/null; then
        if [[ -s "$list" ]]; then
            {
                echo "Commit blocked: these partly-staged files are unformatted, and formatting them"
                echo "would mix in their unstaged edits. Run scripts/format-changed.sh, stage what you"
                echo "mean to commit, then commit again:"
                sed "s|^$PWD/||" "$list"
            } >&2
            rm -f "$list"
            exit 2
        fi
    fi
    rm -f "$list"
fi
exit 0

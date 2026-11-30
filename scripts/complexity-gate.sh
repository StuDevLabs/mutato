#!/usr/bin/env bash
# Complexity ratchet (#732): src/ may not get more complex, more coupled or longer than
# build/complexity-baseline.txt says it is. The baseline may only improve.
#
#   scripts/complexity-gate.sh            check; exit 1 naming each offender
#   scripts/complexity-gate.sh --update   rewrite the baseline from the current tree
#
# What it measures:
#   - Builds every src/ C# project with -p:MutatoComplexityGate=true, which turns on CA1502
#     (cyclomatic complexity > 25), CA1505 (maintainability index < 10) and CA1506 (class
#     coupling > 95 per type, > 40 per member) through build/complexity.targets. The build goes
#     to a scratch artifacts path, so every project compiles once and your bin/obj are untouched.
#   - Counts the lines of every tracked src/**/*.cs and *.fs file; one over 1,000 lines is
#     flagged as rule "lines". The analyzers don't see F#; the line count does.
#
# It fails when a member, type or file is flagged that the baseline doesn't list, or when a
# listed one got worse (complexity, coupling or lines up; maintainability index down).
# When something improved it says so: run --update and commit the smaller baseline.
#
# Keying: a baseline line is `file|member|rule|value`. Roslyn's message names only the symbol
# ('DriveLaneAsync'), not its containing type or signature, and the line it reports moves with
# every edit above it, so the key is file + symbol name + rule. Overloads or local functions
# with the same name in one file share a key and are compared as a group: both lists are sorted
# worst first and compared pairwise, which passes exactly when each current value can be matched
# to a distinct baseline value at least as good. More flagged entries under a key than the
# baseline lists is a new offender. A file linked into two projects (src/Shared) is
# reported once per location, keeping the worse value. A partial type is reported at its first
# file in compile order, so a new partial file that sorts earlier moves its key: the run prints
# the new key and the old one as no longer flagged, and --update records the move.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
baseline="$root/build/complexity-baseline.txt"
max_lines=1000

update=false
case "${1:-}" in
  '') ;;
  --update) update=true ;;
  *) echo "usage: $0 [--update]" >&2; exit 2 ;;
esac

scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

# --- analyzer pass --------------------------------------------------------------------------
log="$scratch/build.log"
: > "$log"
cd "$root"
for proj in src/*/*.csproj; do
  # One-off builds: no lingering MSBuild nodes or compiler servers.
  if ! dotnet build "$proj" -p:MutatoComplexityGate=true --artifacts-path "$scratch/artifacts" \
      -nodeReuse:false -p:UseSharedCompilation=false -v:q -clp:NoSummary >> "$log" 2>&1; then
    tail -n 40 "$log" >&2
    echo "complexity-gate: building $proj with the gate on failed (log above)" >&2
    exit 1
  fi
done

# "<path>(line,col): warning CA1502: 'Name' has a cyclomatic complexity of '42'. ..."
# -> "file|line|member|rule|value", one row per source location with the worst value.
sed -nE "s#^ *$root/([^(]+)\(([0-9]+),[0-9]+\): warning (CA150[256]): '([^']+)' [a-z ]+ '([0-9]+)'.*#\1|\2|\4|\3|\5#p" "$log" \
  | awk -F'|' '{ k = $1 "|" $2 "|" $3 "|" $4
                 if (!(k in v) || ($4 == "CA1505" ? $5 < v[k] : $5 > v[k])) v[k] = $5 }
               END { for (k in v) { split(k, p, "|"); print p[1] "|" p[3] "|" p[4] "|" v[k] } }' \
  > "$scratch/members.txt"

# No CA1502 at all means the analyzers never ran (the wiring broke), not that src/ is clean.
if ! grep -q '|CA1502|' "$scratch/members.txt"; then
  echo "complexity-gate: the build reported no CA1502 warnings; the analyzers did not run" \
    "(check build/complexity.targets and src/Directory.Build.targets)" >&2
  exit 1
fi

# --- file sizes -----------------------------------------------------------------------------
git ls-files -z 'src/*.cs' 'src/*.fs' | xargs -0 wc -l \
  | awk -v max="$max_lines" '$2 != "total" && $1 > max { print $2 "|-|lines|" $1 }' \
  > "$scratch/files.txt"

sort "$scratch/members.txt" "$scratch/files.txt" > "$scratch/current.txt"

if $update; then
  {
    echo "# Complexity ratchet baseline: written by scripts/complexity-gate.sh --update; may only improve."
    echo "# file|member|rule|value. CA1502 cyclomatic complexity, CA1505 maintainability index"
    echo "# (lower is worse), CA1506 class coupling, lines = file length (member '-')."
    cat "$scratch/current.txt"
  } > "$baseline"
  echo "complexity-gate: wrote $(wc -l < "$scratch/current.txt") entries to build/complexity-baseline.txt"
  exit 0
fi

if [ ! -f "$baseline" ]; then
  echo "complexity-gate: build/complexity-baseline.txt is missing; run $0 --update" >&2
  exit 1
fi

# --- compare --------------------------------------------------------------------------------
# Rank each key's values worst first, so "file|member|rule" becomes "file|member|rule|rank|value".
rank() {
  awk -F'|' '!/^#/ && NF == 4 { print $1 "|" $2 "|" $3 "|" ($3 == "CA1505" ? $4 : -$4) "|" $4 }' "$1" \
    | sort -t'|' -k1,3 -k4,4n \
    | awk -F'|' '{ k = $1 "|" $2 "|" $3; print k "|" ++n[k] "|" $5 }'
}
rank "$baseline" > "$scratch/base.ranked"
rank "$scratch/current.txt" > "$scratch/cur.ranked"

# Prints FAIL/BETTER lines; exit status 1 when anything failed.
awk -F'|' '
  function worse(rule, now, was) { return rule == "CA1505" ? now < was : now > was }
  NR == FNR { base[$1 "|" $2 "|" $3 "|" $4] = $5; next }
  {
    k = $1 "|" $2 "|" $3 "|" $4; seen[k] = 1
    name = $1 " " $2 " " $3
    if (!(k in base)) { print "FAIL new: " name " = " $5; failed = 1 }
    else if (worse($3, $5, base[k])) { print "FAIL worse: " name " " base[k] " -> " $5; failed = 1 }
    else if ($5 != base[k]) print "BETTER: " name " " base[k] " -> " $5
  }
  END {
    for (k in base) if (!(k in seen)) {
      split(k, p, "|"); print "BETTER: " p[1] " " p[2] " " p[3] " " base[k] " -> no longer flagged"
    }
    exit failed
  }' "$scratch/base.ranked" "$scratch/cur.ranked" > "$scratch/verdict.txt" && status=0 || status=$?

if grep -q '^BETTER' "$scratch/verdict.txt"; then
  grep '^BETTER' "$scratch/verdict.txt" | sort
  echo "complexity-gate: ratchet down: run scripts/complexity-gate.sh --update and commit build/complexity-baseline.txt"
fi
if [ "$status" -ne 0 ]; then
  grep '^FAIL' "$scratch/verdict.txt" | sort >&2
  echo "complexity-gate: src/ got more complex, more coupled or longer than build/complexity-baseline.txt allows." >&2
  echo "Split the flagged member, type or file. Thresholds: CA1502 > 25, CA1505 < 10, CA1506 > 40 per member / 95 per type, files > $max_lines lines." >&2
  exit 1
fi
echo "complexity-gate: ok ($(wc -l < "$scratch/current.txt") baselined entries checked)"

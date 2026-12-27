#!/usr/bin/env bash
# Which of the small suites a pull request needs. Reads the changed paths on stdin, one per line, and prints
# rewriter=, fsc= and agent= true/false lines for $GITHUB_OUTPUT.
#
#   git diff --name-only --no-renames HEAD^1 HEAD | scripts/ci/suites-to-run.sh
#
# The lists name what can NOT affect a suite, so a path nobody listed (a new project, a workflow, global.json)
# runs it. If a suite starts reading one of the folders listed for it, take that folder off its list.
set -euo pipefail

rewriter=false fsc=false agent=false seen=false
while IFS= read -r path || [ -n "$path" ]; do
  [ -n "$path" ] || continue
  seen=true

  # Read by none of the three.
  case "$path" in
    *.md | docs/* | web/* | gui/* | experiments/* | sample/* | assets/* | LICENSE) continue ;;
    src/Mutato.Cli/* | src/Mutato.Testing/*) continue ;;
    tests/Cli.Tests/* | tests/Engine.Tests/* | tests/fixtures/*) continue ;;
  esac

  # The agent, the host drivers and their contract: the rewriters never load them.
  case "$path" in
    src/Mutato.Agent/* | src/Mutato.HostContract/* | src/Mutato.*Driver/* | tests/Agent.Tests/*) agent=true; continue ;;
  esac

  # The F# suite compiles files from the C# wrapper; nothing goes the other way.
  case "$path" in
    src/Mutato.CscWrapper/*) rewriter=true fsc=true ;;
    src/Mutato.FscWrapper/* | tests/FscRewriter.Tests/*) fsc=true ;;
    tests/Rewriter.Tests/*) rewriter=true ;;
    *) rewriter=true fsc=true agent=true ;;
  esac
done

# No paths at all means the diff went wrong, not that nothing changed.
[ "$seen" = true ] || rewriter=true fsc=true agent=true

printf 'rewriter=%s\nfsc=%s\nagent=%s\n' "$rewriter" "$fsc" "$agent"

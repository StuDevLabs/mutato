#!/usr/bin/env bash
# Publish a mutation report to the Tailscale-served reports directory, so it can be
# reviewed from any device on the tailnet. Prints the URL it landed on.
#
#   scripts/publish-report.sh                         # publish .mutato/reports/mutation-report.html
#   scripts/publish-report.sh --label polly           # name it explicitly
#   scripts/publish-report.sh path/to/report.html
#   scripts/publish-report.sh --reindex               # rebuild the index after deleting reports by hand
#
# One-time setup of the serve endpoint lives in docs/agents/sharing-reports.md.
set -euo pipefail

REPORTS_DIR="${MUTATO_REPORTS_DIR:-$HOME/mutato-reports}"
REPORT=".mutato/reports/mutation-report.html"
LABEL=""
REINDEX_ONLY=false

while [ $# -gt 0 ]; do
    case "$1" in
        --label) LABEL="$2"; shift 2 ;;
        --reports-dir) REPORTS_DIR="$2"; shift 2 ;;
        --reindex) REINDEX_ONLY=true; shift ;;
        -h|--help) sed -n '2,10p' "$0" | cut -c3-; exit 0 ;;
        *) REPORT="$1"; shift ;;
    esac
done

if [ "$REINDEX_ONLY" = false ] && [ ! -f "$REPORT" ]; then
    echo "no report at $REPORT — run mutato first (see docs/agents/sharing-reports.md)" >&2
    exit 1
fi

# The report's own title (e.g. "SampleLib.dll") is the best default name for it.
if [ "$REINDEX_ONLY" = false ] && [ -z "$LABEL" ]; then
    LABEL="$(python3 -c '
import json, re, sys
h = open(sys.argv[1], encoding="utf-8").read()
i = h.index("window.REPORT=") + len("window.REPORT=")
d, _ = json.JSONDecoder().raw_decode(h[i:])
print(re.sub(r"[^a-z0-9]+", "-", d.get("title", "report").lower().removesuffix(".dll")).strip("-"))
' "$REPORT" 2>/dev/null || echo report)"
fi

mkdir -p "$REPORTS_DIR"
NAME=""
if [ "$REINDEX_ONLY" = false ]; then
    NAME="$(date +%Y-%m-%d-%H%M)-${LABEL}.html"
    cp "$REPORT" "$REPORTS_DIR/$NAME"
fi

# Rebuild the landing page across every published report. Counts come from the
# report's own `window.REPORT` payload, so a report that predates a format change
# still lists — it just shows no counts.
python3 - "$REPORTS_DIR" <<'PY'
import html, json, os, sys
from collections import Counter

d = sys.argv[1]
rows = []
for name in sorted(os.listdir(d), reverse=True):
    if not name.endswith(".html") or name == "index.html":
        continue
    title, generated, counts = name, "", Counter()
    try:
        h = open(os.path.join(d, name), encoding="utf-8").read()
        i = h.index("window.REPORT=") + len("window.REPORT=")
        r, _ = json.JSONDecoder().raw_decode(h[i:])
        title = r.get("title") or name
        generated = r.get("generated", "")
        counts = Counter(m.get("status") for f in r.get("files", []) for m in f.get("mutants", []))
    except Exception:
        pass
    scored = counts["Killed"] + counts["Survived"]
    score = f"{100 * counts['Killed'] / scored:.1f}%" if scored else "—"
    rows.append((name, title, generated, score, counts))

body = "\n".join(
    f'''    <li><a href="{html.escape(n)}">{html.escape(t)}</a>
      <span class="meta">{html.escape(g)}</span>
      <span class="score">{s}</span>
      <span class="meta">{c["Killed"]} killed · <b>{c["Survived"]} survived</b> · {c["NoCoverage"]} no-cover</span></li>'''
    for n, t, g, s, c in rows
) or '    <li class="meta">nothing published yet</li>'

open(os.path.join(d, "index.html"), "w", encoding="utf-8").write(f'''<!doctype html>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>mutato reports</title>
<style>
  :root {{ color-scheme: dark light }}
  body {{ font: 15px ui-monospace, SFMono-Regular, Menlo, monospace; max-width: 60rem;
         margin: 3rem auto; padding: 0 1.5rem; background: #11151c; color: #d8dee9 }}
  h1 {{ font-size: 1.4rem; margin-bottom: .2rem }}
  ul {{ list-style: none; padding: 0 }}
  li {{ display: grid; grid-template-columns: 1fr auto auto auto; gap: 1.5rem;
        align-items: baseline; padding: .7rem 0; border-bottom: 1px solid #222b36 }}
  a {{ color: #8ed19a; text-decoration: none }}
  a:hover {{ text-decoration: underline }}
  .meta {{ color: #7d8899; font-size: .85em }}
  .score {{ font-weight: 700 }}
  b {{ color: #e98fa0 }}
</style>
<h1>mutato reports</h1>
<p class="meta">newest first · published by scripts/publish-report.sh</p>
<ul>
{body}
</ul>
''')
PY

HOST="$(tailscale status --json 2>/dev/null | jq -r '.Self.DNSName | rtrimstr(".")' || true)"
if [ -z "$HOST" ] || [ "$HOST" = "null" ]; then
    echo "published: $REPORTS_DIR/${NAME:-index.html} (tailscale not reachable — no URL)"
    exit 0
fi

if ! tailscale serve status 2>/dev/null | grep -q "$REPORTS_DIR"; then
    echo "warning: $REPORTS_DIR is not being served — see docs/agents/sharing-reports.md" >&2
fi

[ -n "$NAME" ] && echo "published: https://${HOST}/${NAME}"
echo "index:     https://${HOST}/"

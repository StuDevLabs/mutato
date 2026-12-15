#!/usr/bin/env python3
"""summarize.py: the spike's tables from ~/.cache/criu-warm-worker-restore-spike/runs (measure.sh's output).

Cost per suite and arm (median and total wall, CPU, peak RSS over the same mutants), start-up probes, dump cost and
verdict agreement: each arm against mutato's own run, and restore against the fresh-process arms.
"""
import json
import statistics as st
import sys
from pathlib import Path

R = Path.home() / ".cache" / "criu-warm-worker-restore-spike" / "runs"
ARMS = ["cold", "freshcold", "restorecoldprejit", "restorecold"]
NAMES = {"cold": "mutato's cold one-shot", "freshcold": "parked worker, spawned fresh",
         "restorecoldprejit": "parked worker, restored (pre-JIT image)",
         "restorecold": "parked worker, restored (plain image)"}


def load(p):
    return [json.loads(l) for l in p.read_text().splitlines()] if p.exists() else []


def mutato_verdicts(suite):
    out = {}
    for name in (f"{suite}.cold.tsv", f"{suite}.extra.tsv"):
        p = R / "baseline" / name
        if p.exists():
            for l in p.read_text().splitlines():
                f = l.split("\t")
                out[int(f[0])] = (f[1], f[2])
    return out


def norm(v):
    # mutato scores a timeout or a stall as a kill
    return "Killed" if v in ("Killed", "Timeout", "Stalled") else v


def med(xs):
    xs = [x for x in xs if x is not None]
    return st.median(xs) if xs else None


def fmt(x, nd=2):
    return "–" if x is None else f"{x:.{nd}f}"


def main(suites):
    for suite in suites:
        mv = mutato_verdicts(suite)
        print(f"\n## {suite}\n")
        d = {}
        for tag in (suite, suite + "-prejit"):
            p = R / f"dump-{tag}.json"
            if p.exists():
                m = json.loads(p.read_text())
                print(f"- image {tag}: spawn->READY {fmt(m['spawn_to_ready_s'])} s, CPU {fmt(m['cpu_at_ready_s'])} s, "
                      f"RSS {m['mem_at_ready'].get('VmRSS', 0):.0f} MB, {m['mem_at_ready'].get('Threads')} threads; "
                      f"dump {m['dump_s'] * 1000:.0f} ms, image {m['image_bytes'] / 1e6:.1f} MB "
                      f"(pages {m['pages_bytes'] / 1e6:.1f} MB); mutants reached before READY: {m['parked_mutants']}")
        print("\nStart-up only (10 each): median wall to first reply / CPU / RSS\n")
        print("| arm | wall s | CPU s | RSS MB |\n|---|---|---|---|")
        for arm in ("fresh", "restore", "restoreprejit"):
            rs = load(R / f"probe-{suite}-{arm}.jsonl")
            if rs:
                print(f"| {arm} | {fmt(med(r['ready_s'] for r in rs), 3)} | {fmt(med(r['cpu_s'] for r in rs), 3)} | "
                      f"{fmt(med(r['rss_mb'] for r in rs), 0)} |")
        for arm in ARMS:
            d[arm] = {r["mutant"]: r for r in load(R / f"run-{suite}-{arm}.jsonl")}
        full = [set(d[k]) for k in ("cold", "freshcold", "restorecoldprejit") if d[k]]
        common = set.intersection(*full) if full else set()
        sub = set(d["restorecold"]) & common if d["restorecold"] else common
        print(f"\nCold reads, start to verdict ({len(common)} mutants in every arm)\n")
        print("| arm | n | median wall s | median CPU s | total wall s | total CPU s | median peak RSS MB |")
        print("|---|---|---|---|---|---|---|")
        for arm in ARMS:
            rs = [d[arm][m] for m in sorted(common if arm != "restorecold" else sub) if m in d[arm]]
            if not rs:
                continue
            rss = [r.get("hwm_mb") for r in rs]
            print(f"| {NAMES[arm]} | {len(rs)} | {fmt(med(r['wall_s'] for r in rs))} | {fmt(med(r['cpu_s'] for r in rs))} | "
                  f"{fmt(sum(r['wall_s'] or 0 for r in rs), 1)} | {fmt(sum(r['cpu_s'] or 0 for r in rs), 1)} | "
                  f"{fmt(med(rss), 0)} |")
        # Split by verdict: kills stop early, survivors run the whole suite.
        for verdict in ("Killed", "Survived"):
            ms = [m for m in common if norm(d["cold"].get(m, {}).get("verdict")) == verdict]
            if not ms:
                continue
            row = []
            for arm in ("cold", "freshcold", "restorecoldprejit"):
                rs = [d[arm][m] for m in ms]
                row.append(f"{arm} {fmt(med(r['wall_s'] for r in rs))} s / {fmt(med(r['cpu_s'] for r in rs))} s")
            print(f"\n- {verdict} ({len(ms)}): median wall / CPU — " + "; ".join(row))
        print("\nVerdicts\n")
        for arm in ARMS:
            if not d[arm]:
                continue
            agree = [m for m in d[arm] if m in mv and norm(d[arm][m]["verdict"]) == norm(mv[m][0])]
            dis = [(m, d[arm][m]["verdict"], mv[m][0]) for m in sorted(d[arm]) if m in mv
                   and norm(d[arm][m]["verdict"]) != norm(mv[m][0])]
            print(f"- {NAMES[arm]} vs mutato: {len(agree)}/{len(agree) + len(dis)} agree; differ: {dis}")
        for a, b in (("restorecoldprejit", "freshcold"), ("restorecoldprejit", "cold"), ("restorecold", "freshcold"),
                     ("freshcold", "cold")):
            ms = sorted(set(d[a]) & set(d[b]))
            if not ms:
                continue
            dis = [(m, d[a][m]["verdict"], d[b][m]["verdict"]) for m in ms
                   if norm(d[a][m]["verdict"]) != norm(d[b][m]["verdict"])]
            print(f"- {a} vs {b}: {len(ms) - len(dis)}/{len(ms)} agree; differ: {dis}")


if __name__ == "__main__":
    main(sys.argv[1:] or ["polly", "dynamicexpresso", "kevlar"])

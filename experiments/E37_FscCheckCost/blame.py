#!/usr/bin/env python3
"""E37 part 2 — where does the compiler blame a bad composition-operand swap?

The typed tier (M4) exists to avoid EMITTING type-invalid operand swaps. The stated
alternative is a syntactic proxy under the fsc backstop: emit the swap blind, let the
real fsc reject it, let the backstop drop the arm. That alternative is only viable if
the compiler's error lands INSIDE the mutated span — an error the backstop cannot
attribute reverts the whole file, taking every other mutant in it down.

So: take real Giraffe composition sites, swap the operands, compile with the real fsc
using the captured production argv, and record where the diagnostics land.

Two shapes per site:
  raw   — a bare operand swap (no schema)
  chain — the shape fsc-mutato actually emits: an if/else Sel arm, whose arms must unify
"""
import json, os, re, subprocess, sys, shutil

HERE = os.path.dirname(os.path.abspath(__file__))
GIRAFFE = os.path.expanduser("~/conductor/workspaces/Giraffe/src/Giraffe")
FSC = os.environ.get("FSC_REAL_DLL", "/usr/local/share/dotnet/sdk/10.0.302/FSharp/fsc.dll")
RSP = os.path.join(HERE, "scratch", "Giraffe.rsp")

# (file, 1-based line, original fragment, swapped fragment, expectation)
SITES = [
    ("Core.fs",             63, "Some >> Task.FromResult", "Task.FromResult >> Some", "type error"),
    ("EndpointRouting.fs",  88, "int >> box",               "box >> int",              "type error"),
    ("EndpointRouting.fs", 332, "ce >> f",                  "f >> ce",                 "type error"),
    ("EndpointRouting.fs", 375, "configureEndpoint >> ce",  "ce >> configureEndpoint",  "type error"),
    ("FormatExpressions.fs", 42, "int32 >> box",            "box >> int32",            "type error"),
    ("EndpointRouting.fs", 318, "httpHandler >=> h",        "h >=> httpHandler",       "valid mutant"),
]

# A runtime-opaque bool: the compiler cannot fold it away, so BOTH arms are type-checked
# exactly as they are under a real Sel chain.
COND = "(System.Environment.CommandLine.Length > 0)"

# fsc-mutato's own backstop regex, verbatim (RewriteCore.fs:544) — the blame decision
# under test is the production one: only the error's START position is available.
ERR = re.compile(r"^\s*(?P<file>.+?)\s*\((?P<l>\d+),(?P<c>\d+)[^)]*\)\s*:\s*error\s+(?P<code>FS\d+)")


def compile_once():
    r = subprocess.run(["dotnet", FSC, "@" + RSP], cwd=GIRAFFE,
                       capture_output=True, text=True)
    out = r.stdout + r.stderr
    errs = []
    for line in out.splitlines():
        m = ERR.match(line)
        if m:
            errs.append((os.path.basename(m.group("file")), int(m.group("l")), int(m.group("c")),
                         m.group("code"), line.strip()[:200]))
    return errs


def run(shape):
    print(f"\n=== shape: {shape} ===")
    for fname, lineno, orig, swapped, expect in SITES:
        path = os.path.join(GIRAFFE, fname)
        backup = path + ".e37bak"
        shutil.copy2(path, backup)
        try:
            lines = open(path).read().split("\n")
            src = lines[lineno - 1]
            assert orig in src, f"{fname}:{lineno} does not contain {orig!r}: {src!r}"
            if shape == "raw":
                lines[lineno - 1] = src.replace(orig, swapped, 1)
            else:
                lines[lineno - 1] = src.replace(
                    orig, f"(if {COND} then {orig} else {swapped})", 1)
            open(path, "w").write("\n".join(lines))
            errs = compile_once()
            if not errs:
                print(f"  {fname}:{lineno} [{expect}] -> COMPILES CLEAN")
                continue
            def on(e):
                return e[0] == fname and e[1] == lineno
            verdict = "ATTRIBUTABLE" if all(on(e) for e in errs) else (
                "partly off-site" if any(on(e) for e in errs) else "*** ALL OFF-SITE ***")
            print(f"  {fname}:{lineno} [{expect}] -> {len(errs)} error(s), {verdict}")
            for e in errs[:4]:
                print(f"      {'on-site  ' if on(e) else 'ELSEWHERE'} {e[4]}")
        finally:
            shutil.move(backup, path)
            os.utime(path, None)   # a restored OLD mtime makes the next build a no-op


def run_all_at_once():
    """Does ONE probe pass surface EVERY bad arm, or do they mask each other?

    The backstop drops every blamed arm per pass and re-splices; it bails to
    pass-through after 10 passes. If N bad arms need N passes, a real target loses
    everything. If one pass reports them all, the loop converges in two.
    """
    print("\n=== all sites swapped simultaneously (chain shape) ===")
    backups = {}
    try:
        for fname, lineno, orig, swapped, _ in SITES:
            path = os.path.join(GIRAFFE, fname)
            if path not in backups:
                backups[path] = open(path).read()
            lines = open(path).read().split("\n")
            src = lines[lineno - 1]
            lines[lineno - 1] = src.replace(orig, f"(if {COND} then {orig} else {swapped})", 1)
            open(path, "w").write("\n".join(lines))
        errs = compile_once()
        print(f"  {len(errs)} error(s) in ONE pass:")
        for e in errs:
            print(f"      {e[0]}:{e[1]} {e[3]}")
    finally:
        for path, text in backups.items():
            open(path, "w").write(text)
            os.utime(path, None)


if __name__ == "__main__":
    for shape in ("raw", "chain"):
        run(shape)
    run_all_at_once()

#!/usr/bin/env python3
"""CRIU warm-restore spike harness (#982, docs/SPIKE-CRIU-WARM-RESTORE.md).

Drives mutato's own warm worker (the agent as a startup hook in the suite's `dotnet exec`) without the orchestrator:

  cover <suite>                         one COVER pass in a fresh worker; writes every test uid
  checkpoint <suite> [--prejit]         spawn a worker, wait for READY, `criu dump` it; writes the image + meta.json
  run <suite> --arm fresh|restore ...   per mutant: start a worker (spawn, or restore the image), send one RUN over
                                        every test uid, read RES, kill it; JSONL of wall/CPU/RSS and the verdict
  probe <suite> --arm fresh|restore     start-up only: spawn->READY against restore->first reply (STATS), n times
  par <suite> --arm cold|restore --k K  K cold reads at once (restores of one image, or fresh processes)

The restore arm runs `sudo -n unshare --pid --fork --mount-proc criu restore` so copies of one image can run at once
(each in its own pid namespace) and hands the restored process fresh stdio pipes with --inherit-fd. CPU is the
rusage of the reaped tree (sudo -> unshare -> criu -> dotnet), so criu's own restore work counts.
"""
import argparse
import json
import os
import resource
import shutil
import signal
import subprocess
import sys
import threading
import time
from pathlib import Path

SCRATCH = Path.home() / ".cache" / "criu-warm-worker-restore-spike"
TOOL = Path(os.environ.get("MUTATO_TOOL", str(Path.home() / "realworld/tools/mutato-8156143c8-dirty-bbfd154a")))
CLK = os.sysconf("SC_CLK_TCK")
# SPIKE_UNPRIV=1: no root. A copy of criu with file capabilities (setcap cap_checkpoint_restore,cap_sys_ptrace+eip
# <scratch>/priv/criu) dumps and restores with --unprivileged, in the caller's own pid namespace, so a restore needs
# the image's pid free and one image serves one restore at a time.
UNPRIV = os.environ.get("SPIKE_UNPRIV") == "1"
CRIU_UNPRIV = str(SCRATCH / "priv" / "criu")

SUITES = {
    "polly": ("clones/polly/test/Polly.Core.Tests/bin/mutato-debug_net10.0/Polly.Core.Tests.dll", "xunit", 30000),
    "kevlar": ("clones/kevlar/tests/Kevlar.Tests/bin/mutato-release_net10.0/Kevlar.Tests.dll", "tunit", 90000),
    "dynamicexpresso": ("clones/dynamicexpresso/test/DynamicExpresso.UnitTest/bin/mutato-Debug/net9.0/"
                        "DynamicExpresso.UnitTest.dll", "nunit", 30000),
}


def agent_dll():
    hits = sorted(TOOL.glob(".store/**/agent/mutato-agent.dll"))
    if not hits:
        sys.exit(f"no agent under {TOOL}")
    return str(hits[0])


def suite_paths(suite):
    rel, host, timeout = SUITES[suite]
    dll = SCRATCH / rel
    if not dll.exists():
        cands = sorted(dll.parent.parent.glob(f"mutato-*/{dll.name}"))
        if not cands:
            sys.exit(f"no tests dll for {suite} at {dll}")
        dll = cands[0]
    return dll, host, timeout


def worker_env(suite, extra=None):
    dll, host, _ = suite_paths(suite)
    run_temp = SCRATCH / "runtemp"
    run_temp.mkdir(parents=True, exist_ok=True)
    env = {k: v for k, v in os.environ.items()
           if not k.startswith("MUTATO_") and k not in ("GITHUB_STEP_SUMMARY", "TUNIT_AGGREGATE_DIR")}
    env.update({
        "DOTNET_STARTUP_HOOKS": agent_dll(),
        "MUTATO_AGENT_ARGS": "\n".join(["--test-assembly", str(dll), "--host", host]),
        "TESTINGPLATFORM_TELEMETRY_OPTOUT": "1",
        "DiffEngine_Disabled": "true",
        "Verify_DisableClipboard": "true",
        "Verify_AssertOnly": "true",
        "Verify_FailFast": "true",
        "TUNIT_DISABLE_HTML_REPORTER": "true",
        "DOTNET_TieredPGO": "0",
        "MUTATO_RUN_TEMP": str(run_temp),
        "TMPDIR": str(SCRATCH / "tmp"),
        # The diagnostics IPC socket is bound at a path named by pid; two restores of one image would both bind it.
        "DOTNET_EnableDiagnostics": "0",
    })
    (SCRATCH / "tmp").mkdir(exist_ok=True)
    env.update(extra or {})
    return env, dll


def proc_cpu_s(pid):
    try:
        f = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
        return (int(f[11]) + int(f[12])) / CLK
    except OSError:
        return None


def proc_mem_mb(pid):
    out = {}
    try:
        for line in Path(f"/proc/{pid}/status").read_text().splitlines():
            k, _, v = line.partition(":")
            if k in ("VmRSS", "VmHWM", "Threads"):
                out[k] = int(v.split()[0]) / 1024 if k != "Threads" else int(v)
    except OSError:
        pass
    return out


def pipe_inode(pid, fd):
    link = os.readlink(f"/proc/{pid}/fd/{fd}")
    assert link.startswith("pipe:["), link
    return link


class Lines:
    """Reads a pipe line by line on a thread, with timestamps."""

    def __init__(self, f, echo=None):
        self.f, self.lines, self.cv, self.echo = f, [], threading.Condition(), echo
        threading.Thread(target=self._pump, daemon=True).start()

    def _pump(self):
        for raw in self.f:
            line = raw.decode("utf-8", "replace").rstrip("\n")
            if self.echo:
                self.echo.write(line + "\n")
                self.echo.flush()
            with self.cv:
                self.lines.append((time.monotonic(), line))
                self.cv.notify_all()
        with self.cv:
            self.lines.append((time.monotonic(), None))
            self.cv.notify_all()

    def wait_for(self, pred, timeout, start=0):
        deadline = time.monotonic() + timeout
        i = start
        with self.cv:
            while True:
                while i < len(self.lines):
                    t, line = self.lines[i]
                    i += 1
                    if line is None:
                        return None, None, i
                    if pred(line):
                        return t, line, i
                left = deadline - time.monotonic()
                if left <= 0:
                    return None, None, i
                self.cv.wait(left)


def spawn_worker(suite, extra=None, stderr_log=None):
    env, dll = worker_env(suite, extra)
    p = subprocess.Popen(["dotnet", "exec", str(dll)], cwd=str(dll.parent), env=env, stdin=subprocess.PIPE,
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True)
    out = Lines(p.stdout)
    err = Lines(p.stderr, echo=stderr_log)
    return p, out, err


def descendants(root):
    kids = {}
    for d in os.listdir("/proc"):
        if d.isdigit():
            try:
                ppid = int(Path(f"/proc/{d}/stat").read_text().rsplit(")", 1)[1].split()[1])
            except (OSError, IndexError):
                continue
            kids.setdefault(ppid, []).append(int(d))
    out, todo = [], [root]
    while todo:
        p = todo.pop()
        for c in kids.get(p, []):
            out.append(c)
            todo.append(c)
    return out


def find_dotnet(root, timeout=10):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        for pid in descendants(root):
            try:
                if Path(f"/proc/{pid}/comm").read_text().strip() == "dotnet":
                    return pid
            except OSError:
                pass
        time.sleep(0.002)
    return None


def reap(p):
    _, status, ru = os.wait4(p.pid, 0)
    p.returncode = os.waitstatus_to_exitcode(status)
    return ru.ru_utime + ru.ru_stime


def all_uids(suite):
    f = SCRATCH / "uids" / f"{suite}.txt"
    return [u for u in f.read_text().splitlines() if u]


def cmd_cover(a):
    out_dir = SCRATCH / "uids"
    out_dir.mkdir(parents=True, exist_ok=True)
    cov = out_dir / f"{a.suite}.cov"
    with open(out_dir / f"{a.suite}.cover.stderr", "w") as log:
        p, out, err = spawn_worker(a.suite, stderr_log=log)
        t, line, i = out.wait_for(lambda l: l.startswith("READY"), 300)
        print("ready:", line)
        p.stdin.write(f"COVER {cov}\n".encode())
        p.stdin.flush()
        t, line, i = out.wait_for(lambda l: l.startswith("COVERED"), 1800, i)
        print("covered:", line)
        p.stdin.write(b"BYE\n")
        p.stdin.flush()
        p.wait(60)
    uids = [l.split("\t")[0] for l in Path(str(cov) + ".time").read_text().splitlines() if l]
    (out_dir / f"{a.suite}.txt").write_text("\n".join(uids) + "\n")
    print(f"{len(uids)} uids")


def image_dir(suite, prejit, cold=False):
    return SCRATCH / "images" / (suite + ("-prejit" if prejit else "") + ("-cold" if cold else "")
                                 + ("-unpriv" if UNPRIV else ""))


def cmd_checkpoint(a):
    img = image_dir(a.suite, a.prejit, a.cold)
    if img.exists():
        subprocess.run(([] if UNPRIV else ["sudo", "-n"]) + ["rm", "-rf", str(img)], check=True)
    img.mkdir(parents=True)
    park = img.parent / f"{img.name}.park.tsv"
    extra = {"MUTATO_SPIKE_PARK": str(park)}
    if a.prejit:
        extra["MUTATO_SPIKE_PREJIT"] = "1"
    if a.cold:
        extra["MUTATO_SPIKE_COLD"] = "1"
    with open(img.parent / f"{img.name}.stderr", "w") as log:
        t0 = time.monotonic()
        p, out, err = spawn_worker(a.suite, extra, stderr_log=log)
        t, line, i = out.wait_for(lambda l: l.startswith("READY"), 600)
        if line is None:
            sys.exit("worker never READY")
        ready_s = t - t0
        cpu = proc_cpu_s(p.pid)
        mem = proc_mem_mb(p.pid)
        inodes = {fd: pipe_inode(p.pid, fd) for fd in (0, 1, 2)}
        time.sleep(a.settle)  # let tiering's background compile and the finalizer go quiet
        cpu_settled = proc_cpu_s(p.pid)
        d0 = time.monotonic()
        criu = [CRIU_UNPRIV, "dump", "--unprivileged"] if UNPRIV else ["sudo", "-n", "criu", "dump"]
        r = subprocess.run(criu + ["-t", str(p.pid), "-D", str(img), "-o", "dump.log", "-v2"] + a.criu_args,
                           capture_output=True, text=True)
        dump_s = time.monotonic() - d0
        rc = p.wait(30)
    size = sum(f.stat().st_size for f in img.iterdir() if f.is_file())
    pages = sum(f.stat().st_size for f in img.glob("pages-*.img"))
    meta = {"suite": a.suite, "prejit": a.prejit, "cold": a.cold, "pid": p.pid, "ready_line": line, "spawn_to_ready_s": ready_s,
            "cpu_at_ready_s": cpu, "cpu_before_dump_s": cpu_settled, "mem_at_ready": mem, "inodes": inodes,
            "dump_s": dump_s, "dump_rc": r.returncode, "dump_stderr": r.stderr[-2000:], "worker_exit": rc,
            "image_bytes": size, "pages_bytes": pages,
            "parked_mutants": len(park.read_text().splitlines()) if park.exists() else None}
    (img / "meta.json").write_text(json.dumps(meta, indent=2))
    print(json.dumps(meta, indent=2))
    if r.returncode != 0:
        subprocess.run(["sudo", "-n", "tail", "-30", str(img / "dump.log")])
        sys.exit(1)


def start_restore(img, meta, log_name):
    if UNPRIV:
        cmd = [CRIU_UNPRIV, "restore", "--unprivileged", "-D", str(img), "-o", log_name, "-v1"]
    else:
        cmd = ["sudo", "-n", "unshare", "--pid", "--fork", "--mount-proc", "criu", "restore", "-D", str(img),
               "-o", log_name, "-v1"]
    for fd in (0, 1, 2):
        cmd += ["--inherit-fd", f"fd[{fd}]:{meta['inodes'][str(fd)]}"]
    return subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                            start_new_session=True)


def run_command(mutant, timeout_ms, uids):
    return f"RUN {mutant} {timeout_ms} 0 0" + "".join(f"\t{u}\u001f0" for u in uids) + "\n"


def one(a, mutant, uids, img=None, meta=None, n=0):
    """One cold read of `mutant`: start a worker, RUN every test with the mutant active, RES, kill."""
    _, _, timeout_ms = suite_paths(a.suite)
    logdir = SCRATCH / "runs" / a.label
    logdir.mkdir(parents=True, exist_ok=True)
    rec = {"suite": a.suite, "arm": a.arm, "mutant": mutant, "n": n}
    with open(logdir / f"{mutant}-{n}.stderr", "w") as log:
        t0 = time.monotonic()
        if a.arm == "cold":
            return cold_one(a, mutant, timeout_ms, rec, log, t0)
        if a.arm in ("freshcold", "restorecold"):
            return parked_cold_one(a, mutant, timeout_ms, rec, log, t0, img, meta)
        if a.arm == "fresh":
            p, out, err = spawn_worker(a.suite, stderr_log=log)
            t, line, i = out.wait_for(lambda l: l.startswith("READY"), 300)
            if line is None:
                rec["error"] = "no READY"
            rec["ready_s"] = (t - t0) if t else None
            pid = p.pid
        else:
            p = start_restore(img, meta, f"restore-{mutant}-{n}.log")
            out = Lines(p.stdout)
            err = Lines(p.stderr, echo=log)
            i = 0
            pid = None
        p.stdin.write(run_command(mutant, timeout_ms, uids).encode())
        p.stdin.flush()
        t, line, i = out.wait_for(lambda l: l.startswith("RES "), timeout_ms / 1000 + 60, i)
        t_res = time.monotonic()
        if pid is None:
            pid = find_dotnet(p.pid, 1)
        mem = proc_mem_mb(pid) if pid else {}
        rec.update({"res": line, "wall_s": (t - t0) if t else None, "rss_mb": mem.get("VmRSS"),
                    "hwm_mb": mem.get("VmHWM"), "threads": mem.get("Threads")})
        if pid:
            try:
                os.kill(pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
        try:
            p.stdin.close()
        except BrokenPipeError:
            pass
        rec["cpu_s"] = reap(p)
        rec["exit"] = p.returncode
    if line:
        f = line.split("\t")[0].split()
        passed, failed, cancelled = int(f[2]), int(f[3]), f[4]
        rec.update({"passed": passed, "failed": failed, "cancelled": cancelled,
                    "verdict": "Killed" if failed > 0 else ("Timeout" if cancelled == "1" else "Survived")})
        if failed:
            rec["killed_by"] = line.split("\t")[1][:200] if "\t" in line else None
    else:
        rec["verdict"] = "NoResult"
    return rec


def cold_one(a, mutant, timeout_ms, rec, log, t0):
    """mutato's own cold one-shot, as ColdSweep starts it: the agent with --cold-run (xUnit, NUnit, VSTest), or a
    bare `dotnet exec tests.dll --fail-fast` (TUnit), with the mutant active from process start. Timed to exit."""
    _, host, _ = suite_paths(a.suite)
    extra = {"MUTANT_ACTIVE_ID": str(mutant), "MUTANT_DEADLINE_MS": str(timeout_ms)}
    env, dll = worker_env(a.suite, extra)
    if host == "tunit":
        del env["DOTNET_STARTUP_HOOKS"], env["MUTATO_AGENT_ARGS"]
        argv = ["dotnet", "exec", str(dll), "--fail-fast"]
    else:
        env["MUTATO_AGENT_ARGS"] += "\n--cold-run"
        argv = ["dotnet", "exec", str(dll)]
    p = subprocess.Popen(argv, cwd=str(dll.parent), env=env, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                         stderr=log, start_new_session=True)
    hwm = {}

    def watch():
        while p.returncode is None:
            m = proc_mem_mb(p.pid)
            if m:
                hwm.update(m)
            time.sleep(0.05)

    threading.Thread(target=watch, daemon=True).start()
    try:
        cpu = None
        deadline = time.monotonic() + timeout_ms / 1000 + 60
        while time.monotonic() < deadline:
            pid, status, ru = os.wait4(p.pid, os.WNOHANG)
            if pid:
                p.returncode = os.waitstatus_to_exitcode(status)
                cpu = ru.ru_utime + ru.ru_stime
                break
            time.sleep(0.002)
        else:
            os.killpg(p.pid, signal.SIGKILL)
            cpu = reap(p)
    finally:
        pass
    rec.update({"wall_s": time.monotonic() - t0, "cpu_s": cpu, "exit": p.returncode, "hwm_mb": hwm.get("VmHWM")})
    rec["verdict"] = {0: "Survived", 2: "Killed", 87: "Stalled"}.get(p.returncode, f"exit{p.returncode}")
    if host == "tunit" and p.returncode not in (0, None):
        rec["verdict"] = "Killed"
    return rec


def parked_cold_one(a, mutant, timeout_ms, rec, log, t0, img, meta):
    """The parked cold one-shot (MUTATO_SPIKE_COLD): a fresh worker spawned and told at READY, or a restore of the
    parked image told at once. Either runs mutato's own ColdOneShot and exits with its verdict. Timed to exit."""
    if a.arm == "freshcold":
        p, out, err = spawn_worker(a.suite, {"MUTATO_SPIKE_COLD": "1"}, stderr_log=log)
        t, line, _ = out.wait_for(lambda l: l.startswith("READY"), 300)
        rec["ready_s"] = (t - t0) if t else None
    else:
        p = start_restore(img, meta, f"restore-{mutant}.log")
        Lines(p.stdout)
        err = Lines(p.stderr, echo=log)
    p.stdin.write(f"COLD {mutant} {timeout_ms}\n".encode())
    p.stdin.flush()
    hwm = {}
    stop = threading.Event()

    def watch():
        pid = p.pid if a.arm == "freshcold" else find_dotnet(p.pid, 5)
        while pid and not stop.is_set():
            m = proc_mem_mb(pid)
            if not m:
                break
            hwm.update(m)
            time.sleep(0.05)

    threading.Thread(target=watch, daemon=True).start()
    deadline = time.monotonic() + timeout_ms / 1000 + 60
    cpu = None
    while time.monotonic() < deadline:
        pid, status, ru = os.wait4(p.pid, os.WNOHANG)
        if pid:
            p.returncode = os.waitstatus_to_exitcode(status)
            cpu = ru.ru_utime + ru.ru_stime
            break
        time.sleep(0.002)
    else:
        for d in descendants(p.pid):
            try:
                os.kill(d, signal.SIGKILL)
            except (ProcessLookupError, PermissionError):
                pass
        cpu = reap(p)
    stop.set()
    rec.update({"wall_s": time.monotonic() - t0, "cpu_s": cpu, "exit": p.returncode, "hwm_mb": hwm.get("VmHWM")})
    # criu restore exits 0 whatever the restored task exited with, so the verdict comes from what ColdOneShot
    # wrote on stderr, in both arms alike.
    err.wait_for(lambda l: False, 5)
    lines = [l for _, l in err.lines if l is not None]
    run = [l.split("\t") for l in lines if l.startswith("mutato-tests-run\t")]
    if run:
        rec["tests_run"] = [int(run[-1][1]), int(run[-1][2])]
    if any(l.startswith("mutato-killed-by\t") for l in lines) or (run and int(run[-1][2]) > 0):
        rec["verdict"] = "Killed"
    elif any(l.startswith("mutato: cold run stalled") for l in lines):
        rec["verdict"] = "Stalled"
    elif run:
        rec["verdict"] = "Incomplete" if p.returncode == 4 else "Survived"
    elif a.arm == "freshcold":
        rec["verdict"] = {0: "Survived", 2: "Killed", 4: "Incomplete", 87: "Stalled"}.get(p.returncode, "NoResult")
    else:
        rec["verdict"] = "NoResult"
    return rec


def cmd_run(a):
    uids = all_uids(a.suite)
    img = meta = None
    if a.arm in ("restore", "restorecold"):
        img = image_dir(a.suite, a.prejit, a.arm == "restorecold")
        meta = json.loads((img / "meta.json").read_text())
    mutants = [int(m) for m in a.mutants] if a.mutants else [
        int(l.split()[0]) for l in Path(a.mutant_file).read_text().splitlines() if l.strip()]
    out = SCRATCH / "runs" / f"{a.label}.jsonl"
    done = set()
    if out.exists():
        for l in out.read_text().splitlines():
            r = json.loads(l)
            done.add((r["mutant"], r["n"]))
    with open(out, "a") as f:
        for n in range(a.repeat):
            for m in mutants:
                if (m, n) in done:
                    continue
                rec = one(a, m, uids, img, meta, n)
                f.write(json.dumps(rec) + "\n")
                f.flush()
                print(json.dumps(rec)[:300], flush=True)


def cmd_par(a):
    """K cold reads at once, as mutato's cold phase runs them: the same mutants through restores of ONE image (each in
    its own pid namespace) or through fresh processes. Reports the batch's wall and summed CPU."""
    from concurrent.futures import ThreadPoolExecutor
    uids = all_uids(a.suite)
    img = meta = None
    if a.arm in ("restore", "restorecold"):
        img = image_dir(a.suite, a.prejit, a.arm == "restorecold")
        meta = json.loads((img / "meta.json").read_text())
    mutants = [int(l.split()[0]) for l in Path(a.mutant_file).read_text().splitlines() if l.strip()]
    out = SCRATCH / "runs" / f"{a.label}.jsonl"
    t0 = time.monotonic()
    with ThreadPoolExecutor(a.k) as ex:
        recs = list(ex.map(lambda m: one(a, m, uids, img, meta, 0), mutants))
    wall = time.monotonic() - t0
    with open(out, "w") as f:
        for r in recs:
            f.write(json.dumps(r) + "\n")
    summary = {"suite": a.suite, "arm": a.arm, "prejit": a.prejit, "k": a.k, "n": len(recs), "batch_wall_s": wall,
               "cpu_s": sum(r.get("cpu_s") or 0 for r in recs),
               "verdicts": {v: sum(1 for r in recs if r["verdict"] == v) for v in {r["verdict"] for r in recs}}}
    (SCRATCH / "runs" / f"{a.label}.summary.json").write_text(json.dumps(summary, indent=2))
    print(json.dumps(summary))


def cmd_probe(a):
    """Start-up only: spawn -> READY, or restore -> the reply to STATS (the first thing a restored worker can say)."""
    img = meta = None
    if a.arm in ("restore", "restorecold"):
        img = image_dir(a.suite, a.prejit, a.arm == "restorecold")
        meta = json.loads((img / "meta.json").read_text())
    out = SCRATCH / "runs" / f"{a.label}.jsonl"
    with open(out, "a") as f:
        for n in range(a.repeat):
            t0 = time.monotonic()
            if a.arm == "fresh":
                p, o, e = spawn_worker(a.suite)
                t, line, i = o.wait_for(lambda l: l.startswith("READY"), 300)
                pid = p.pid
            else:
                p = start_restore(img, meta, f"probe-{n}.log")
                o = Lines(p.stdout)
                Lines(p.stderr)
                p.stdin.write(b"STATS\n")
                p.stdin.flush()
                t, line, i = o.wait_for(lambda l: l.startswith("STATS"), 60)
                pid = find_dotnet(p.pid, 1)
            mem = proc_mem_mb(pid) if pid else {}
            if pid:
                os.kill(pid, signal.SIGKILL)
            cpu = reap(p)
            rec = {"suite": a.suite, "arm": a.arm, "prejit": a.prejit, "n": n, "ready_s": (t - t0) if t else None,
                   "cpu_s": cpu, "rss_mb": mem.get("VmRSS"), "line": line}
            f.write(json.dumps(rec) + "\n")
            print(json.dumps(rec), flush=True)


def main():
    ap = argparse.ArgumentParser()
    sp = ap.add_subparsers(dest="cmd", required=True)
    c = sp.add_parser("cover")
    c.add_argument("suite")
    c = sp.add_parser("checkpoint")
    c.add_argument("suite")
    c.add_argument("--prejit", action="store_true")
    c.add_argument("--cold", action="store_true", help="park for one COLD line (MUTATO_SPIKE_COLD)")
    c.add_argument("--settle", type=float, default=2.0)
    c.add_argument("criu_args", nargs="*")
    for name in ("run", "probe", "par"):
        c = sp.add_parser(name)
        c.add_argument("suite")
        c.add_argument("--arm", choices=["fresh", "restore", "cold", "freshcold", "restorecold"], required=True)
        c.add_argument("--prejit", action="store_true")
        c.add_argument("--label", required=True)
        c.add_argument("--repeat", type=int, default=1)
        if name in ("run", "par"):
            c.add_argument("--mutants", nargs="*")
            c.add_argument("--mutant-file")
        if name == "par":
            c.add_argument("--k", type=int, default=8)
    a = ap.parse_args()
    {"cover": cmd_cover, "checkpoint": cmd_checkpoint, "run": cmd_run, "probe": cmd_probe, "par": cmd_par}[a.cmd](a)


if __name__ == "__main__":
    main()

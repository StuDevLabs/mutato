# Spike: CRIU checkpoint/restore of a warm worker for cold runs

**Status: no-go (2026-12-14).** Issue #982. Only this write-up and the harness in
`experiments/E982_CriuWarmRestore/` are kept. The prototype (a park mode in the agent behind three `MUTATO_SPIKE_*`
diagnostic knobs) was removed before merge; it is in commit `d041d5e4` on PR #987, and the harness needs it.

**The question.** Can a cold one-shot (a fresh process whose statics are initialised under the mutant) start from a
CRIU checkpoint of a worker that has already loaded its driver, discovered its tests and JIT-compiled its framework,
instead of from `dotnet exec`? A restore would keep fresh statics but skip the start-up and the JIT.

## Answer

| question | answer |
|---|---|
| 1. Does `dotnet` survive a CRIU round trip? | **Yes.** A trivial app, and mutato's real worker on xUnit v3, NUnit and TUnit suites, dump and restore with W^X on, memfd double mapping, 5–23 threads, timers and the thread pool intact. Two things had to change: the diagnostics IPC socket (`DOTNET_EnableDiagnostics=0`) and the stdio pipes (`--inherit-fd`). |
| 2. Is there a checkpoint point before any suite static runs? | **Yes, for all three**: right after READY (driver loaded, tests discovered). TUnit (Kevlar) and NUnit (DynamicExpresso) reach no mutant before it. xUnit (Polly) reaches 3, through discovery-time data. Recording during start-up names them, and they must stay on fresh processes. |
| 3. Cost | Start-up drops **3–4×** (Polly 151 → 42 ms, Kevlar 295 → 59 ms CPU). But a cold read is start-up plus a whole-suite run, and the run dominates. Per-mutant medians: DynamicExpresso kills **halve** (0.16 → 0.08 s CPU), Polly kills fall a quarter (1.17 → 0.88 s), Kevlar gains **nothing** (6.8 vs 5.8 s CPU against a fresh spawn of the same parked worker: restore costs *more*). Summed over each suite's cold-routed mutants, against a fresh spawn of the same parked worker (the fair baseline): Polly −15%, DynamicExpresso +3%, Kevlar +20%. Against mutato's cold one-shot: −16%, +1% and −16%, but Kevlar's saving there comes from the parked worker's sequential run, not the restore (§ 3, side finding). |
| 4. Verdicts | **164 of 165** pre-JIT restores agree with a fresh process (plus 72/72 plain, 28/28 root-free, 77/77 run 8 at a time). The miss (Kevlar 222) hung once and was killed on both reruns. Against mutato's own run, the only other differences are 2 Kevlar cold kills that were SIGABRT crashes under load, which every fresh arm here read Survived too. |
| 5. Deployability | A **root-free mode works**: a copy of `criu` with `cap_checkpoint_restore,cap_sys_ptrace,cap_sys_resource` file caps restores serially (28/28 Polly). Parallel restores of one image need pid namespaces, which need `CAP_SYS_ADMIN` here, since Ubuntu's AppArmor blocks unprivileged user namespaces. No macOS or Windows path. In containers it needs `--privileged`-class capabilities. |

**Go bar** (restore-to-result at most half a fresh worker's CPU *and* wall on two suites, verdicts agree, an acceptable
privilege story). **Not met.** Only DynamicExpresso's kills halve. Over whole cold phases, against a fresh spawn of the same
worker, restores save 15% on Polly, nothing on DynamicExpresso (+3%) and cost 20% more on Kevlar, and
the deployable mode is either root-equivalent (`CAP_SYS_ADMIN`) or serial, with a `CAP_SYS_PTRACE` binary on the
user's box. The earlier spikes already found the cause: a fresh worker's cost is fresh *code*, and most of it is
JIT'd and run **during the suite**, after any checkpoint that still has fresh statics. The suite's and target's code
can be pre-compiled before the checkpoint (`RuntimeHelpers.PrepareMethod`), but what a cold read then pays is running
the tests, which no image skips. Mutato's ReadyToRun precompile is now the default too, so most of the code an image
could carry ready-compiled is precompiled already.

## How it was measured

**Prototype.** The agent gets a park mode (`src/Mutato.Agent/CriuSpike.cs`, three diagnostic knobs):

- `MUTATO_SPIKE_PARK=<file>`: before READY, write the mutants start-up already reached (the hosts record discovery
  under `*`). A restored copy ran their code unmutated, so they stay on fresh processes.
- `MUTATO_SPIKE_PREJIT=1`: before READY, `RuntimeHelpers.PrepareMethod` every non-generic method of every loaded
  non-framework assembly (Polly 18,049 methods in 13 assemblies, ~0.3–1 s), with recording on. No type initializer
  ran: the parked list didn't change.
- `MUTATO_SPIKE_COLD=1`: after READY, block for one `COLD <mutant> <deadline-ms>` line, then set `ActiveId`, arm the
  woven deadline, clear `HostActive` and run mutato's own `ColdOneShot` over the warm host's `RunAllAsync`. It exits
  on the first failure, as a cold one-shot does, with its verdict lines on the real stderr.

**Harness** (`experiments/E982_CriuWarmRestore/criu_harness.py`): spawn the worker as `WorkerPool` does (`dotnet exec tests.dll`
with the agent as a startup hook, the same environment scrub, plus `DOTNET_EnableDiagnostics=0`), wait for READY,
`criu dump` it, and per mutant:

| arm | what runs |
|---|---|
| `cold` | mutato's cold one-shot as `ColdSweep` starts it: `--cold-run` through the agent (xUnit, NUnit), or bare `dotnet exec tests.dll --fail-fast` (TUnit), mutant active from process start |
| `freshcold` | the parked worker spawned fresh and sent `COLD` at READY: the restore arm's code path without CRIU |
| `restorecold` (pre-JIT / plain) | `sudo unshare --pid --fork --mount-proc criu restore` of the parked image, sent `COLD` on new pipes |

Each arm is timed from spawn/restore to process exit: wall, the CPU of the whole reaped tree (`sudo` → `unshare` →
`criu` → `dotnet`, so criu's own restore work counts) and peak RSS. Runs were serial, one arm at a time, under
`~/.cache/perf-timing.lock`. The mutants are every cold-routed mutant of a plain mutato run of the same build
(`MUTATO_TRACE`'s `mutato.cold.mutant` spans), plus 24 random warm-routed mutants on Polly, which has only 4 cold
ones. Tool: `mutato-8156143c8-dirty-*` (main at 8156143c plus this prototype), Release Kevlar (TUnit 1.x, net10),
Polly.Core (xUnit v3 4.0.2, net10), DynamicExpresso (NUnit 4.3.2, net9, chosen over DotLiquid, whose baseline went
red after the box's ICU 78 upgrade). Every suite's test output was precompiled to ReadyToRun, which is mutato's default.

## 1. Does it survive? What broke

Trivial app first (net10, JSON, a `Timer`, a background thread, `Task.WhenAll` after restore): dump 69 ms, image
14 MB, restore 53 ms, everything resumed. Then the real worker:

| fight the issue expected | what happened |
|---|---|
| W^X double mapping | **No fight.** The JIT's `memfd:doublemapper` maps (38 rw-s, 20 r-xs) dump as shared memory and restore. W^X stayed on. |
| memfds | Same: `memfd:doublemapper` and `memfd:dotnet_ipc_created` are handled by CRIU 4.2. |
| `/dev/shm` / `~/.dotnet/shm` mutexes | None existed: a test worker creates no named mutexes. |
| The diagnostics IPC socket | **Broke parallel restores.** `dotnet-diagnostic-<pid>-…-socket` is bound in `$TMPDIR`; the second concurrent restore fails with "Address already in use". `DOTNET_EnableDiagnostics=0` on the parked worker removes it. |
| stdio pipes | `--inherit-fd fd[N]:pipe:[inode]` for fds 0–2, with the inodes read from `/proc/<pid>/fd` before the dump. Works through `sudo`. A worker writing to a regular file can't be restored once the file grows (CRIU checks the size). |
| Timers, tiered compilation, the finalizer, GC threads | Restored with every thread (that is the point over `fork()`). The ~10 threads parked in a syscall are restored "with interrupted system call" and resume. No hang, no crash in ~400 restores. |
| pids | A restore needs its old pid free. Parallel restores of one image need a pid namespace each: `unshare --pid --fork --mount-proc criu restore` (without `--mount-proc` CRIU can't open `/proc/self`). Inside, every copy has the same pid. |
| Exit code | **`criu restore` exits 0 whatever the restored task returned.** The verdict has to travel another way; the prototype reads `ColdOneShot`'s stderr lines. |
| Console capture | TUnit swaps `Console.Error` during discovery, so `ColdOneShot` (which writes to `Console.Error`) has to be handed the real stderr first. |
| Session | The worker must be its own session leader (`setsid`) or CRIU wants `--shell-job`. |
| Unprivileged pipes | Under `--unprivileged`, restoring a pipe's size failed with EPERM because user `stu` was over `fs.pipe-user-pages-soft`. `cap_sys_resource` fixed it. |

What a production version would also have to solve, not tried here: a cold one-shot runs in a **fresh copy of the
tests' folder** (`OutputFolderCopy.Fresh`), but a restored process has its cwd, mapped DLLs and open files pinned to
the image's paths. Every restore would share one folder unless a private mount namespace bind-mounts a copy over it
(`CAP_SYS_ADMIN` again). And state in the image is identical in every copy: `Random.Shared` if it was seeded before
the checkpoint, the string-hash seed, and the pid that tests use for temp names.

## 2. Where to checkpoint

After READY: the agent has built the warm host (driver loaded, tests discovered), recording was on during start-up,
and `ActiveId` is 0. What start-up reached is exactly what a restore can't judge:

| suite | framework | mutants reached before READY | which |
|---|---|---|---|
| Kevlar | TUnit (source-generated discovery) | 0 | |
| DynamicExpresso | NUnit (native host) | 0 | |
| Polly.Core | xUnit v3 | 3 | `ObjectPool.cs:26–27` (416, 417, 419), reached by discovery-time data |

Pre-JIT didn't add any. The three are kills either way (mutato scored them Killed; the two in the sample, 416 and
418, agreed restored), but a restored copy has already run their code unmutated, so the rule has to be "fresh process
for anything the parked list names". There is no later checkpoint that keeps statics fresh. Running even one test
initialises suite and target statics.

## 3. Cost

### Images

| suite | spawn → READY (CPU) | dump | image | with pre-JIT: READY CPU, image |
|---|---|---|---|---|
| Polly | 0.19 s (0.17 s) | 78 ms | 28 MB | 0.35 s, 42 MB |
| DynamicExpresso | 0.09 s (0.07 s) | 801 ms | 15 MB | 0.20 s, 31 MB |
| Kevlar | 0.33 s (0.30 s) | 111 ms | 32 MB | 0.57 s, 56 MB |

(DynamicExpresso's 0.8 s dump was the box, not the image: unlocked dumps of it took 2.0–2.7 s and locked ones 0.8 s;
CRIU's own stats put the freeze at ~74 ms.) An image is per build and per test folder: one per run is cheap.

### Start-up alone (spawn → READY against restore → first reply), median of 10

| suite | fresh wall / CPU / RSS | restore | restore, pre-JIT image |
|---|---|---|---|
| Polly | 151 / 151 ms / 76 MB | 42 / 34 ms / 46 MB | 51 / 44 ms / 51 MB |
| DynamicExpresso | 119 / 111 ms / 59 MB | 42 / 36 ms / 36 MB | 56 / 50 ms / 44 MB |
| Kevlar | 220 / 295 ms / 81 MB | 67 / 59 ms / 48 MB | 85 / 78 ms / 62 MB |

This is the whole of what a checkpoint can save outright: 0.07–0.24 CPU-s per cold read.

### Cold reads, start to verdict

Per mutant, from spawn or restore to the process's exit. Median wall / median CPU, then totals over the same mutants.
`freshcold` is the fair baseline for CRIU itself (same code path, no checkpoint); `cold` is what mutato does today.

| suite (mutants) | arm | median wall | median CPU | total wall | total CPU | median peak RSS |
|---|---|---|---|---|---|---|
| **Polly** (28: 24 K, 4 S) | mutato's cold one-shot | 0.36 s | 1.21 s | 55.7 s | 35.0 s | 113 MB |
| | parked, spawned fresh | 0.39 s | 1.24 s | 56.5 s | 34.3 s | 116 MB |
| | parked, restored, pre-JIT | **0.28 s** | **0.99 s** | 53.2 s | **29.3 s** | 114 MB |
| | parked, restored, plain (24) | 0.28 s | 1.18 s | 52.5 s | 29.7 s | 106 MB |
| **DynamicExpresso** (49: 41 K, 8 S) | mutato's cold one-shot | 0.18 s | 0.16 s | 49.8 s | 52.8 s | 66 MB |
| | parked, spawned fresh | 0.18 s | 0.16 s | 48.6 s | 52.0 s | 61 MB |
| | parked, restored, pre-JIT | **0.10 s** | **0.08 s** | 48.8 s | 53.4 s | 47 MB |
| | parked, restored, plain (24) | 0.09 s | 0.07 s | 7.1 s | 7.2 s | – |
| **Kevlar** (88: 74 K, 14 S) | mutato's cold one-shot (bare exec) | 15.8 s | 8.19 s | 2,328 s | 692 s | 1,440 MB |
| | parked, spawned fresh | 19.8 s | 5.76 s | 1,648 s | 486 s | 1,032 MB |
| | parked, restored, pre-JIT | 20.6 s | **6.81 s** | 1,855 s | **582 s** | 1,034 MB |
| | parked, restored, plain (24) | 20.4 s | 6.79 s | 474 s | 151 s | 1,029 MB |

Split by verdict, median wall / CPU:

| suite | kills: fresh → restored pre-JIT | survivors: fresh → restored pre-JIT |
|---|---|---|
| Polly | 0.38 / 1.18 s → 0.25 / 0.88 s (−34% / −25%) | 4.41 / 1.87 s → 4.28 / 2.00 s |
| DynamicExpresso | 0.18 / 0.16 s → 0.09 / 0.08 s (**−50% / −50%**) | 4.14 / 4.53 s → 4.41 / 5.04 s (+11% CPU) |
| Kevlar | 19.8 / 5.76 s → 20.6 / 6.77 s (+4% / +18%) | 19.7 / 5.81 s → 20.8 / 7.29 s |

Reading it:

- A restore saves the start-up and nothing else. Where a cold read is mostly start-up (DynamicExpresso's kills die on
  an early test in under 0.2 s), it halves. Where it is mostly the suite (survivors everywhere, and every Kevlar read:
  TUnit's kills land late in a ~20 s sequential run), the saving vanishes.
- On the long reads a restored worker is **slower**, by 10–20% CPU. The cause wasn't pinned down. The likely one is
  that a restored process's memory is private anonymous pages copied from the image, where a fresh one maps the R2R
  images and the runtime shared from the page cache, and tiering's call counting restarts from the image's state.
  Either way, it eats a long read's start-up saving.
- Pre-JIT is worth it only on Polly (CPU 1.18 → 0.99 s median against the plain image). Elsewhere the code the suite
  runs is R2R already, or is generic over suite types, which `PrepareMethod` can't reach.
- Eight restores at once of one image (each in its own pid namespace) behave like eight fresh cold one-shots:
  Polly batch wall 30.1 s both ways (one 30 s stall bounds it), CPU 39.5 s against 42.9 s. DynamicExpresso does worse restored: batch wall 8.1 s against 6.9 s, CPU 55.0 s
  against 48.3 s. Verdicts agreed on all 77.

### Against a whole run

Cold reads are 6% of Polly's run CPU (102 CPU-s, 4 cold-routed mutants), 14% of DynamicExpresso's (387 CPU-s, 49)
and 64% of Kevlar's (1,075 CPU-s, 88; measured serially, so an upper bound). The start-up a restore saves is
0.07–0.24 CPU-s per read: ~0.3 s on Polly, ~4 s on DynamicExpresso and ~20 s on Kevlar, **under 2% of any run**.
Pre-JIT adds what it saves on kills back on survivors. Kevlar's cold CPU is the suite running and is untouched.

A side finding, not a CRIU one: on Kevlar the parked worker's sequential TUnit run (`freshcold`) used **35% less CPU**
than mutato's bare-exec parallel cold one-shot (5.8 vs 8.8 s median) for 25% more wall. That may be worth its own
look (a TUnit `--cold-run` through the agent), separately from this spike.

## 4. Verdict agreement

| suite | restored (pre-JIT) vs fresh parked | restored vs mutato's run | fresh processes vs mutato's run |
|---|---|---|---|
| Polly (28) | 28/28 | 28/28 | 28/28 (cold one-shot and parked) |
| DynamicExpresso (49) | 49/49 | 49/49 | 49/49 |
| Kevlar (88) | 87/88 | 85/88 | parked 86/88, cold one-shot 84/88 |

Plain-image restores agreed 72/72 with the fresh parked worker. The root-free restores agreed 28/28 with mutato on
Polly, and the 8-at-a-time restores agreed with the 8-at-a-time cold one-shots on all 77 mutants.

The disagreements are Kevlar's known instability, not the restore:

- **10, 19**: mutato's run killed them with a cold run that **crashed** (exit 134, SIGABRT) under a loaded box. Every
  arm here, fresh or restored, read them Survived, with all 1,400 tests passing.
- **606, 1163**: mutato's cold arm here ran the bare TUnit exec to the harness's 150 s backstop (the process never
  exited, the Kevlar hang the run history knows). The parked worker, fresh or restored, finished 1,400/1,400 green, as
  mutato's own run scored them.
- **222**: one restored read hung silently until the backstop. Re-run twice restored, it was killed both times on the
  same test as the fresh worker (1,387 passed, 1 failed). That is 1 hang in ~330 restores, against 2 hung bare
  execs in mutato's own cold arm on the same suite.

A restored worker re-runs static initializers under the mutant exactly as a fresh process does: 66 of Kevlar's 67
`.cctor` kills (the 67th is 222 above) and all 26 of DynamicExpresso's were killed again after a restore.

The first harness drove a restored worker over the warm protocol (`RUN` with every test uid) and killed it at `RES`.
On Polly that path bails by cancelling and waiting for in-flight tests, so 4 of 28 runs waited out a 60 s overstay
and 6 never answered, in fresh and restored workers alike. That is the warm loop, not CRIU. The parked-cold mode
replaced it, and its runs exit on the first failure as `ColdOneShot` does.

## 5. Privileges and deployability

| mode | what it needs | parallel restores | verdict |
|---|---|---|---|
| root (`sudo criu`, as measured) | root | yes, a pid namespace each | not for a developer tool |
| file caps on a `criu` copy, `--unprivileged` | `setcap cap_checkpoint_restore,cap_sys_ptrace,cap_sys_resource+eip` once (sudo), kernel ≥ 5.9 | **no**: same pid namespace, so one image restores once at a time, and only while its old pid is free | works (28/28 Polly restores serially, verdicts agree), but `CAP_SYS_PTRACE` on a binary lets anyone who can run it ptrace any process, a root-equivalent escalation unless the binary is group-restricted |
| user namespaces (rootless) | `unshare --user` | would be yes | **blocked** on Ubuntu 24.04+: `kernel.apparmor_restrict_unprivileged_userns=1` (`write /proc/self/uid_map: Operation not permitted`) |
| containers / CI | `--privileged`, or `CAP_SYS_ADMIN`+`CAP_CHECKPOINT_RESTORE`+`CAP_SYS_PTRACE` and an unconfined seccomp/AppArmor profile | yes | GitHub-hosted Linux runners have passwordless sudo, so CI could; most dev containers can't |
| macOS, Windows | none (no CRIU) | | |

The kernel side was fine: Ubuntu's 7.0 kernel has everything `criu check --all` asks for. As an opt-in Linux
accelerator it would need root or a capability set users shouldn't be asked to grant, for a gain under 2% of a run.

## What would change the answer

- **Survivor-heavy, slow-starting suites.** The saving is fixed per read (start-up), so it matters only where start-up
  is a large share of a cold read: DynamicExpresso's 0.17 s kills halve. A suite whose discovery costs seconds (a big
  reflection-based xUnit suite, a heavy `[AssemblyInitialize]`) and whose cold mutants die on an early test would
  gain more. None of the three suites, nor Kevlar, the biggest cold spender, is that shape.
- **A checkpoint after the suite's own start-up but before the target's statics.** If the target were loaded but not
  initialised and the suite's fixtures were built, a restore could skip more. Mutato can't tell those statics apart
  from target ones in general, and the park list showed discovery already reaches target code on xUnit.
- **Lazy pages / shared images** (`criu lazy-pages`, userfaultfd) would cut restore RSS and time further. Neither is
  the cost here.

## Reproduce

```bash
sudo apt-get install -y criu                                # Ubuntu criu 4.2 (left installed)
scripts/realworld/install-mutato.sh   # from a checkout of d041d5e4: the tool with the park mode
job run criu-spike-base-<suite> --mem 8G -E MSBUILDDISABLENODEREUSE=1 -E LANG -- experiments/E982_CriuWarmRestore/baseline-run.sh <suite>
B=~/.cache/criu-warm-worker-restore-spike/runs/baseline     # where baseline-run.sh writes, and measure.sh reads
python3 experiments/E982_CriuWarmRestore/cold_mutants.py $B/<suite>.trace.jsonl $B/<suite>.cold.tsv
cp experiments/E982_CriuWarmRestore/polly.extra.tsv $B/       # Polly's 24 warm-routed extras, picked by hand
python3 experiments/E982_CriuWarmRestore/criu_harness.py cover <suite>     # every test uid
job run criu-spike-measure --mem 8G -E LANG -- experiments/E982_CriuWarmRestore/measure.sh polly dynamicexpresso kevlar
experiments/E982_CriuWarmRestore/par.sh polly dynamicexpresso              # 8 restores of one image at once
python3 experiments/E982_CriuWarmRestore/summarize.py
SPIKE_UNPRIV=1 python3 experiments/E982_CriuWarmRestore/criu_harness.py ...   # file-caps criu copy, no root
```

Data: `~/.cache/criu-warm-worker-restore-spike/runs/` (`run-*.jsonl` per arm, `dump-*.json` per image, `probe-*`,
`par-*`, `baseline/`).

**System changes.** `apt-get install -y criu` (2026-12-14 14:01 UTC per `/var/log/apt/history.log`: criu 4.2-1ubuntu2,
libcompel1, python3-pycriu, libnet9, libprotobuf-c1, python3-protobuf), left installed. File capabilities were set
only on a copy of `criu` in the spike's scratch directory, removed afterwards. No sysctl changed, no kernel change, no
reboot. Images were written under `~/.cache/criu-warm-worker-restore-spike/images/`, never `/tmp`.

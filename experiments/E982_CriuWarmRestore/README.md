# E982: CRIU checkpoint/restore of a warm worker for cold runs

Issue #982. The write-up, including how to reproduce, is `docs/SPIKE-CRIU-WARM-RESTORE.md`. The harness needs the
agent's park mode (`MUTATO_SPIKE_PARK`, `MUTATO_SPIKE_PREJIT`, `MUTATO_SPIKE_COLD`), which was removed before merge;
install the tool from commit `d041d5e4` (PR #987).

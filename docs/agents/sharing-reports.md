# Sharing mutation reports

Mutato writes a self-contained `.mutato/reports/mutation-report.html` per run. On the devbox
that file is only reachable over SSH, which is useless for review from another machine.
`scripts/publish-report.sh` copies it into a directory that Tailscale serves, and prints a
URL that works from any device on the tailnet.

## Running mutato

From the repo root, against the bundled sample:

```bash
dotnet run --project src/Mutato.Cli -c Release -- \
  --project sample/SampleLib/SampleLib.csproj \
  --tests-project sample/SampleLib.Tests/SampleLib.Tests.csproj \
  --plain
```

Any repo works — point `--project`/`--tests-project` at its target/test pair, or run from its
root with no arguments and let discovery find them.

No environment setup is needed: the engine resolves csc from `DOTNET_HOST_PATH` or the `dotnet`
on `PATH`, the same chain the Csc task uses, and then asks that host where its SDKs live rather
than assuming `sdk/` sits beside it — so any shell that can `dotnet build` the repo can run
mutato over it, including version-manager shims (asdf, mise) and side-by-side installs.

## Publishing the report

```bash
scripts/publish-report.sh                    # publishes the last run's report
scripts/publish-report.sh --label polly      # name it explicitly
scripts/publish-report.sh path/to/other.html
```

It stamps the file as `<date>-<time>-<label>.html` under `~/mutato-reports`, rebuilds the index
page across everything published so far, and prints the URL. The label is normalised to
`[a-z0-9-]` so it is safe in a path and a URL (`--label 'Polly #3'` → `polly-3`), and a name
already taken gets a `-2`, `-3` suffix rather than overwriting. Reports accumulate, so two runs
can be compared side by side — prune the directory by hand when it gets noisy, then
`scripts/publish-report.sh --reindex` so the index stops linking what you deleted.

Publish whenever a run produces something worth a human's eyes, and paste the URL in the reply
rather than describing the numbers alone.

## One-time setup of the serve endpoint

Already done on `stu-devbox`; this is what to repeat on a new machine.

```bash
sudo tailscale set --operator=$USER          # so most tailscale commands need no sudo
sudo tailscale serve --bg "$HOME/mutato-reports"
```

Serving a *filesystem path* still needs root even for an operator, so that second command keeps
its `sudo`. The config lives in tailscaled's state and survives reboots — it does not need to be
re-run per session. Verify with `tailscale serve status`.

The result is `https://<machine>.<tailnet>.ts.net/`, reachable **only from the tailnet** — this is
`tailscale serve`, not `tailscale funnel`, so nothing is exposed to the public internet. Mutation
reports quote source code verbatim; keep it that way.

Override the directory with `MUTATO_REPORTS_DIR` if you serve from somewhere else — but then
re-point `tailscale serve` too, or the script will warn that the directory it wrote to is not
the one being served.

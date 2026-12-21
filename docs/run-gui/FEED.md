# The GUI feed, schema 1

The contract between `mutato` (writer) and `mutato-gui` (reader). It is one JSON object per line, UTF-8,
`\n`-terminated. It arrives on the GUI's stdin, or is read from a file by `mutato-gui --replay <file>`. The
file `--gui-feed <file>` names gets the same lines, except progress-only events (`build`, `coverage`, `eta`):
each output skips those a later one of the same name supersedes when it has fallen behind, so the window and
the file can each miss different ones.

Every object has:
- `ev`: the event name;
- `ms`: milliseconds since `hello`, a non-negative number, which may be fractional.

Field names are `snake_case`. A reader ignores an `ev` it doesn't know and any field it doesn't know. A
writer adds fields freely, and bumps `schema` only for a change that would mislead an older reader.

Statuses are always one of `pending`, `killed`, `survived`, `no_coverage`, `timeout`, `compile_error`.

## Events

### `hello`, first line, exactly once

```json
{"ev":"hello","ms":0,"schema":1,"version":"0.9.0","title":"Polly.Core ← Polly.Core.Tests","lanes":8,"cold_slots":2}
```

`lanes` is the warm worker count the run was planned with. A lane index in `warm` and `respawn` is
`0 ≤ lane < lanes`. A reader grows its lane table if it sees a larger index.

### `phase`

```json
{"ev":"phase","ms":10.5,"name":"build","state":"start"}
{"ev":"phase","ms":12403,"name":"build","state":"done","detail":"7 projects · 12.4s"}
```

`state` is `start`, `done` or `failed`. `detail` is optional display text.

`name` is free-form. A reader shows one chip per distinct name, in first-seen order. The writer uses
`build`, `host`, `mutants`, `coverage`, `recheck`, `sweep` and `report`. A `done` without a `start`
is allowed: `host` and `mutants` are only ever `done`.

A name can repeat a state: `coverage` sends a second `done` when `recheck` reruns the suite. `report`
starts as the `verdicts` line goes out. At `end`, the writer closes any phase still open, so a reader
never needs to.

### `build`, live build progress

```json
{"ev":"build","ms":4200,"done":3,"total":7,"project":"Polly.Core"}
```

`total` is 0 until known.

### `catalog`, exactly once, before any mutant event

```json
{"ev":"catalog","ms":12500,
 "root":"/abs/common/dir",
 "files":[{"path":"src/Polly.Core/Retry/RetryHelper.cs","lang":"csharp","text":"…whole file…"}],
 "mutants":[{"id":2101,"file":0,"span":[42,13,42,15],"op":"Relational","symbol":">=  ->  >",
             "replacement":">","route":"warm","data":false,"location":"Retry/RetryHelper.cs:42:13"}]}
```

- `root` is the longest common directory of the files. Each `path` is relative to it, with `/`
  separators. When the files share no directory (two Windows drives), `root` is `""` and each `path` is
  absolute.
- `lang` is `csharp` or `fsharp`.
- `text` is the file as the spans index it, with CRLF normalised to LF.
- In a mutant, `file` is an index into `files`, or `-1` when the mutant has no source mapping. A reader
  groups those as "unmapped".
- `location` is always present: `file:line:col` for a mapped mutant, the IL-ish location otherwise.
- `idiom` is optional: the name of the idiom a mutant came from, when the operator records one.
- `span` is `[start_line, start_col, end_line, end_col]`. It is 1-based, and the end column is
  exclusive, as in `SourceInfo`.
- `replacement` is the text that replaces the span. `""` means the statement is removed, and a missing
  field means the replacement isn't known.
- `route` is `warm`, or `cold` when the mutant runs once per process.
- `data` is true for a data-table mutant, which isn't scored.

### `suite`, in a run with several suites

```json
{"ev":"suite","ms":13000,"name":"Polly.Core.Tests","index":0,"count":2,"stage":"coverage"}
```

`stage` is `coverage` or `sweep`.

### `coverage`, coverage-pass progress

```json
{"ev":"coverage","ms":20000,"done":512,"total":1204}
```

`total` is 0 when the host can't know it. The writer throttles this event to about 10 a second.

### `covered`, after a suite's coverage pass

```json
{"ev":"covered","ms":51000,"uncovered":[2140,2141],"covering":{"2101":12,"2102":3}}
```

- `uncovered` are mutants no test reached. A reader shows them as `no_coverage` until a later event
  says otherwise.
- `covering` maps a mutant id (as a string) to its number of covering tests. It's optional.

### `baseline`

```json
{"ev":"baseline","ms":51000,"green":true,"passed":1204,"failed":0,"cases":1204}
```

### `sweep`, a suite's sweep starts

```json
{"ev":"sweep","ms":52000,"warm":538,"no_coverage":44,"cold":23,"cold_hard_kill_ms":90000}
```

### `warm`

```json
{"ev":"warm","ms":52010,"lane":3,"id":2101,"state":"start"}
{"ev":"warm","ms":52400,"lane":3,"id":2101,"state":"done","status":"killed","coop":false,"hard":false}
{"ev":"warm","ms":52400,"lane":3,"id":2101,"state":"requeue"}
```

- `requeue` withdraws an earlier `done`. The mutant goes back to `pending`.
- `coop` is set when the verdict was a coop-timeout, and `hard` when the worker was hard-killed. Either
  one makes `status` `timeout`.

### `respawn`

```json
{"ev":"respawn","ms":53000,"lane":3}
```

### `cold`

```json
{"ev":"cold","ms":60000,"id":2190,"state":"queue"}
{"ev":"cold","ms":60000,"id":2190,"state":"start"}
{"ev":"cold","ms":61000,"id":2190,"state":"suite"}
{"ev":"cold","ms":64000,"id":2190,"state":"done","status":"survived"}
```

- `queue` means a warm-first mutant joined the cold phase.
- `suite` means its full-suite run started.

### `eta`

```json
{"ev":"eta","ms":60000,"left_ms":41000}
```

The writer sends it about once a second while sweeping.

### `note`

```json
{"ev":"note","ms":60500,"text":"  lane 3 recycled after 2 timeouts","warn":false}
```

The terminal's setup lines arrive as notes, verbatim. `warn` is set for a line the terminal marks with
`!`, an urgent line, or a refusal.

### `verdicts`, the final word, once the run's ledger is settled (before `summary`)

```json
{"ev":"verdicts","ms":90000,"mutants":[{"id":2101,"status":"killed","killed_by":"a5778574bce5b1113082bae724ac0811",
  "reason":"warm lane: RetryTests.Retry_Count — Assert.Equal() Failure…","elapsed_ms":157}]}
```

These are authoritative and override anything streamed earlier. Rechecks, later suites and the
first-touch read can all change a verdict after its `warm done`.

- `killed_by` is optional. It is the host's id for the failing test, which is its name under MTP but an
  opaque hash under vstest, so a reader shouldn't show it as a name.
- `reason` is optional: one line saying how the verdict was reached, naming the failing test and the
  start of its failure message when there is one.
- `elapsed_ms` is optional: how long the mutant's run took.
- A kill inferred from a budget (a coop-timeout or a hard kill) is sent as `timeout`, as in `warm`.
- `detail` (the failure message's first lines) is reserved; the writer doesn't send it yet, and a
  reader falls back to `reason`.

### `summary`

```json
{"ev":"summary","ms":90100,"score":81.4,"killed":442,"survived":96,"timeout":22,"no_coverage":44,"compile_error":0,
 "pending":0,"unverified":0,"unconfirmed":0,"aborted":false,"total_s":90.1,"html":".mutato/reports/mutation-report.html"}
```

- `score` is a percentage, or `null` when nothing was scored.
- `killed` counts timeouts in, as the score does. `timeout` is that part of it.
- `unverified` counts mutants whose verdict the run couldn't verify, which the score leaves out.
  `unconfirmed` counts kills read beside other lanes and not read again alone, which it leaves out too.
  `aborted` is true when the run was cut short.
- `total_s` is the run's wall time, and `html` the report's path, if one was written.

### `end`, last line

```json
{"ev":"end","ms":90200,"exit_code":0}
```

EOF without `end` means the run died. A reader keeps what it has and says so.

## Back-channel (GUI stdout → mutato)

Each line is one command. The only one in schema 1:

- `abort` asks the run to abort, as Ctrl-C does. The run then finishes its in-flight mutants; a second
  `abort` kills it.

The writer never blocks on the GUI. If the pipe breaks, mutato writes one note and goes on without the
window.

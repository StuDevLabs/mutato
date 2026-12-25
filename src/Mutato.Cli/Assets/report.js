// mutato mutation report app. Vanilla JS over the generator's prehighlighted
// payload (window.REPORT): file browsing, summary, survivor navigation, and
// apply-this-mutation-to-the-code toggling. The payload ships per-line HTML
// (Roslyn-classified at generation time) plus per-mutant mutated-line HTML, so
// no highlighter runs in the browser and the whole app stays a few KB.
"use strict";
(() => {
  const R = window.REPORT;
  const esc = s => String(s).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
  const KILLED = s => s === "Killed" || s === "Timeout";
  const cls = m => m.ignored != null ? "Ignored" : m.data ? "Data" : m.unconfirmed ? "Unconfirmed"
    : m.firstTouch && m.status === "Survived" ? "Unverified" : m.status;
  const label = m => m.ignored != null ? "ignored" : m.data ? "data" : m.status === "NoCoverage" ? "no cover"
    : m.unconfirmed ? "unconfirmed"
    : m.firstTouch && m.status === "Survived" ? "unverified" : m.status.toLowerCase();
  // Icons are CSS masks keyed off a status class (see .ic in report.css) — text
  // glyphs like "⚠" get emoji-substituted by the platform font at random sizes.
  const icon = (k = "") => `<i class="ic${k ? " " + k : ""}"></i>`;
  // First-touch mutants left in a warm lane: the verdict stands, but it depends on lane order.
  const FT_TITLE = "Only runs on first touch, but was left in a warm lane past the reroute budget: this verdict "
    + "depends on what ran before it in the same worker, so it may not reproduce. Scope the run (--filter/--files) "
    + "to decide it in a fresh process.";
  // Tests are named once, in R.testNames; a mutant's killedBy and coveredBy index into it.
  const testName = i => R.testNames?.[i] ?? String(i);
  const testsLine = m => {
    if (m.killedBy != null) {
      const t = testName(m.killedBy);
      return `<span class="cov" title="${esc(t)}">killed by ${esc(t)}</span>`;
    }
    if (!m.coveredBy) return "";
    // coveredBy holds the first 20; m.tests counts them all.
    const names = m.coveredBy.map(testName), total = Math.max(m.tests || 0, names.length);
    const title = names.join("\n") + (total > names.length ? `\n… ${total - names.length} more` : "");
    // Only the names give way to a narrow row: the count of the rest stays in view.
    return `<span class="cov split" title="${esc(title)}"><span class="tnames">covered by ${names.slice(0, 3).map(esc).join(", ")}</span>${total > 3 ? `<span class="tmore">+${total - 3} more</span>` : ""}</span>`;
  };
  const ftBadge = m => m.firstTouch ? ` <span class="badge FirstTouch" title="${esc(FT_TITLE)}">first touch</span>` : "";
  // A first-touch survivor is not verified: out of the score and the survivors, counted on its own.
  const UNVERIFIED = m => m.firstTouch && !m.data && m.status === "Survived";
  const SURVIVOR = m => m.status === "Survived" && !m.data && !m.firstTouch;
  const UV_TITLE = "survivors not verified: first touch, over the reroute budget. Left out of the score and the "
    + "survivors: on the suites checked by hand most of them were really killed. Scope the run (--filter/--files) "
    + "to decide them in a fresh process.";

  // A kill the alone pass stopped before reading again: out of the score and the kills, counted on its own.
  const UC_TITLE = "kills not confirmed: read beside other lanes, where a busy machine can end a run, and not read "
    + "again alone before that pass stopped. Left out of the score. Scope the run (--filter/--files) with --workers 1 "
    + "to decide them.";

  function counts(ms) {
    let k = 0, s = 0, n = 0, p = 0, d = 0, f = 0, u = 0, i = 0, q = 0;
    for (const m of ms) {
      if (m.firstTouch && !m.data) f++;
      // Taken out by a disable comment: never run, in no count but its own.
      if (m.ignored != null) i++;
      else if (m.data) d++;
      else if (m.unconfirmed) q++;
      else if (KILLED(m.status)) k++;
      else if (UNVERIFIED(m)) u++;
      else if (m.status === "Survived") s++;
      else if (m.status === "NoCoverage") n++;
      else p++;
    }
    const denom = k + s + n;
    return { k, s, n, p, d, f, u, i, q, score: denom ? 100 * k / denom : 0 };
  }
  const fc = R.files.map(f => counts(f.mutants));
  const total = counts(R.files.flatMap(f => f.mutants));
  // A file's survivors of one idiom fold into one row, where there are at least two (the same rule as
  // MutantIdioms.Groups): `return this` → null once per overload is one gap, not N, and so is a table of calls no
  // test checks. The group's first member stands for it in n/p navigation, so stepping through survivors visits it once.
  const groupOf = new Map();   // mutant -> its group
  const groups = [];
  R.files.forEach(f => {
    const byIdiom = new Map();
    f.mutants.filter(m => SURVIVOR(m) && m.idiom).forEach(m => {
      if (!byIdiom.has(m.idiom)) byIdiom.set(m.idiom, []);
      byIdiom.get(m.idiom).push(m);
    });
    byIdiom.forEach((ms, idiom) => {
      if (ms.length < 2) return;
      // `repeated-call:LINE:METHOD`, as MutantIdioms.RepeatedCallee reads it.
      const g = { id: groups.length, ms, callee: /^repeated-call:\d+:(.*)$/.exec(idiom)?.[1] };
      groups.push(g);
      ms.forEach(m => groupOf.set(m, g));
    });
  });
  const inGroups = table => groups.reduce((a, g) => a + (!!g.callee === table ? g.ms.length : 0), 0);
  const groupedNote = [
    inGroups(false) && `${inGroups(false)} of them are fluent returns, one row per file.`,
    inGroups(true) && `${inGroups(true)} of them are in tables of repeated calls, one row per table.`,
  ].filter(Boolean).map(s => " " + s).join("");
  const survivors = [];
  R.files.forEach((f, fi) => f.mutants.forEach(m => {
    if (SURVIVOR(m) && (!groupOf.has(m) || groupOf.get(m).ms[0] === m))
      survivors.push({ fi, m });
  }));

  // ── state ──
  let sel = null;              // file index, or null = summary
  let survOnly = false;
  let filter = "";
  let survPos = -1;
  const openGroups = new Set(); // ids of the expanded groups
  const active = new Map();    // `${fi}|${line}` -> mutant id

  // The run's own grades (thresholds.high and break), so a score reads here as it does in the console.
  const scoreCls = v => v >= R.thresholds.high ? "good" : v >= R.thresholds.low ? "warn" : "bad";
  // No scored mutants, or a run whose every warm run stuck with no test running (R.noScore): no score.
  const scoreTxt = (c, dp = 1) => c.k + c.s + c.n && !R.noScore ? c.score.toFixed(dp) + "%" : "–";
  // A file's score, coloured by the same grades as the header's (uncoloured when there is no score).
  const gradedScore = (c, dp = 1) => c.k + c.s + c.n && !R.noScore
    ? `<span style="color:var(--${{ good: "killed", warn: "suspect", bad: "survived" }[scoreCls(c.score)]})">${scoreTxt(c, dp)}</span>`
    : scoreTxt(c, dp);
  const meter = (c, h, anim) => {
    const t = Math.max(c.k + c.q + c.s + c.u + c.n + c.p, 1);
    const seg = (w, k) => {
      const pct = `${(100 * w / t).toFixed(2)}%`;
      return anim ? `<i class="${k}" style="width:0" data-w="${pct}"></i>` : `<i class="${k}" style="width:${pct}"></i>`;
    };
    return `<div class="meter"${h ? ` style="height:${h}px"` : ""}>${seg(c.k, "mk")}${seg(c.q, "mu")}${seg(c.s, "ms")}${seg(c.u, "mu")}${seg(c.n, "mn")}${seg(c.p, "mp")}</div>`;
  };

  function headerScore() {
    // The run's counts (R.totals), the ones the gate reads: they include scored mutants with no source to list,
    // which the per-file counts don't.
    const t = { k: R.totals.killed, s: R.totals.survived, n: R.totals.noCoverage, u: R.totals.unverified || 0, q: R.totals.unconfirmed || 0 };
    const all = R.noScore ? 0 : t.k + t.s + t.n;
    const allPct = all ? 100 * t.k / all : 0;
    const uv = t.u ? `<div class="allscore uv" title="${esc(UV_TITLE)}"><b>${t.u}</b> unverified survivor${t.u > 1 ? "s" : ""} left out</div>` : "";
    const uc = t.q ? `<div class="allscore uv" title="${esc(UC_TITLE)}"><b>${t.q}</b> unconfirmed kill${t.q > 1 ? "s" : ""} left out</div>` : "";
    // What a --since run's score is a score of: facts, not a warning.
    const diff = R.diff
      ? `<div class="diff"><b>${esc(R.diff.title)}</b><dl><dt>since</dt><dd>${esc(R.diff.since)}</dd><dt>merge base</dt><dd>${esc(R.diff.base)}</dd></dl></div>`
      : "";
    const excused = R.breakExcused ? `<div class="allscore excused">${esc(R.breakExcused)}</div>` : "";
    // No score is a caution unless there was nothing to mutate.
    return `<div class="score${all ? " " + (R.breakExcused ? "warn" : scoreCls(allPct)) : R.noScore && !R.nothingToMutate ? " bad" : ""}" ${R.noScore ? `title="${esc(R.noScore)}"` : ""}>${all ? allPct.toFixed(1) + "%" : "–"}<small>${R.noScore ? "no score" : "mutation score"}</small></div>` + excused + diff + uv + uc;
  }

  // ── skeleton ──
  document.getElementById("app").innerHTML = `
    <nav>
      <div class="brand"><span class="logo" aria-hidden="true">${window.LOGO || ""}</span><b>mutato</b><span class="sub">${esc(R.title)}</span></div>
      <div class="totals">
        ${headerScore()}
        <div id="totmeter">${meter(total, 0, true)}</div>
        <div class="chips">
          <span class="chip k"><b>${total.k}</b> killed</span>
          ${total.q ? `<span class="chip u" title="${esc(UC_TITLE)}"><b>${total.q}</b> unconfirmed</span>` : ""}
          <span class="chip s"><b>${total.s}</b> survived</span>
          ${total.u ? `<span class="chip u" title="${esc(UV_TITLE)}"><b>${total.u}</b> unverified</span>` : ""}
          <span class="chip n"><b>${total.n}</b> no cover</span>
          ${total.d ? `<span class="chip"><b>${total.d}</b> data</span>` : ""}
          ${total.i ? `<span class="chip" title="taken out by disable comments: never run, not in the score"><b>${total.i}</b> ignored</span>` : ""}
          ${total.f ? `<span class="chip f" title="${esc(FT_TITLE)}"><b>${total.f}</b> first touch</span>` : ""}
          ${total.p ? `<span class="chip"><b>${total.p}</b> pending</span>` : ""}
        </div>
      </div>
      <div class="controls">
        <div class="seg">
          <button id="segall" class="on">all files</button>
          <button id="segsurv" class="surv">${icon("Survived")} with survivors</button>
        </div>
        <input id="q" type="search" placeholder="filter files…" autocomplete="off">
      </div>
      <div class="tree" id="tree"></div>
      <div class="foot">
        <kbd>n</kbd>/<kbd>p</kbd> next/prev survivor · click an underlined expression to apply its mutation<br>
        ${esc(R.tool)} · ${esc(R.generated)}
      </div>
    </nav>
    <main id="main"></main>`;

  // Trust banner: sits outside #main, which gets replaced on every navigation, so a
  // caveat cannot scroll or click away from the score it qualifies. Only a caution, a verdict
  // that may be wrong, is loud; the other notes say how the run went, folded away.
  if (R.trust && R.trust.length) {
    // Backticks in a note mark a command.
    const cmd = s => esc(s).replace(/`([^`]+)`/g, "<code>$1</code>");
    const note = t => `<div class="tn"><div class="tt">${esc(t.title)}</div>` +
      (t.facts.length ? `<dl>${t.facts.map(([l, v]) => `<dt>${esc(l)}</dt><dd>${cmd(v)}</dd>`).join("")}</dl>` : "") +
      `<p>${cmd(t.effect)}</p>` + (t.fix ? `<p class="fix">${cmd(t.fix)}</p>` : "") + `</div>`;
    const cautions = R.trust.filter(t => t.caution), notes = R.trust.filter(t => !t.caution);
    const b = document.createElement("div");
    b.className = "trust";
    b.innerHTML = (cautions.length
      ? `<div class="caution"><b>⚠ Some verdicts here may be wrong</b>${cautions.map(note).join("")}</div>`
      : "") +
      (notes.length
        ? `<details class="notes"><summary>${notes.length} note${notes.length > 1 ? "s" : ""} on this run</summary>${notes.map(note).join("")}</details>`
        : "");
    document.getElementById("main").before(b);
  }

  // ── sidebar tree ──
  function renderTree() {
    const q = filter.toLowerCase();
    let html = `<button class="f sum${sel === null ? " on" : ""}" data-f="-1"><div class="row"><span class="n"><i class="ic sum-ic"></i> Summary</span></div></button>`;
    let dir = null, tgt = null;
    R.files.forEach((f, fi) => {
      const c = fc[fi];
      if (survOnly && !c.s) return;
      if (q && !f.path.toLowerCase().includes(q) && !(f.target || "").toLowerCase().includes(q)) return;
      // A run with several targets (ADR 0002): each target's files under its name.
      if (f.target && f.target !== tgt) { html += `<div class="tgt">${esc(f.target)}</div>`; tgt = f.target; dir = null; }
      const d = f.path.includes("/") ? f.path.slice(0, f.path.lastIndexOf("/")) : "";
      if (d !== dir) { if (d) html += `<div class="dir">${esc(d)}</div>`; dir = d; }
      html += `<button class="f${sel === fi ? " on" : ""}" data-f="${fi}">
        <div class="row"><span class="n">${esc(f.path.split("/").pop())}</span>
        <span class="pct">${c.s ? `<span class="sv">${icon("Survived")}${c.s}</span>` : ""}<span class="sc">${gradedScore(c, 0)}</span></span></div>
        ${meter(c, 3)}</button>`;
    });
    document.getElementById("tree").innerHTML = html;
  }

  // ── summary view ──
  function renderSummary() {
    const rows = R.files.map((f, fi) => ({ f, fi, c: fc[fi] }))
      .filter(r => !survOnly || r.c.s)
      .sort((a, b) => b.c.s - a.c.s || b.c.n - a.c.n || (a.f.path < b.f.path ? -1 : 1));
    const nf = new Set(survivors.map(x => x.fi)).size;
    // The run's count, as in the header: one with no source to list has no row below, but is unconfirmed all the same.
    const unconfirmed = R.totals.unconfirmed || 0;
    const pending = R.totals.pending || 0;
    // A run that gives no score, or stopped before some mutants had a verdict, can't say everything was killed.
    const hero = total.s === 0 && total.u === 0 && !unconfirmed && !pending && !R.noScore && total.k > 0
      ? `<div class="hero Killed">${icon()}<span>No surviving mutants${R.diff ? " in the changed lines" : ""} — every covered mutant was killed.</span></div>`
      : total.s > 0
        ? `<div class="hero s Survived">${icon()}<span><b>${total.s} surviving mutant${total.s > 1 ? "s" : ""}</b> in ${nf} file${nf > 1 ? "s" : ""} — these code changes went undetected by the tests.${groupedNote}</span></div>`
        : R.nothingToMutate
          ? `<div class="hero none">${icon()}<span><b>Nothing to mutate${R.diff ? " in the diff" : ""}</b>: ${esc(R.noScore)}.</span></div>`
          : pending && !R.noScore
            ? `<div class="hero none">${icon()}<span><b>${pending} mutant${pending > 1 ? "s" : ""} got no verdict</b>: these results are partial.</span></div>`
            : "";
    const noScoreHero = R.noScore && !R.nothingToMutate
      ? `<div class="hero u">${icon("Unconfirmed")}<span>${esc(R.noScore[0].toUpperCase() + R.noScore.slice(1))}.</span></div>`
      : "";
    // Their own line, as no cover has its own column: not test gaps until a fresh process decides them.
    const uvHero = total.u
      ? `<div class="hero u">${icon("FirstTouch")}<span><b>${total.u} survivor${total.u > 1 ? "s" : ""} not verified</b>: first touch, over the reroute budget. They are left out of the score and the survivors above: on the suites checked by hand most of them were really killed. Scope the run (<code>--filter</code>/<code>--files</code>) to decide them in a fresh process.</span></div>`
      : "";
    const ucHero = unconfirmed
      ? `<div class="hero u">${icon("Unconfirmed")}<span><b>${unconfirmed} kill${unconfirmed > 1 ? "s" : ""} not confirmed</b>: read beside other lanes, where a busy machine can end a run, and not read again alone before that pass stopped. They are left out of the score. Scope the run (<code>--filter</code>/<code>--files</code>) with <code>--workers 1</code> to decide them.</span></div>`
      : "";
    document.getElementById("main").innerHTML = `<div class="pad">
      <h2>Summary</h2><div class="path">${R.files.length} mutated files · ${R.files.reduce((a, f) => a + f.mutants.length, 0)} mutants${R.diff ? " · changed lines only" : ""}</div>
      ${noScoreHero}${hero}${uvHero}${ucHero}
      <table><tr><th>File</th><th></th><th class="r">Score</th><th class="r">Killed</th>${total.q ? `<th class="r" title="${esc(UC_TITLE)}">Unconfirmed</th>` : ""}<th class="r">Survived</th>${total.u ? `<th class="r" title="${esc(UV_TITLE)}">Unverified</th>` : ""}<th class="r">No cover</th><th class="r">Mutants</th></tr>
      ${rows.map(({ f, fi, c }) => `<tr class="click" data-f="${fi}">
        <td><span class="fp">${f.target ? `${esc(f.target)} · ` : ""}${esc(f.path)}</span></td>
        <td>${meter(c, 5)}</td>
        <td class="r">${gradedScore(c)}</td>
        <td class="r">${c.k}</td>${total.q ? `<td class="r${c.q ? " u" : ""}">${c.q}</td>` : ""}<td class="r${c.s ? " s" : ""}">${c.s}</td>${total.u ? `<td class="r${c.u ? " u" : ""}">${c.u}</td>` : ""}
        <td class="r">${c.n}</td><td class="r">${f.mutants.length}</td></tr>`).join("")}
      </table></div>`;
  }

  // ── file view ──
  function activeFor(fi) {
    const m = new Map();
    for (const [k, v] of active) {
      const i = k.indexOf("|");
      if (+k.slice(0, i) === fi) {
        const mu = R.files[fi].mutants.find(x => x.id === v);
        if (mu) m.set(+k.slice(i + 1), mu);
      }
    }
    return m;
  }

  function composeLines(f, fi) {
    const act = activeFor(fi);
    const out = [];
    for (let i = 1; i <= f.lines.length; i++) {
      const m = act.get(i);
      if (m && m.ml) {
        m.ml.forEach((h, j) => out.push({ h, no: j === 0 ? i : "·", m }));
        i = Math.max(m.endLine, i);
      } else {
        out.push({ h: f.lines[i - 1], no: i });
      }
    }
    return out;
  }

  function chipRow(f, m) {
    const group = f.mutants.filter(x => x.line === m.line && x.ml);
    return `<div class="mrow">${group.map(x => `
      <button class="${cls(x)}${x.id === m.id ? " on" : ""}" data-m="${x.id}" data-line="${x.line}"
        title="#${x.id} ${esc(x.op)} — ${label(x)}${x.firstTouch ? " (first touch: may not reproduce)" : ""}${x.tests ? `, ${x.tests} covering test${x.tests > 1 ? "s" : ""}` : ""}">
        ${icon()}<span class="id">#${x.id}</span><span class="ch">${esc(x.desc)}</span><span
          >${label(x)}${x.firstTouch ? " · first touch" : ""}${x.tests ? ` · ${x.tests} test${x.tests > 1 ? "s" : ""}` : ""}</span></button>`).join("")}
      <button class="revert" data-revert="${m.line}">restore original</button></div>`;
  }

  function renderCode(fi) {
    const f = R.files[fi];
    const survLines = new Set(f.mutants.filter(SURVIVOR).map(m => m.line));
    const lines = composeLines(f, fi);
    document.getElementById("code").innerHTML = lines.map(l => {
      const c = l.m ? "act" : survLines.has(l.no) ? "surv" : "";
      let s = `<div class="l${c ? " " + c : ""}" data-n="${l.no}"><span class="ln">${l.no}</span><span class="lc">${l.h || " "}</span></div>`;
      if (l.m && l.no !== "·") s += chipRow(f, l.m);
      return s;
    }).join("");
    const act = activeFor(fi);
    document.querySelectorAll("#code button.mi").forEach(b =>
      b.classList.toggle("on", act.get(+b.dataset.line)?.id === +b.dataset.m));
  }

  function renderFile(fi) {
    const f = R.files[fi], c = fc[fi];
    document.getElementById("main").innerHTML = `
      <div class="filehead">
        <div class="grow"><h2>${esc(f.path.split("/").pop())}</h2><div class="path">${f.target ? `${esc(f.target)} · ` : ""}${esc(f.path)}</div></div>
        <span class="stat">
          ${gradedScore(c)}
          <span class="k Killed">${icon()}${c.k}</span>
          ${c.q ? `<span class="u" title="${esc(UC_TITLE)}">${icon("Unconfirmed")}${c.q} unconfirmed</span>` : ""}
          ${c.s ? `<span class="s Survived">${icon()}${c.s}</span>` : ""}
          ${c.u ? `<span class="u" title="${esc(UV_TITLE)}">${icon("FirstTouch")}${c.u} unverified</span>` : ""}
          ${c.n ? `<span class="NoCoverage">${icon()}${c.n}</span>` : ""}</span>
        ${survivors.length ? `<div class="navbtns">
          <button id="prevs" class="Survived" title="previous survivor (p)">‹ ${icon()} prev</button>
          <button id="nexts" class="Survived" title="next survivor (n)">${icon()} next ›</button></div>` : ""}
      </div>
      <div class="pad" style="padding-top:0">
        <div class="code" id="code"></div>
        <table><tr><th></th><th class="r">Line</th><th>Mutator</th><th>Change</th><th class="r">Tests</th><th></th></tr>
        ${f.mutants.map(m => {
          const g = groupOf.get(m);
          return !g ? mutRow(m) : g.ms[0] === m ? groupRow(g) + g.ms.map(x => mutRow(x, g)).join("") : "";
        }).join("")}
        </table></div>`;
    renderCode(fi);
  }

  function mutRow(m, g) {
    return `<tr class="click${g ? ` gm${openGroups.has(g.id) ? " open" : ""}` : ""}"${g ? ` data-of="${g.id}"` : ""} data-line="${m.line}">
          <td><span class="badge ${cls(m)}">${icon()}${label(m)}</span>${ftBadge(m)}</td>
          <td class="r">${m.line}</td>
          <td class="d">${esc(m.op)}</td>
          <td><span class="d">${esc(m.desc)}</span>${m.ignored != null ? `<span class="cov">${esc(m.ignored)}</span>` : testsLine(m)}</td>
          <td class="r">${m.tests || ""}</td>
          <td>${m.ml ? `<button class="viewbtn" data-m="${m.id}" data-line="${m.line}">view</button>` : ""}</td>
        </tr>`;
  }

  // The row a group shows where its first member would sit. Its members follow it directly as `gm` rows, hidden
  // until the group is expanded.
  function groupRow(g) {
    const lines = [...new Set(g.ms.map(x => x.line))];
    const open = openGroups.has(g.id);
    const [what, why, note] = g.callee
      ? [`in repeated ${esc(g.callee)}(…) calls`, "the calls read as a table of fixed values", "no test notices a change to these rows"]
      : ["fluent return → null", "each overload hands back what it was called on, and no test chains a call after it",
        "no test chains a call after these overloads"];
    return `<tr class="click grp" tabindex="0" role="button" aria-expanded="${open}" data-grp="${g.id}" data-line="${g.ms[0].line}" title="${open ? "collapse" : "expand"} the ${g.ms.length} survivors">
      <td><span class="badge Survived">${icon()}survived ×${g.ms.length}</span></td>
      <td class="r">${lines[0]}</td>
      <td class="d">${[...new Set(g.ms.map(x => esc(x.op)))].join(", ")}</td>
      <td><span class="d"><span class="caret">${open ? "▾" : "▸"}</span> ${what}</span><span class="cov" title="${why}">lines ${lines.slice(0, 12).join(", ")}${lines.length > 12 ? ` +${lines.length - 12} more` : ""} · ${note}</span></td>
      <td class="r"></td><td></td></tr>`;
  }

  function renderMain() {
    if (sel === null) renderSummary(); else renderFile(sel);
  }

  // ── interactions ──
  function toggle(fi, line, id) {
    const key = `${fi}|${line}`;
    if (active.get(key) === id) active.delete(key); else active.set(key, id);
    renderCode(fi);
  }

  function jumpToLine(line, apply) {
    const el = document.querySelector(`#code .l[data-n="${line}"]`);
    if (el) {
      el.scrollIntoView({ block: "center", behavior: "smooth" });
      if (!apply) { el.classList.remove("flash"); void el.offsetWidth; el.classList.add("flash"); }
    }
  }

  function gotoSurvivor(delta) {
    if (!survivors.length) return;
    survPos = (survPos + delta + survivors.length) % survivors.length;
    const { fi, m } = survivors[survPos];
    if (sel !== fi) { sel = fi; renderTree(); renderMain(); }
    jumpToLine(m.line);
  }

  document.getElementById("app").addEventListener("click", e => {
    const t = e.target;
    const fbtn = t.closest("[data-f]");
    if (fbtn) {
      sel = +fbtn.dataset.f < 0 ? null : +fbtn.dataset.f;
      renderTree(); renderMain();
      document.getElementById("main").scrollTop = 0;
      return;
    }
    if (t.closest("#prevs")) return gotoSurvivor(-1);
    if (t.closest("#nexts")) return gotoSurvivor(1);
    if (t.id === "segall" || t.id === "segsurv") {
      survOnly = t.id === "segsurv";
      document.getElementById("segall").classList.toggle("on", !survOnly);
      document.getElementById("segsurv").classList.toggle("on", survOnly);
      renderTree(); if (sel === null) renderMain();
      return;
    }
    const rv = t.closest("button[data-revert]");
    if (rv && sel !== null) {
      active.delete(`${sel}|${rv.dataset.revert}`);
      renderCode(sel);
      return;
    }
    const mb = t.closest("button[data-m]");
    if (mb && sel !== null) {
      toggle(sel, +mb.dataset.line, +mb.dataset.m);
      if (mb.classList.contains("viewbtn")) jumpToLine(+mb.dataset.line, true);
      return;
    }
    // The mutated span itself is the primary affordance — only statuses that want
    // attention carry a visible indicator button, so everything else is applied
    // by clicking the underlined code. Spans without a replacement are inert.
    const sp = t.closest("span.mut[data-m]");
    if (sp && sel !== null) {
      const mu = R.files[sel].mutants.find(x => x.id === +sp.dataset.m);
      if (mu && mu.ml) toggle(sel, mu.line, mu.id);  // the span ships an id only; its line comes from the payload
      return;
    }
    const grp = t.closest("tr[data-grp]");
    if (grp) {
      // Toggled in place rather than re-rendered, so the table keeps its scroll position.
      const id = +grp.dataset.grp;
      const open = !openGroups.has(id);
      if (open) openGroups.add(id); else openGroups.delete(id);
      document.querySelectorAll(`#main tr.gm[data-of="${id}"]`).forEach(r => r.classList.toggle("open", open));
      grp.querySelector(".caret").textContent = open ? "▾" : "▸";
      grp.setAttribute("aria-expanded", String(open));
      return;
    }
    const row = t.closest("tr[data-line]");
    if (row) jumpToLine(+row.dataset.line);
  });

  // A group row is a button: Enter or Space toggles it like a click.
  document.addEventListener("keydown", e => {
    if ((e.key === "Enter" || e.key === " ") && e.target.matches?.("tr[data-grp]")) {
      e.preventDefault();
      e.target.click();
    }
  });

  document.addEventListener("keydown", e => {
    if (e.target.tagName === "INPUT" || e.metaKey || e.ctrlKey || e.altKey) return;
    if (e.key === "n" || e.key === "j") gotoSurvivor(1);
    else if (e.key === "p" || e.key === "k") gotoSurvivor(-1);
  });

  document.getElementById("q").addEventListener("input", e => { filter = e.target.value; renderTree(); });

  // ── first paint ──
  renderTree();
  renderMain();
  requestAnimationFrame(() => requestAnimationFrame(() =>
    document.querySelectorAll("#totmeter .meter i").forEach(i => { i.style.width = i.dataset.w; })));
})();

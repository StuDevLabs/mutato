// Client-side controller for the /walkthrough/ interactive mutation-testing explainer.
// Zero inline event handlers; every listener is bound cleanly here so strict CSP holds.

import {
  EXECUTION_MUTANTS,
  HEALTH_SCENARIOS,
  PIPELINE_STAGES,
  SCHEMATA_SNIPPETS,
  computeMutantBudget,
  createSchedulerSim,
  evaluateCoverageTrap,
  evaluateDriftWindow,
  evaluateExecutionSuite,
  getActiveExecutionTests,
  stepScheduler,
} from './walkthrough-sim.mjs';

function escapeHtml(text: string): string {
  return text
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

function prefersReducedMotion(): boolean {
  return typeof window !== 'undefined' && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
}

// ============================================================================
// Sticky Chapter Rail Scroll-Spy
// ============================================================================

function initChapterRail() {
  const links = [...document.querySelectorAll<HTMLAnchorElement>('.wt-rail__link')];
  const sections = links
    .map((a) => {
      const id = a.getAttribute('href')?.slice(1);
      return id ? document.getElementById(id) : null;
    })
    .filter((el): el is HTMLElement => el !== null);

  if (!links.length || !sections.length || !('IntersectionObserver' in window)) return;

  const setActive = (id: string) => {
    for (const a of links) {
      a.setAttribute('aria-current', a.getAttribute('href') === `#${id}` ? 'true' : 'false');
    }
  };

  setActive(sections[0].id);

  const observer = new IntersectionObserver(
    (entries) => {
      const visible = entries
        .filter((e) => e.isIntersecting)
        .sort((a, b) => a.boundingClientRect.top - b.boundingClientRect.top);
      if (visible.length > 0) {
        setActive(visible[0].target.id);
      }
    },
    { rootMargin: '-18% 0px -65% 0px', threshold: 0.05 },
  );

  for (const sec of sections) observer.observe(sec);
}

// ============================================================================
// Chapter 1: The Lie of 100% Line Coverage
// ============================================================================

function initChapter1() {
  const codeEl = document.getElementById('ch1-code');
  const testsEl = document.getElementById('ch1-tests');
  const testSummaryEl = document.getElementById('ch1-test-summary');
  const bannerEl = document.getElementById('ch1-banner');
  const covBadge = document.getElementById('ch1-cov-badge');
  const btnCov = document.getElementById('ch1-btn-cov') as HTMLButtonElement | null;
  const btnMutate = document.getElementById('ch1-btn-mutate') as HTMLButtonElement | null;
  const btnBoundary = document.getElementById('ch1-btn-boundary') as HTMLButtonElement | null;

  if (!codeEl || !testsEl || !testSummaryEl || !bannerEl || !covBadge || !btnCov || !btnMutate || !btnBoundary) return;

  let showCoverage = true;
  let mutated = false;
  let includeBoundaryTest = false;

  const lines = [
    { no: 1, text: 'public static decimal CalculateFee(decimal orderTotal, bool isMember)' },
    { no: 2, text: '    if (isMember)' },
    { no: 3, text: '        return 0m;' },
    { no: 4, text: '    if (orderTotal >= 50m)', mutatedText: '    if (orderTotal > 50m)' },
    { no: 5, text: '        return 0m;' },
    { no: 6, text: '    return 7.50m;' },
  ];

  const render = () => {
    const state = evaluateCoverageTrap({ mutated, includeBoundaryTest });

    btnCov.setAttribute('aria-pressed', String(showCoverage));
    btnCov.classList.toggle('wt-btn--active', showCoverage);

    btnMutate.setAttribute('aria-pressed', String(mutated));
    btnMutate.classList.toggle('wt-btn--danger', mutated);
    btnMutate.textContent = mutated ? 'Restore original (>= 50m)' : 'Plant bug (>= → >)';

    btnBoundary.setAttribute('aria-pressed', String(includeBoundaryTest));
    btnBoundary.classList.toggle('wt-btn--primary', includeBoundaryTest);
    btnBoundary.textContent = includeBoundaryTest
      ? '✓ Boundary test added (50m)'
      : '+ Add boundary test (50m)';

    covBadge.textContent = `${state.lineCoveragePct}% line coverage`;

    codeEl.innerHTML = lines
      .map((line) => {
        const isCovered = showCoverage && state.coveredLines.includes(line.no);
        const isMutLine = mutated && Boolean(line.mutatedText);
        const cls = ['wt-line', isCovered ? 'wt-line--covered' : '', isMutLine ? 'wt-line--mutated' : '']
          .filter(Boolean)
          .join(' ');
        let contentHtml = escapeHtml(line.text);
        if (isMutLine) {
          contentHtml = `    if (orderTotal <span class="wt-diff-del">&gt;=</span> <span class="wt-diff-ins">&gt;</span> 50m)`;
        }
        return `<div class="${cls}"><span class="wt-line__no">${line.no}</span><span class="wt-line__cov" aria-hidden="true"></span><span>${contentHtml}</span></div>`;
      })
      .join('');

    const passCount = state.results.filter((r) => r.passed).length;
    const failCount = state.results.length - passCount;
    testSummaryEl.textContent = failCount > 0 ? `${passCount} passed, ${failCount} failed` : `${passCount} passed`;

    testsEl.innerHTML = state.results
      .map((r) => {
        const rowCls = r.passed ? 'wt-explorer__row' : 'wt-explorer__row wt-explorer__row--fail';
        const iconHtml = r.passed
          ? '<span class="wt-icon wt-icon--pass" aria-label="Passed">✓</span>'
          : '<span class="wt-icon wt-icon--fail" aria-label="Failed">✗</span>';
        const subCls = r.passed ? 'wt-explorer__sub' : 'wt-explorer__sub wt-explorer__sub--fail';
        const actualDetail = r.passed
          ? `${r.call} → ${r.actual.toFixed(2)}m`
          : `Assert.Equal(${r.expected.toFixed(2)}m, actual) failed — got ${r.actual.toFixed(2)}m`;
        return `<div class="${rowCls}">
          ${iconHtml}
          <div class="wt-explorer__main">
            <div class="wt-explorer__title">${escapeHtml(r.name)}</div>
            <div class="${subCls}">${escapeHtml(actualDetail)}</div>
          </div>
          <div class="wt-explorer__right">${r.passed ? '14 ms' : '16 ms'}</div>
        </div>`;
      })
      .join('');

    if (state.verdict === 'baseline') {
      bannerEl.className = 'wt-verdict-banner wt-verdict-banner--baseline';
      bannerEl.innerHTML = `
        <div>
          <div class="wt-verdict-banner__title">Baseline run: 100% line coverage, all tests green</div>
          <div class="wt-verdict-banner__sub">Every single line executed. Now click <strong>Plant bug (&gt;= → &gt;)</strong> to see if these tests actually protect the boundary.</div>
        </div>
        <span class="wt-badge wt-badge--neutral">UNMUTATED</span>`;
    } else if (state.verdict === 'survived') {
      bannerEl.className = 'wt-verdict-banner wt-verdict-banner--survived';
      bannerEl.innerHTML = `
        <div>
          <div class="wt-verdict-banner__title">⚠ Mutant SURVIVED — despite 100% line coverage!</div>
          <div class="wt-verdict-banner__sub">All ${state.results.length} tests still passed green! None of them checked <code>orderTotal == 50m</code>, so a real off-by-one bug slipped straight to production. Try adding the boundary test.</div>
        </div>
        <span class="wt-badge wt-badge--bad">SURVIVED (BAD)</span>`;
    } else {
      bannerEl.className = 'wt-verdict-banner wt-verdict-banner--killed';
      bannerEl.innerHTML = `
        <div>
          <div class="wt-verdict-banner__title">✓ Mutant KILLED by ${escapeHtml(state.killer ?? '')}!</div>
          <div class="wt-verdict-banner__sub">A test <strong>failed</strong> when we broke the code — and in mutation testing, a failing test is a <strong>win</strong>! Your suite proved it guards the 50m boundary.</div>
        </div>
        <span class="wt-badge wt-badge--good">KILLED (GOOD!)</span>`;
    }
  };

  btnCov.addEventListener('click', () => {
    showCoverage = !showCoverage;
    render();
  });
  btnMutate.addEventListener('click', () => {
    mutated = !mutated;
    render();
  });
  btnBoundary.addEventListener('click', () => {
    includeBoundaryTest = !includeBoundaryTest;
    render();
  });

  render();
}

// ============================================================================
// Chapter 2: One Compile, Many Mutants (Schemata Inspector)
// ============================================================================

function initChapter2() {
  const segBtns = [...document.querySelectorAll<HTMLButtonElement>('[data-ch2-snippet]')];
  const stripEl = document.getElementById('ch2-mutant-strip');
  const regValEl = document.getElementById('ch2-active-id');
  const regDescEl = document.getElementById('ch2-active-desc');
  const srcNameEl = document.getElementById('ch2-src-name');
  const srcEl = document.getElementById('ch2-src-code');
  const schEl = document.getElementById('ch2-schemata-code');

  if (!stripEl || !regValEl || !regDescEl || !srcNameEl || !srcEl || !schEl) return;

  let snippetKey: keyof typeof SCHEMATA_SNIPPETS = 'shipping';
  let mountedSnippetKey: keyof typeof SCHEMATA_SNIPPETS | null = null;
  let activeMutantId: number | null = 3; // start on the >= -> > boundary mutant

  const render = () => {
    const snippet = SCHEMATA_SNIPPETS[snippetKey];
    const activeMutant = snippet.mutants.find((m) => m.id === activeMutantId) ?? null;

    // Remember focused source-span button so keyboard users can keep pressing Enter to cycle
    const activeEl = document.activeElement as HTMLElement | null;
    const focusedSpanIds =
      activeEl && srcEl.contains(activeEl) ? activeEl.getAttribute('data-line-mutants') : null;

    for (const btn of segBtns) {
      btn.setAttribute('aria-pressed', String(btn.dataset.ch2Snippet === snippetKey));
    }

    srcNameEl.textContent = snippet.filename;
    regValEl.textContent = `MutantContext.ActiveId = ${activeMutant ? activeMutant.id : 0}`;
    regDescEl.textContent = activeMutant
      ? `${activeMutant.label} (${activeMutant.operator}): ${activeMutant.explanation}`
      : 'Baseline (0): every IsActive(id) check returns false — your original code runs untouched.';

    // Mutant pill bar: mount once per snippet and update aria-pressed in place to preserve focus
    if (mountedSnippetKey !== snippetKey) {
      stripEl.innerHTML = [
        `<button type="button" class="wt-mpill" data-mpill="0" aria-pressed="${activeMutant === null}">M0 · Original</button>`,
        ...snippet.mutants.map(
          (m) =>
            `<button type="button" class="wt-mpill" data-mpill="${m.id}" aria-pressed="${activeMutant?.id === m.id}">${escapeHtml(m.label)} · ${escapeHtml(m.original)} → ${escapeHtml(m.replacement)}</button>`,
        ),
      ].join('');
      mountedSnippetKey = snippetKey;
    } else {
      for (const pill of stripEl.querySelectorAll<HTMLButtonElement>('[data-mpill]')) {
        const id = Number(pill.dataset.mpill);
        const pressed = id === 0 ? activeMutant === null : activeMutant?.id === id;
        pill.setAttribute('aria-pressed', String(pressed));
      }
    }

    // Source pane with clickable mutant spans (live in-place replacement!)
    srcEl.innerHTML = snippet.sourceLines
      .map((lineText, idx) => {
        const lineNo = idx + 1;
        const lineMutants = snippet.mutants.filter((m) => m.line === lineNo);
        const isActiveLine = activeMutant?.line === lineNo;
        let html = escapeHtml(lineText);

        if (lineMutants.length > 0) {
          const targetOrig = lineMutants[0].original;
          const isLineActive = activeMutant && activeMutant.line === lineNo;
          const displayToken = isLineActive ? activeMutant.replacement : targetOrig;
          const btnCls = isLineActive ? 'wt-span-btn wt-span-btn--active' : 'wt-span-btn';
          const idsAttr = lineMutants.map((m) => m.id).join(',');
          const replaced = escapeHtml(lineText).replace(
            escapeHtml(targetOrig),
            `<button type="button" class="${btnCls}" data-line-mutants="${idsAttr}" title="Click to toggle/cycle mutants on this span">${escapeHtml(displayToken)}</button>`,
          );
          html = replaced;
        }

        const cls = ['wt-line', isActiveLine ? 'wt-line--mutated' : ''].filter(Boolean).join(' ');
        const diffDrawer =
          isActiveLine && activeMutant
            ? `<div class="wt-line"><span class="wt-line__no"></span><span><span class="wt-diff-del">- ${escapeHtml(activeMutant.original)}</span>  <span class="wt-diff-ins">+ ${escapeHtml(activeMutant.replacement)}</span></span></div>`
            : '';
        return `<div class="${cls}"><span class="wt-line__no">${lineNo}</span><span>${html}</span></div>${diffDrawer}`;
      })
      .join('');

    if (focusedSpanIds) {
      const targetBtn = srcEl.querySelector<HTMLButtonElement>(`[data-line-mutants="${focusedSpanIds}"]`);
      targetBtn?.focus();
    }

    // Rewritten C# schemata pane
    schEl.innerHTML = snippet.schemataLines
      .map((entry, idx) => {
        const lineNo = idx + 1;
        const isActive = activeMutant !== null && entry.mutantId === activeMutant.id;
        const isGuard = entry.mutantId === 'guard';
        const cls = [
          'wt-line',
          isActive ? 'wt-line--active-schemata' : '',
          isGuard ? 'wt-line--guard' : '',
        ]
          .filter(Boolean)
          .join(' ');
        return `<div class="${cls}"><span class="wt-line__no">${lineNo}</span><span>${escapeHtml(entry.text)}</span></div>`;
      })
      .join('');
  };

  for (const btn of segBtns) {
    btn.addEventListener('click', () => {
      const next = btn.dataset.ch2Snippet as keyof typeof SCHEMATA_SNIPPETS | undefined;
      if (next && next in SCHEMATA_SNIPPETS) {
        snippetKey = next;
        activeMutantId = SCHEMATA_SNIPPETS[next].mutants[0]?.id ?? null;
        render();
      }
    });
  }

  stripEl.addEventListener('click', (e) => {
    const btn = (e.target as HTMLElement).closest<HTMLButtonElement>('[data-mpill]');
    if (!btn) return;
    const id = Number(btn.dataset.mpill);
    activeMutantId = id === 0 ? null : id;
    render();
  });

  srcEl.addEventListener('click', (e) => {
    const btn = (e.target as HTMLElement).closest<HTMLButtonElement>('[data-line-mutants]');
    if (!btn) return;
    const ids = (btn.dataset.lineMutants ?? '')
      .split(',')
      .map(Number)
      .filter((n) => Number.isFinite(n));
    if (!ids.length) return;
    const curIdx = activeMutantId === null ? -1 : ids.indexOf(activeMutantId);
    activeMutantId = curIdx === -1 ? ids[0] : curIdx + 1 < ids.length ? ids[curIdx + 1] : null;
    render();
  });

  render();
}

// ============================================================================
// Chapter 3: The Inverted Scoreboard (Coverage Pass + Playable Sweep)
// ============================================================================

function initChapter3() {
  const btnPlay = document.getElementById('ch3-btn-play') as HTMLButtonElement | null;
  const btnStep = document.getElementById('ch3-btn-step') as HTMLButtonElement | null;
  const btnReset = document.getElementById('ch3-btn-reset') as HTMLButtonElement | null;
  const btnExact50 = document.getElementById('ch3-toggle-exact50') as HTMLButtonElement | null;
  const btnVal = document.getElementById('ch3-toggle-val') as HTMLButtonElement | null;

  const scoreEl = document.getElementById('ch3-score');
  const killedEl = document.getElementById('ch3-killed');
  const survivedEl = document.getElementById('ch3-survived');
  const skippedEl = document.getElementById('ch3-skipped');
  const mutantListEl = document.getElementById('ch3-mutant-list');
  const mutantHintEl = document.getElementById('ch3-mutant-hint');
  const runnerTitleEl = document.getElementById('ch3-runner-title');
  const activeChipEl = document.getElementById('ch3-active-chip');
  const testListEl = document.getElementById('ch3-test-list');
  const runnerFootEl = document.getElementById('ch3-runner-foot');

  if (
    !btnPlay ||
    !btnStep ||
    !btnReset ||
    !btnExact50 ||
    !btnVal ||
    !scoreEl ||
    !killedEl ||
    !survivedEl ||
    !skippedEl ||
    !mutantListEl ||
    !mutantHintEl ||
    !runnerTitleEl ||
    !activeChipEl ||
    !testListEl ||
    !runnerFootEl
  ) {
    return;
  }

  let includeExact50 = false;
  let includeValidation = false;

  // Timeline frames for realistic test-by-test dot -> spinner -> check/X playback!
  type Frame =
    | { kind: 'idle' }
    | { kind: 'coverage'; runningIdx: number; doneCount: number }
    | { kind: 'mutant-test'; mutantIdx: number; testStepIdx: number; phase: 'spin' | 'done' }
    | { kind: 'mutant-settled'; mutantIdx: number }
    | { kind: 'complete' };

  let frames: Frame[] = [];
  let frameIdx = 0;
  let selectedMutantId = 'M3';
  let manualInspectDuringCoverage = false;
  let singleRunMutantId: string | null = null;
  let timerId: number | null = null;

  // Mount the 6 mutant row buttons once and update their status in place so keyboard focus is never lost.
  const mutantRows = new Map<
    string,
    { btn: HTMLButtonElement; icon: HTMLSpanElement; sub: HTMLDivElement; right: HTMLDivElement }
  >();
  mutantListEl.innerHTML = '';
  for (const m of EXECUTION_MUTANTS) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'wt-explorer__row';
    btn.setAttribute('role', 'option');
    btn.setAttribute('aria-selected', 'false');
    btn.dataset.mutantRow = m.id;
    btn.innerHTML = `
      <span class="wt-icon wt-icon--queued" aria-label="Queued"></span>
      <div class="wt-explorer__main">
        <div class="wt-explorer__title">
          <span>${escapeHtml(m.id)}</span>
          <code>${escapeHtml(m.diff)}</code>
        </div>
        <div class="wt-explorer__sub"></div>
      </div>
      <div class="wt-explorer__right"></div>`;
    const icon = btn.querySelector<HTMLSpanElement>('.wt-icon')!;
    const sub = btn.querySelector<HTMLDivElement>('.wt-explorer__sub')!;
    const right = btn.querySelector<HTMLDivElement>('.wt-explorer__right')!;
    mutantListEl.appendChild(btn);
    mutantRows.set(m.id, { btn, icon, sub, right });
  }

  const buildFrames = (onlyMutantId: string | null = null): Frame[] => {
    const suite = evaluateExecutionSuite({ includeExact50, includeValidation });
    const activeTests = getActiveExecutionTests({ includeExact50, includeValidation });

    const list: Frame[] = [];
    if (!onlyMutantId) {
      list.push({ kind: 'idle' });
      // Coverage pass: spin through each test unmutated (ActiveId = 0)
      for (let i = 0; i < activeTests.length; i++) {
        list.push({ kind: 'coverage', runningIdx: i, doneCount: i });
      }
      list.push({ kind: 'coverage', runningIdx: -1, doneCount: activeTests.length });
    }

    suite.outcomes.forEach((o, mIdx) => {
      if (onlyMutantId && o.mutant.id !== onlyMutantId) return;
      if (o.verdict === 'no-coverage') {
        list.push({ kind: 'mutant-settled', mutantIdx: mIdx });
        return;
      }
      o.steps.forEach((step, sIdx) => {
        if (step.status === 'passed' || step.status === 'failed-kill') {
          list.push({ kind: 'mutant-test', mutantIdx: mIdx, testStepIdx: sIdx, phase: 'spin' });
          list.push({ kind: 'mutant-test', mutantIdx: mIdx, testStepIdx: sIdx, phase: 'done' });
        }
      });
      list.push({ kind: 'mutant-settled', mutantIdx: mIdx });
    });

    list.push({ kind: 'complete' });
    return list;
  };

  const updatePlayLabel = () => {
    if (timerId !== null) {
      btnPlay.textContent = '⏸ Pause';
    } else if (!singleRunMutantId && frameIdx > 0 && frameIdx < frames.length - 1) {
      btnPlay.textContent = '▶ Resume Sweep';
    } else {
      btnPlay.textContent = '▶ Replay Sweep';
    }
  };

  const stopTimer = () => {
    if (timerId !== null) {
      window.clearTimeout(timerId);
      timerId = null;
    }
    updatePlayLabel();
  };

  const render = () => {
    const suite = evaluateExecutionSuite({ includeExact50, includeValidation });
    const activeTests = getActiveExecutionTests({ includeExact50, includeValidation });

    const curFrame: Frame = frames[frameIdx] ?? { kind: 'complete' };
    updatePlayLabel();

    btnExact50.setAttribute('aria-pressed', String(includeExact50));
    btnExact50.classList.toggle('wt-btn--primary', includeExact50);
    btnExact50.textContent = includeExact50
      ? '✓ Exact50_GetsFreeShipping'
      : '+ Add Exact50_GetsFreeShipping';

    btnVal.setAttribute('aria-pressed', String(includeValidation));
    btnVal.classList.toggle('wt-btn--primary', includeValidation);
    btnVal.textContent = includeValidation
      ? '✓ ZeroAndNegative_Validation'
      : '+ Add ZeroAndNegative_Validation';

    // Determine which mutants are settled, running, or queued right now
    const settledSet = new Set<number>();
    let runningMutantIdx = -1;
    let coverageKnown = true;

    if (singleRunMutantId) {
      // Single-mutant replay: all other mutants are already settled
      const targetIdx = suite.outcomes.findIndex((o) => o.mutant.id === singleRunMutantId);
      suite.outcomes.forEach((_, idx) => {
        if (idx !== targetIdx || curFrame.kind === 'complete' || curFrame.kind === 'mutant-settled') {
          settledSet.add(idx);
        }
      });
      if (curFrame.kind === 'mutant-test') {
        runningMutantIdx = curFrame.mutantIdx;
      }
    } else if (curFrame.kind === 'idle') {
      coverageKnown = false;
    } else if (curFrame.kind === 'coverage') {
      coverageKnown = curFrame.runningIdx === -1;
    } else if (curFrame.kind === 'mutant-test') {
      runningMutantIdx = curFrame.mutantIdx;
      for (let i = 0; i < curFrame.mutantIdx; i++) settledSet.add(i);
    } else if (curFrame.kind === 'mutant-settled') {
      for (let i = 0; i <= curFrame.mutantIdx; i++) settledSet.add(i);
    } else {
      suite.outcomes.forEach((_, idx) => settledSet.add(idx));
    }

    // Scoreboard counters
    const settledOutcomes = suite.outcomes.filter((_, idx) => settledSet.has(idx));
    const kCount = settledOutcomes.filter((o) => o.verdict === 'killed').length;
    const sCount = settledOutcomes.filter((o) => o.verdict === 'survived').length;
    const ncCount = settledOutcomes.filter((o) => o.verdict === 'no-coverage').length;
    const denom = kCount + sCount + ncCount;
    const pct = denom === 0 ? 0 : Math.round((kCount / denom) * 100);
    const savedRuns = settledOutcomes.reduce((a, o) => a + o.testsSkipped, 0);

    scoreEl.textContent = denom === 0 ? '—' : `${pct}%`;
    killedEl.textContent = String(kCount);
    survivedEl.textContent = String(sCount + ncCount);
    skippedEl.textContent = String(savedRuns);

    const showingCoverage = curFrame.kind === 'coverage' && !manualInspectDuringCoverage;

    mutantHintEl.textContent = showingCoverage
      ? 'Coverage pass in progress…'
      : runningMutantIdx >= 0
        ? `Sweeping ${suite.outcomes[runningMutantIdx].mutant.id}…`
        : 'Click any mutant to inspect';

    // Left panel: update mounted Mutant Explorer rows in place (preserves keyboard focus)
    suite.outcomes.forEach((o, idx) => {
      const refs = mutantRows.get(o.mutant.id);
      if (!refs) return;
      const isSelected = selectedMutantId === o.mutant.id && !showingCoverage;
      const isRunning = idx === runningMutantIdx;
      const isSettled = settledSet.has(idx);
      const coveringCount = o.steps.filter((s) => s.status !== 'not-covering').length;

      let iconClass = 'wt-icon wt-icon--queued';
      let iconText = '';
      let iconLabel = 'Queued';
      let badgeHtml = '<span class="wt-badge wt-badge--neutral">Queued</span>';

      if (isRunning) {
        iconClass = 'wt-icon wt-icon--spin';
        iconLabel = 'Running';
        badgeHtml = '<span class="wt-badge wt-badge--warn">Running…</span>';
      } else if (isSettled) {
        if (o.verdict === 'killed') {
          iconClass = 'wt-icon wt-icon--pass';
          iconText = '✓';
          iconLabel = 'Killed';
          badgeHtml = '<span class="wt-badge wt-badge--good">KILLED</span>';
        } else if (o.verdict === 'survived') {
          iconClass = 'wt-icon wt-icon--fail';
          iconText = '!';
          iconLabel = 'Survived';
          badgeHtml = '<span class="wt-badge wt-badge--bad">SURVIVED</span>';
        } else {
          iconClass = 'wt-icon wt-icon--nocov';
          iconText = '○';
          iconLabel = 'No coverage';
          badgeHtml = '<span class="wt-badge wt-badge--bad">NO COV</span>';
        }
      } else if (coverageKnown && o.verdict === 'no-coverage') {
        iconClass = 'wt-icon wt-icon--nocov';
        iconText = '○';
        iconLabel = 'No coverage';
        badgeHtml = '<span class="wt-badge wt-badge--bad">NO COV</span>';
      }

      const covLabel = coverageKnown
        ? `${coveringCount} covering ${coveringCount === 1 ? 'test' : 'tests'}`
        : 'coverage pending';

      refs.btn.className = [
        'wt-explorer__row',
        isSelected ? 'wt-explorer__row--selected' : '',
        isRunning ? 'wt-explorer__row--running' : '',
      ]
        .filter(Boolean)
        .join(' ');
      refs.btn.setAttribute('aria-selected', String(isSelected));
      refs.icon.className = iconClass;
      refs.icon.textContent = iconText;
      refs.icon.setAttribute('aria-label', iconLabel);
      refs.sub.textContent = `${o.mutant.operator} · ${covLabel}`;
      refs.right.innerHTML = badgeHtml;
    });

    // Right panel: Familiar IDE Test Explorer
    if (showingCoverage && curFrame.kind === 'coverage') {
      runnerTitleEl.textContent = 'Test Explorer · Coverage Pass';
      activeChipEl.textContent = 'ActiveId = 0 (unmutated)';

      testListEl.innerHTML = activeTests
        .map((t, i) => {
          const isSpin = i === curFrame.runningIdx;
          const isDone = i < curFrame.doneCount;
          const iconHtml = isSpin
            ? '<span class="wt-icon wt-icon--spin" aria-label="Running"></span>'
            : isDone
              ? '<span class="wt-icon wt-icon--pass" aria-label="Passed">✓</span>'
              : '<span class="wt-icon wt-icon--queued" aria-label="Queued"></span>';
          const rowCls = isSpin ? 'wt-explorer__row wt-explorer__row--running' : 'wt-explorer__row';
          const subText = isSpin
            ? 'Recording covered mutant spans and baseline duration…'
            : isDone
              ? `Covers ${t.covers.join(', ')}`
              : 'Waiting for coverage pass';
          return `<div class="${rowCls}">
            ${iconHtml}
            <div class="wt-explorer__main">
              <div class="wt-explorer__title">${escapeHtml(t.name)}</div>
              <div class="wt-explorer__sub">${escapeHtml(subText)}</div>
            </div>
            <div class="wt-explorer__right">${isDone ? `${t.baselineMs} ms` : isSpin ? '…' : '—'}</div>
          </div>`;
        })
        .join('');

      runnerFootEl.className = 'wt-explorer__foot';
      runnerFootEl.innerHTML =
        curFrame.runningIdx === -1
          ? '<span>✓ Coverage map ready — starting targeted mutant sweep…</span>'
          : '<span>Running unmutated baseline to map which tests cover each mutant…</span>';
      return;
    }

    const chosen = suite.outcomes.find((o) => o.mutant.id === selectedMutantId) ?? suite.outcomes[0];
    const chosenIdx = suite.outcomes.findIndex((o) => o.mutant.id === chosen.mutant.id);
    const isChosenRunning = chosenIdx === runningMutantIdx && curFrame.kind === 'mutant-test';
    const isChosenSettled = settledSet.has(chosenIdx);

    runnerTitleEl.textContent = `Test Explorer · ${chosen.mutant.id} (${chosen.mutant.diff})`;
    activeChipEl.textContent = `ActiveId = ${chosen.mutant.numericId}`;

    testListEl.innerHTML = chosen.steps
      .map((s, sIdx) => {
        let iconHtml = '<span class="wt-icon wt-icon--queued" aria-label="Queued"></span>';
        let rowCls = 'wt-explorer__row';
        let subCls = 'wt-explorer__sub';
        let subText = 'Queued';
        let rightText = '—';

        if (!coverageKnown) {
          subText = 'Waiting for coverage pass';
        } else if (s.status === 'not-covering') {
          iconHtml = '<span class="wt-icon wt-icon--skip" aria-label="Skipped">–</span>';
          rowCls = 'wt-explorer__row wt-explorer__row--dim';
          subText = `Skipped — does not cover ${chosen.mutant.id}`;
        } else if (isChosenRunning && curFrame.kind === 'mutant-test') {
          if (sIdx < curFrame.testStepIdx || (sIdx === curFrame.testStepIdx && curFrame.phase === 'done')) {
            if (s.status === 'failed-kill') {
              iconHtml = '<span class="wt-icon wt-icon--fail" aria-label="Failed">✗</span>';
              rowCls = 'wt-explorer__row wt-explorer__row--fail';
              subCls = 'wt-explorer__sub wt-explorer__sub--fail';
              subText = s.detail;
              rightText = `${s.baselineMs} ms`;
            } else {
              iconHtml = '<span class="wt-icon wt-icon--pass" aria-label="Passed">✓</span>';
              subText = 'Passed — test did not catch this mutant';
              rightText = `${s.baselineMs} ms`;
            }
          } else if (sIdx === curFrame.testStepIdx && curFrame.phase === 'spin') {
            iconHtml = '<span class="wt-icon wt-icon--spin" aria-label="Running"></span>';
            rowCls = 'wt-explorer__row wt-explorer__row--running';
            subText = `Running with ${chosen.mutant.id} active…`;
            rightText = '…';
          } else if (
            s.status === 'short-circuited' &&
            curFrame.phase === 'done' &&
            chosen.steps[curFrame.testStepIdx]?.status === 'failed-kill'
          ) {
            iconHtml = '<span class="wt-icon wt-icon--skip" aria-label="Skipped">–</span>';
            rowCls = 'wt-explorer__row wt-explorer__row--dim';
            subText = s.detail;
          } else {
            subText = 'Queued (covers this mutant)';
          }
        } else if (isChosenSettled) {
          if (s.status === 'failed-kill') {
            iconHtml = '<span class="wt-icon wt-icon--fail" aria-label="Failed">✗</span>';
            rowCls = 'wt-explorer__row wt-explorer__row--fail';
            subCls = 'wt-explorer__sub wt-explorer__sub--fail';
            subText = s.detail;
            rightText = `${s.baselineMs} ms`;
          } else if (s.status === 'passed') {
            iconHtml = '<span class="wt-icon wt-icon--pass" aria-label="Passed">✓</span>';
            subText = 'Passed — test did not notice the bug';
            rightText = `${s.baselineMs} ms`;
          } else {
            iconHtml = '<span class="wt-icon wt-icon--skip" aria-label="Skipped">–</span>';
            rowCls = 'wt-explorer__row wt-explorer__row--dim';
            subText = s.detail;
          }
        } else {
          subText = 'Queued (covers this mutant)';
        }

        return `<div class="${rowCls}">
          ${iconHtml}
          <div class="wt-explorer__main">
            <div class="wt-explorer__title">${escapeHtml(s.testName)}</div>
            <div class="${subCls}">${escapeHtml(subText)}</div>
          </div>
          <div class="wt-explorer__right">${rightText}</div>
        </div>`;
      })
      .join('');

    // Footer verdict banner inside Test Explorer
    if (isChosenRunning) {
      runnerFootEl.className = 'wt-explorer__foot';
      runnerFootEl.innerHTML = `<span>Running covering tests against <code>${escapeHtml(chosen.mutant.diff)}</code>…</span>`;
    } else if (!isChosenSettled) {
      runnerFootEl.className = 'wt-explorer__foot';
      runnerFootEl.innerHTML = `<span>Press <strong>Replay Sweep</strong> or <strong>Step</strong> to execute tests.</span>`;
    } else if (chosen.verdict === 'killed') {
      runnerFootEl.className = 'wt-explorer__foot wt-explorer__foot--good';
      runnerFootEl.innerHTML = `
        <span>✓ KILLED by ${escapeHtml(chosen.killedBy ?? '')} — failing test caught the bug!</span>
        <button type="button" class="wt-btn wt-btn--sm" data-run-one="${escapeHtml(chosen.mutant.id)}">▶ Re-run ${escapeHtml(chosen.mutant.id)}</button>`;
    } else if (chosen.verdict === 'survived') {
      runnerFootEl.className = 'wt-explorer__foot wt-explorer__foot--bad';
      runnerFootEl.innerHTML = `
        <span>⚠ SURVIVED — every covering test passed green!</span>
        <button type="button" class="wt-btn wt-btn--sm" data-run-one="${escapeHtml(chosen.mutant.id)}">▶ Re-run ${escapeHtml(chosen.mutant.id)}</button>`;
    } else {
      runnerFootEl.className = 'wt-explorer__foot wt-explorer__foot--bad';
      runnerFootEl.innerHTML = `<span>○ NO COVERAGE — 0 tests ran this line (uncovered gap, 0 reruns spent).</span>`;
    }
  };

  const syncSelectionToFrame = () => {
    const cur = frames[frameIdx];
    if (!cur) return;
    if (cur.kind === 'mutant-test' || cur.kind === 'mutant-settled') {
      selectedMutantId = EXECUTION_MUTANTS[cur.mutantIdx]?.id ?? selectedMutantId;
    }
  };

  const scheduleNext = () => {
    if (frameIdx >= frames.length - 1) {
      stopTimer();
      return;
    }
    const cur = frames[frameIdx];
    const reduced = prefersReducedMotion();
    let delay = reduced ? 240 : 420;
    if (cur.kind === 'coverage') delay = reduced ? 160 : 280;
    else if (cur.kind === 'mutant-test' && cur.phase === 'spin') delay = reduced ? 180 : 380;
    else if (cur.kind === 'mutant-test' && cur.phase === 'done') delay = reduced ? 180 : 340;
    else if (cur.kind === 'mutant-settled') delay = reduced ? 260 : 580;

    timerId = window.setTimeout(() => {
      frameIdx += 1;
      syncSelectionToFrame();
      render();
      if (frameIdx < frames.length - 1) {
        scheduleNext();
      } else {
        stopTimer();
      }
    }, delay);
  };

  const playRun = (onlyMutantId: string | null) => {
    stopTimer();
    manualInspectDuringCoverage = false;
    singleRunMutantId = onlyMutantId;
    frames = buildFrames(onlyMutantId);
    frameIdx = 0;
    if (onlyMutantId) selectedMutantId = onlyMutantId;
    syncSelectionToFrame();
    render();
    btnPlay.textContent = '⏸ Pause';
    scheduleNext();
  };

  btnPlay.addEventListener('click', () => {
    if (timerId !== null) {
      stopTimer();
      return;
    }
    if (frameIdx >= frames.length - 1 || singleRunMutantId !== null) {
      playRun(null);
      return;
    }
    manualInspectDuringCoverage = false;
    btnPlay.textContent = '⏸ Pause';
    render();
    scheduleNext();
  });

  btnStep.addEventListener('click', () => {
    stopTimer();
    manualInspectDuringCoverage = false;
    if (singleRunMutantId !== null || frameIdx >= frames.length - 1) {
      singleRunMutantId = null;
      frames = buildFrames(null);
      frameIdx = 0;
    }
    if (frameIdx < frames.length - 1) {
      frameIdx += 1;
      syncSelectionToFrame();
    }
    render();
  });

  btnReset.addEventListener('click', () => {
    stopTimer();
    manualInspectDuringCoverage = false;
    singleRunMutantId = null;
    frames = buildFrames(null);
    frameIdx = 0;
    render();
  });

  btnExact50.addEventListener('click', () => {
    includeExact50 = !includeExact50;
    playRun('M3');
  });

  btnVal.addEventListener('click', () => {
    includeValidation = !includeValidation;
    playRun(includeValidation ? 'M6' : 'M1');
  });

  mutantListEl.addEventListener('click', (e) => {
    const row = (e.target as HTMLElement).closest<HTMLButtonElement>('[data-mutant-row]');
    if (!row?.dataset.mutantRow) return;
    // Pause playback without advancing frameIdx so inspection stays separate from completing the sweep
    stopTimer();
    selectedMutantId = row.dataset.mutantRow;
    if (frames[frameIdx]?.kind === 'coverage') {
      manualInspectDuringCoverage = true;
    }
    render();
  });

  runnerFootEl.addEventListener('click', (e) => {
    const btn = (e.target as HTMLElement).closest<HTMLButtonElement>('[data-run-one]');
    if (!btn?.dataset.runOne) return;
    playRun(btn.dataset.runOne);
  });

  // Start settled with M3 selected so the survivor is immediately visible
  frames = buildFrames(null);
  frameIdx = frames.length - 1;
  render();
}

// ============================================================================
// Chapter 4: Warm Lanes vs. Cold One-Shots Simulator
// ============================================================================

function initChapter4() {
  const btnPlay = document.getElementById('ch4-play') as HTMLButtonElement | null;
  const btnStep = document.getElementById('ch4-step') as HTMLButtonElement | null;
  const btnReset = document.getElementById('ch4-reset') as HTMLButtonElement | null;
  const laneSlider = document.getElementById('ch4-lanes-input') as HTMLInputElement | null;
  const laneValEl = document.getElementById('ch4-lanes-val');
  const modeBtns = [...document.querySelectorAll<HTMLButtonElement>('[data-ch4-mode]')];

  const wallEl = document.getElementById('ch4-wall');
  const procsEl = document.getElementById('ch4-procs');
  const testsEl = document.getElementById('ch4-tests');
  const doneEl = document.getElementById('ch4-done');
  const warmQEl = document.getElementById('ch4-warm-q');
  const coldQEl = document.getElementById('ch4-cold-q');
  const lanesEl = document.getElementById('ch4-lanes-list');
  const tickerEl = document.getElementById('ch4-ticker');
  const modeBadgeEl = document.getElementById('ch4-mode-badge');

  if (
    !btnPlay ||
    !btnStep ||
    !btnReset ||
    !laneSlider ||
    !laneValEl ||
    !wallEl ||
    !procsEl ||
    !testsEl ||
    !doneEl ||
    !warmQEl ||
    !coldQEl ||
    !lanesEl ||
    !tickerEl ||
    !modeBadgeEl
  ) {
    return;
  }

  let laneCount = 3;
  let mode: 'mutato' | 'all-cold' = 'mutato';
  let sim = createSchedulerSim({ laneCount, mode });
  let timerId: number | null = null;

  const stop = () => {
    if (timerId !== null) {
      window.clearInterval(timerId);
      timerId = null;
    }
    btnPlay.textContent = sim.done ? '↻ Replay' : '▶ Run Simulation';
  };

  const render = () => {
    laneValEl.textContent = String(laneCount);
    for (const b of modeBtns) {
      b.setAttribute('aria-pressed', String(b.dataset.ch4Mode === mode));
    }
    modeBadgeEl.className = mode === 'mutato' ? 'wt-badge wt-badge--good' : 'wt-badge wt-badge--cold';
    modeBadgeEl.textContent = mode === 'mutato' ? 'Warm + Cold' : 'All-Cold';

    wallEl.textContent = `${(sim.wallMs / 1000).toFixed(2)}s`;
    procsEl.textContent = String(sim.processStarts);
    testsEl.textContent = String(sim.testsExecuted);
    doneEl.textContent = `${sim.completed.length} / 12`;

    warmQEl.innerHTML = sim.warmQueue.length
      ? sim.warmQueue
          .map((m) => {
            const cls = m.route === 'warm-first' ? 'wt-qchip wt-qchip--warm-first' : 'wt-qchip';
            const tag = m.route === 'warm-first' ? ' · warm-first' : '';
            return `<span class="${cls}" title="${escapeHtml(m.reason)}">${escapeHtml(m.id)}${tag}</span>`;
          })
          .join('')
      : '<span class="wt-badge wt-badge--neutral">Empty</span>';

    coldQEl.innerHTML = sim.coldQueue.length
      ? sim.coldQueue
          .map((m) => {
            const tag = m.escalated ? ' · escalated' : m.coldKind === 'cctor' ? ' · .cctor' : '';
            return `<span class="wt-qchip wt-qchip--cold" title="${escapeHtml(m.reason)}">${escapeHtml(m.id)}${tag}</span>`;
          })
          .join('')
      : '<span class="wt-badge wt-badge--neutral">Empty</span>';

    const warmRows = sim.lanes.map((lane) => {
      const pct = lane.current
        ? Math.round(((lane.current.total - lane.current.remaining) / lane.current.total) * 100)
        : 0;
      const statusText = lane.current
        ? `Running ${lane.current.id} (${lane.current.coveringTests} covering tests)`
        : 'Idle — waiting for queue';
      const badge = lane.current
        ? `<span class="wt-badge wt-badge--good">WARM · ${escapeHtml(lane.current.id)}</span>`
        : '<span class="wt-badge wt-badge--neutral">IDLE</span>';
      return `<div class="wt-lane">
        <div>
          <div class="wt-lane__id">Warm Lane ${lane.id}</div>
          <div class="wt-lane__pid">persistent pid ${lane.pid} · ${lane.completedCount} done</div>
        </div>
        <div>
          <div style="font-size:13px;font-weight:700">${escapeHtml(statusText)}</div>
          <div class="wt-prog"><div class="wt-prog__fill" style="width:${pct}%"></div></div>
        </div>
        <div style="text-align:right">${badge}</div>
      </div>`;
    });

    const coldRows = sim.coldSlots.map((slot) => {
      const pct = slot.current
        ? Math.round(((slot.current.total - slot.current.remaining) / slot.current.total) * 100)
        : 0;
      const statusText = slot.current
        ? `${slot.state === 'booting' ? 'Booting fresh process for' : 'Running full suite on'} ${slot.current.id}`
        : 'Standby — spawns fresh process only when needed';
      const badge = slot.current
        ? `<span class="wt-badge wt-badge--cold">❄ COLD · ${escapeHtml(slot.current.id)}</span>`
        : '<span class="wt-badge wt-badge--neutral">STANDBY</span>';
      return `<div class="wt-lane wt-lane--cold">
        <div>
          <div class="wt-lane__id">Cold One-Shot ${sim.coldSlots.length > 1 ? slot.id : 'Bay'}</div>
          <div class="wt-lane__pid">${slot.pid ? `ephemeral pid ${slot.pid}` : 'no active process'}</div>
        </div>
        <div>
          <div style="font-size:13px;font-weight:700">${escapeHtml(statusText)}</div>
          <div class="wt-prog"><div class="wt-prog__fill wt-prog__fill--cold" style="width:${pct}%"></div></div>
        </div>
        <div style="text-align:right">${badge}</div>
      </div>`;
    });

    lanesEl.innerHTML = [...warmRows, ...coldRows].join('');

    tickerEl.innerHTML = [...sim.log]
      .reverse()
      .map((line) => `<div class="wt-ticker__line">&gt; ${escapeHtml(line)}</div>`)
      .join('');
  };

  const resetSim = () => {
    stop();
    sim = createSchedulerSim({ laneCount, mode });
    btnPlay.textContent = '▶ Run Simulation';
    render();
  };

  btnPlay.addEventListener('click', () => {
    if (timerId !== null) {
      stop();
      return;
    }
    if (sim.done) {
      sim = createSchedulerSim({ laneCount, mode });
    }
    btnPlay.textContent = '⏸ Pause';
    const interval = prefersReducedMotion() ? 220 : 320;
    timerId = window.setInterval(() => {
      sim = stepScheduler(sim);
      render();
      if (sim.done) stop();
    }, interval);
  });

  btnStep.addEventListener('click', () => {
    stop();
    if (sim.done) sim = createSchedulerSim({ laneCount, mode });
    sim = stepScheduler(sim);
    render();
  });

  btnReset.addEventListener('click', resetSim);

  laneSlider.addEventListener('input', () => {
    laneCount = Number(laneSlider.value);
    resetSim();
  });

  for (const b of modeBtns) {
    b.addEventListener('click', () => {
      const m = b.dataset.ch4Mode as 'mutato' | 'all-cold' | undefined;
      if (m) {
        mode = m;
        resetSim();
      }
    });
  }

  // Advance 2 ticks initially so users immediately see warm lanes in motion!
  sim = stepScheduler(stepScheduler(sim));
  render();
}

// ============================================================================
// Chapter 5: Policing Worker Health, Budgets & Timeouts
// ============================================================================

function renderDriftSvg(
  runs: Array<{ elapsedMs: number; predictedMs: number }>,
  visibleCount: number,
  caption?: string,
  postRecycleRuns?: Array<{ elapsedMs: number; predictedMs: number }>,
): string {
  const slice = runs.slice(0, visibleCount);
  const evalResult = evaluateDriftWindow(slice);
  const extra = postRecycleRuns ?? [];
  const totalSlots = runs.length + (extra.length > 0 ? extra.length : 0);
  const W = 680;
  const H = 204;
  const padL = 56;
  const padR = 16;
  const padT = 26;
  const padB = 34;
  const plotW = W - padL - padR;
  const plotH = H - padT - padB;
  const maxMs = 1600;

  const yOf = (ms: number) => padT + plotH - (Math.max(0, Math.min(maxMs, ms)) / maxMs) * plotH;
  const slotW = plotW / totalSlots;
  const barW = Math.max(16, Math.floor(slotW) - 8);

  const combined = [
    ...slice.map((pt, i) => ({ ...pt, index: i, fresh: false })),
    ...extra.map((pt, i) => ({ ...pt, index: slice.length + i, fresh: true })),
  ];

  const bars = combined
    .map((pt) => {
      const x = padL + pt.index * slotW + (slotW - barW) / 2;
      const y = yOf(pt.elapsedMs);
      const h = Math.max(4, padT + plotH - y);
      const isWarmup = !pt.fresh && pt.index === 0;
      const fill = pt.fresh
        ? '#2a7d36'
        : isWarmup
          ? '#9aa0ad'
          : pt.elapsedMs >= 900
            ? '#d9381e'
            : pt.elapsedMs >= 450
              ? '#e7a94e'
              : '#3fa34d';
      const label = pt.fresh ? `new` : isWarmup ? '#1*' : `#${pt.index + 1}`;
      const msLabel = pt.elapsedMs >= 1000 ? `${(pt.elapsedMs / 1000).toFixed(1)}s` : `${pt.elapsedMs}`;
      return `<g>
        <rect x="${x}" y="${y}" width="${barW}" height="${h}" rx="4" fill="${fill}" stroke="#23201c" stroke-width="1.5" />
        <text x="${x + barW / 2}" y="${H - 12}" text-anchor="middle" font-size="10.5" font-family="monospace" fill="currentColor">${label}</text>
        <text x="${x + barW / 2}" y="${Math.max(14, y - 5)}" text-anchor="middle" font-size="10" font-family="monospace" fill="currentColor">${msLabel}</text>
      </g>`;
    })
    .join('');

  const recycleDivider =
    extra.length > 0
      ? (() => {
          const rx = padL + slice.length * slotW;
          return `<g>
            <line x1="${rx}" y1="${padT - 8}" x2="${rx}" y2="${padT + plotH}" stroke="#2a7d36" stroke-dasharray="4 3" stroke-width="2" />
            <text x="${rx - 4}" y="${padT - 11}" text-anchor="end" font-size="10.5" font-family="monospace" font-weight="700" fill="#2a7d36">♻ Recycled → fresh pid 5204</text>
          </g>`;
        })()
      : '';

  const timeoutY = yOf(1500);
  const expectedY = yOf(120);
  const verdictTag =
    extra.length > 0
      ? 'Recycled pid 5102 → pid 5204 · back down to ~120 ms!'
      : evalResult.windowFull
        ? evalResult.shouldRecycle
          ? 'Verdict: Climbing steadily → Recycle worker!'
          : 'Verdict: Flat plateau → Busy CPU, keep worker'
        : `Watching recent runs (${Math.max(0, slice.length - 1)}/10 collected)`;

  return `<div style="display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap;margin-bottom:8px;font-family:var(--font-mono);font-size:12px;font-weight:700">
    <span>Lane 2 Run Duration (ms)</span>
    <span>${escapeHtml(verdictTag)}</span>
  </div>
  <svg class="wt-chart-svg" viewBox="0 0 ${W} ${H}" role="img" aria-label="Worker run duration in milliseconds across recent runs">
    <line x1="${padL}" y1="${timeoutY}" x2="${W - padR}" y2="${timeoutY}" stroke="#d9381e" stroke-dasharray="5 4" stroke-width="1.6" />
    <text x="${padL - 6}" y="${timeoutY + 4}" text-anchor="end" font-size="10" font-family="monospace" fill="#d9381e">1.5s</text>
    <line x1="${padL}" y1="${expectedY}" x2="${W - padR}" y2="${expectedY}" stroke="#2a7d36" stroke-dasharray="4 4" stroke-width="1.5" />
    <text x="${padL - 6}" y="${expectedY + 4}" text-anchor="end" font-size="10" font-family="monospace" fill="#2a7d36">120ms</text>
    <line x1="${padL}" y1="${padT + plotH}" x2="${W - padR}" y2="${padT + plotH}" stroke="currentColor" stroke-width="1.5" opacity="0.4" />
    ${recycleDivider}
    ${bars}
  </svg>
  <div style="font-size:12.5px;color:var(--muted-strong);margin-top:6px">${escapeHtml(caption ?? '* Run #1 is always ignored as cold startup warmup.')} (* Run #1 ignored as warmup)</div>`;
}

function initChapter5() {
  const tabsEl = document.getElementById('ch5-tabs');
  const playBtn = document.getElementById('ch5-play') as HTMLButtonElement | null;
  const prevBtn = document.getElementById('ch5-prev') as HTMLButtonElement | null;
  const nextBtn = document.getElementById('ch5-next') as HTMLButtonElement | null;
  const verdictEl = document.getElementById('ch5-verdict');
  const mechEl = document.getElementById('ch5-mech');
  const storyTrackEl = document.getElementById('ch5-story-track');
  const lanesEl = document.getElementById('ch5-lanes');
  const chartEl = document.getElementById('ch5-chart');
  const vsEl = document.getElementById('ch5-vs');
  const trustEl = document.getElementById('ch5-trust');

  // Budget calculator inputs
  const baseSlider = document.getElementById('ch5-calc-base') as HTMLInputElement | null;
  const countSlider = document.getElementById('ch5-calc-count') as HTMLInputElement | null;
  const ceilSlider = document.getElementById('ch5-calc-ceil') as HTMLInputElement | null;
  const baseVal = document.getElementById('ch5-calc-base-val');
  const countVal = document.getElementById('ch5-calc-count-val');
  const ceilVal = document.getElementById('ch5-calc-ceil-val');
  const calcOut = document.getElementById('ch5-calc-out');

  if (
    !tabsEl ||
    !playBtn ||
    !prevBtn ||
    !nextBtn ||
    !verdictEl ||
    !mechEl ||
    !storyTrackEl ||
    !lanesEl ||
    !chartEl ||
    !vsEl ||
    !trustEl
  ) {
    return;
  }

  let scenarioIdx = 0;
  let stepIdx = 0;
  let storyTimerId: number | null = null;
  let isPlayingStory = false;
  let mountedStoryScenarioIdx = -1;

  // Mount scenario tabs once so activating or autoplaying never strips keyboard focus
  tabsEl.innerHTML = HEALTH_SCENARIOS.map(
    (s, i) => `<button type="button" class="wt-sc-tab" role="tab" data-sc-idx="${i}" aria-selected="${i === 0}">
      <div class="wt-sc-tab__cat">${escapeHtml(s.category)} · ${escapeHtml(s.badge)}</div>
      <div class="wt-sc-tab__title">${escapeHtml(s.title)}</div>
    </button>`,
  ).join('');
  const scenarioTabBtns = [...tabsEl.querySelectorAll<HTMLButtonElement>('[data-sc-idx]')];

  let storyCardRefs: Array<{ btn: HTMLButtonElement; icon: HTMLSpanElement }> = [];

  const mountStoryCards = (idx: number) => {
    const sc = HEALTH_SCENARIOS[idx];
    storyTrackEl.innerHTML = '';
    storyCardRefs = sc.steps.map((s, i) => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'wt-story-card';
      btn.dataset.storyIdx = String(i);
      btn.setAttribute('aria-current', 'false');
      const beatLabel = 'beat' in s && typeof s.beat === 'string' ? s.beat : `Step ${i + 1}`;
      btn.innerHTML = `
        <div class="wt-story-card__head">
          <span class="wt-story-card__beat">${escapeHtml(beatLabel)}</span>
          <span class="wt-icon wt-icon--queued" aria-label="Upcoming"></span>
        </div>
        <div class="wt-story-card__title">${escapeHtml(s.title)}</div>
        <div class="wt-story-card__body">${escapeHtml(s.narration)}</div>`;
      const icon = btn.querySelector<HTMLSpanElement>('.wt-icon')!;
      storyTrackEl.appendChild(btn);
      return { btn, icon };
    });
    mountedStoryScenarioIdx = idx;
  };

  const stopStory = () => {
    isPlayingStory = false;
    if (storyTimerId !== null) {
      window.clearTimeout(storyTimerId);
      storyTimerId = null;
    }
    const max = HEALTH_SCENARIOS[scenarioIdx].steps.length - 1;
    playBtn.textContent = stepIdx >= max ? '↻ Replay Story' : '▶ Play Story';
  };

  const renderScenario = () => {
    const sc = HEALTH_SCENARIOS[scenarioIdx];
    const step = sc.steps[stepIdx];
    const isLast = stepIdx >= sc.steps.length - 1;

    scenarioTabBtns.forEach((tab, i) => {
      tab.setAttribute('aria-selected', String(i === scenarioIdx));
    });

    prevBtn.disabled = stepIdx === 0;
    nextBtn.disabled = isLast;
    playBtn.textContent = isPlayingStory
      ? '⏸ Pause'
      : isLast
        ? '↻ Replay Story'
        : '▶ Play Story';

    const toneCls =
      sc.verdictBadge.tone === 'good'
        ? 'wt-badge wt-badge--good'
        : sc.verdictBadge.tone === 'warn'
          ? 'wt-badge wt-badge--warn'
          : 'wt-badge wt-badge--cold';
    verdictEl.className = toneCls;
    verdictEl.textContent = sc.verdictBadge.label;
    mechEl.textContent = sc.mechanism;

    // Connected 3-act visual storyboard: keep story cards mounted per scenario and update in place
    if (mountedStoryScenarioIdx !== scenarioIdx) {
      mountStoryCards(scenarioIdx);
    }
    storyCardRefs.forEach(({ btn, icon }, i) => {
      const isActive = i === stepIdx;
      const isSeen = i < stepIdx;
      btn.className = [
        'wt-story-card',
        isActive ? 'wt-story-card--active' : '',
        isSeen ? 'wt-story-card--seen' : '',
      ]
        .filter(Boolean)
        .join(' ');
      btn.setAttribute('aria-current', isActive ? 'step' : 'false');
      if (isActive && isPlayingStory) {
        icon.className = 'wt-icon wt-icon--spin';
        icon.textContent = '';
        icon.setAttribute('aria-label', 'Playing');
      } else if (isActive) {
        icon.className = 'wt-icon wt-icon--pass';
        icon.textContent = '●';
        icon.setAttribute('aria-label', 'Current');
      } else if (isSeen) {
        icon.className = 'wt-icon wt-icon--pass';
        icon.textContent = '✓';
        icon.setAttribute('aria-label', 'Completed');
      } else {
        icon.className = 'wt-icon wt-icon--queued';
        icon.textContent = '';
        icon.setAttribute('aria-label', 'Upcoming');
      }
    });

    lanesEl.innerHTML = step.lanes
      .map((lane) => {
        const pct = Math.min(100, Math.round((lane.elapsedMs / lane.budgetMs) * 100));
        const laneCls =
          lane.status === 'healthy' || lane.status === 'idle' || lane.status === 'survived'
            ? 'wt-lane'
            : `wt-lane wt-lane--${lane.status}`;
        const fillCls =
          lane.status === 'spin' || lane.status === 'dirty'
            ? 'wt-prog__fill wt-prog__fill--bad'
            : lane.status === 'warning' || lane.status === 'held' || lane.status === 'requeued'
              ? 'wt-prog__fill wt-prog__fill--warn'
              : 'wt-prog__fill';
        const extra =
          'cores' in lane && typeof lane.cores === 'number'
            ? ` · ${lane.cores.toFixed(1)} cores · ${lane.ticks} ticks`
            : '';
        const badgeCls =
          lane.status === 'killed' || lane.status === 'recycled'
            ? 'wt-badge wt-badge--good'
            : lane.status === 'spin' || lane.status === 'dirty'
              ? 'wt-badge wt-badge--bad'
              : lane.status === 'warning' || lane.status === 'held' || lane.status === 'requeued' || lane.status === 'survived'
                ? 'wt-badge wt-badge--warn'
                : 'wt-badge wt-badge--neutral';

        return `<div class="${laneCls}">
          <div>
            <div class="wt-lane__id">Lane ${lane.id} · ${escapeHtml(lane.mutant)}</div>
            <div class="wt-lane__pid">${lane.pid ? `pid ${lane.pid}` : 'parked'}${escapeHtml(extra)}</div>
          </div>
          <div>
            <div style="font-size:13px;font-weight:700">${escapeHtml(lane.note)}</div>
            <div class="wt-prog"><div class="${fillCls}" style="width:${pct}%"></div></div>
          </div>
          <div style="text-align:right">
            <span class="${badgeCls}">${lane.elapsedMs} / ${lane.budgetMs} ms</span>
          </div>
        </div>`;
      })
      .join('');

    if (sc.chartKind === 'drift' && sc.driftRuns) {
      chartEl.hidden = false;
      const vis = 'driftVisibleCount' in step && typeof step.driftVisibleCount === 'number' ? step.driftVisibleCount : sc.driftRuns.length;
      const caption = 'chartCaption' in sc && typeof sc.chartCaption === 'string' ? sc.chartCaption : undefined;
      const showFresh = 'showPostRecycle' in step && step.showPostRecycle === true;
      const postRuns =
        showFresh && 'postRecycleRuns' in sc && Array.isArray(sc.postRecycleRuns) ? sc.postRecycleRuns : undefined;
      chartEl.innerHTML = renderDriftSvg(sc.driftRuns, vis, caption, postRuns);
    } else {
      chartEl.hidden = true;
      chartEl.innerHTML = '';
    }

    vsEl.innerHTML = `
      <div class="wt-vs-card wt-vs-card--naive">
        <div class="wt-vs-card__label">✗ What a naive runner does</div>
        <div>${escapeHtml(sc.naiveOutcome)}</div>
      </div>
      <div class="wt-vs-card wt-vs-card--mutato">
        <div class="wt-vs-card__label">✓ What Mutato does</div>
        <div>${escapeHtml(sc.mutatoOutcome)}</div>
      </div>`;

    if (sc.trustNote) {
      trustEl.hidden = false;
      trustEl.textContent = sc.trustNote;
    } else {
      trustEl.hidden = true;
    }
  };

  const playStoryFrom = (startAt: number) => {
    stopStory();
    stepIdx = startAt;
    isPlayingStory = true;
    renderScenario();

    const advance = () => {
      const max = HEALTH_SCENARIOS[scenarioIdx].steps.length - 1;
      if (stepIdx >= max) {
        stopStory();
        renderScenario();
        return;
      }
      const delay = prefersReducedMotion() ? 900 : 1850;
      storyTimerId = window.setTimeout(() => {
        stepIdx += 1;
        renderScenario();
        advance();
      }, delay);
    };

    advance();
  };

  tabsEl.addEventListener('click', (e) => {
    const tab = (e.target as HTMLElement).closest<HTMLButtonElement>('[data-sc-idx]');
    if (!tab) return;
    scenarioIdx = Number(tab.dataset.scIdx);
    playStoryFrom(0);
  });

  storyTrackEl.addEventListener('click', (e) => {
    const card = (e.target as HTMLElement).closest<HTMLButtonElement>('[data-story-idx]');
    if (!card) return;
    stopStory();
    stepIdx = Number(card.dataset.storyIdx);
    renderScenario();
  });

  playBtn.addEventListener('click', () => {
    if (isPlayingStory) {
      stopStory();
      renderScenario();
      return;
    }
    const max = HEALTH_SCENARIOS[scenarioIdx].steps.length - 1;
    playStoryFrom(stepIdx >= max ? 0 : stepIdx);
  });

  prevBtn.addEventListener('click', () => {
    stopStory();
    if (stepIdx > 0) {
      stepIdx -= 1;
      renderScenario();
    }
  });

  nextBtn.addEventListener('click', () => {
    stopStory();
    const max = HEALTH_SCENARIOS[scenarioIdx].steps.length - 1;
    if (stepIdx < max) {
      stepIdx += 1;
      renderScenario();
    }
  });

  // Live SweepBudget calculator
  const renderCalc = () => {
    if (!baseSlider || !countSlider || !ceilSlider || !baseVal || !countVal || !ceilVal || !calcOut) return;
    const sumBaselinesMs = Number(baseSlider.value);
    const testCount = Number(countSlider.value);
    const timeoutSec = Number(ceilSlider.value);
    const res = computeMutantBudget({ sumBaselinesMs, testCount, perTestDispatchMs: 12, timeoutSec });

    baseVal.textContent = `${sumBaselinesMs} ms`;
    countVal.textContent = `${testCount} tests`;
    ceilVal.textContent = `${timeoutSec} s`;

    const clampNote =
      res.clampedBy === 'floor'
        ? 'minimum 1.5s floor'
        : res.clampedBy === 'min-headroom'
          ? `raised above --timeout (${timeoutSec}s) to keep 2× headroom`
          : res.clampedBy === 'ceiling'
            ? `capped at --timeout (${timeoutSec}s)`
            : '4× expected time';

    calcOut.innerHTML = `
      <span>Expected normal run: <strong>${res.predictedMs} ms</strong> (${sumBaselinesMs} ms tests + ${testCount}×12 ms runner overhead)</span>
      <span>Timeout limit: <strong style="color:#6fd07d">${(res.budgetMs / 1000).toFixed(2)}s</strong> (${escapeHtml(clampNote)})</span>
    `;
  };

  baseSlider?.addEventListener('input', renderCalc);
  countSlider?.addEventListener('input', renderCalc);
  ceilSlider?.addEventListener('input', renderCalc);

  renderScenario();
  renderCalc();
}

// ============================================================================
// Chapter 6: Full Run Pipeline Blueprint
// ============================================================================

function initChapter6() {
  const nodesEl = document.getElementById('ch6-nodes');
  const detailEl = document.getElementById('ch6-detail');
  const stageBadgeEl = document.getElementById('ch6-stage-badge');
  const prevBtn = document.getElementById('ch6-prev') as HTMLButtonElement | null;
  const nextBtn = document.getElementById('ch6-next') as HTMLButtonElement | null;
  if (!nodesEl || !detailEl || !stageBadgeEl || !prevBtn || !nextBtn) return;

  let activeIdx = 0;

  // Mount pipeline stage buttons once and update aria-selected in place to preserve focus
  nodesEl.innerHTML = PIPELINE_STAGES.map(
    (s, i) => `<button type="button" class="wt-pipe-node" role="tab" data-pipe-idx="${i}" aria-selected="${i === 0}">
      <span class="wt-pipe-node__num">STAGE ${escapeHtml(s.step)}</span>
      <span class="wt-pipe-node__name">${escapeHtml(s.name)}</span>
    </button>`,
  ).join('');
  const pipeBtns = [...nodesEl.querySelectorAll<HTMLButtonElement>('[data-pipe-idx]')];

  const render = () => {
    const stage = PIPELINE_STAGES[activeIdx];
    stageBadgeEl.textContent = `Stage ${stage.step} of ${PIPELINE_STAGES.length}`;
    prevBtn.disabled = activeIdx === 0;
    nextBtn.disabled = activeIdx === PIPELINE_STAGES.length - 1;

    pipeBtns.forEach((btn, i) => {
      btn.setAttribute('aria-selected', String(i === activeIdx));
    });

    detailEl.innerHTML = `
      <h3>${escapeHtml(stage.name)} — ${escapeHtml(stage.short)}</h3>
      <p style="margin:0">${escapeHtml(stage.summary)}</p>
      <div class="wt-pipe-meta">
        <div class="wt-pipe-kv"><div class="wt-pipe-kv__k">Inputs</div><div>${escapeHtml(stage.inputs)}</div></div>
        <div class="wt-pipe-kv"><div class="wt-pipe-kv__k">Outputs</div><div>${escapeHtml(stage.outputs)}</div></div>
        <div class="wt-pipe-kv"><div class="wt-pipe-kv__k">Engine Invariant</div><div>${escapeHtml(stage.invariant)}</div></div>
      </div>
    `;
  };

  nodesEl.addEventListener('click', (e) => {
    const btn = (e.target as HTMLElement).closest<HTMLButtonElement>('[data-pipe-idx]');
    if (!btn) return;
    activeIdx = Number(btn.dataset.pipeIdx);
    render();
  });

  prevBtn.addEventListener('click', () => {
    if (activeIdx > 0) {
      activeIdx -= 1;
      render();
    }
  });

  nextBtn.addEventListener('click', () => {
    if (activeIdx < PIPELINE_STAGES.length - 1) {
      activeIdx += 1;
      render();
    }
  });

  render();
}

// Boot all chapters once DOM is ready
export function initWalkthrough() {
  initChapterRail();
  initChapter1();
  initChapter2();
  initChapter3();
  initChapter4();
  initChapter5();
  initChapter6();
}

if (typeof document !== 'undefined') {
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', initWalkthrough);
  } else {
    initWalkthrough();
  }
}

// Browser controller for the Mutato WASM Playground (/playground/).
// Wires CodeMirror 6 (with interactive in-code mutant replacement preview and inline diff drawer),
// the .NET 10 WASM worker, mutant/rewritten views, options drawer, and Expected vs. Got triage links.

import { defaultKeymap, history as editorHistory, historyKeymap, indentWithTab } from '@codemirror/commands';
import { bracketMatching, HighlightStyle, indentOnInput, syntaxHighlighting } from '@codemirror/language';
import { EditorState, StateEffect, StateField } from '@codemirror/state';
import {
  Decoration,
  type DecorationSet,
  EditorView,
  highlightActiveLine,
  highlightActiveLineGutter,
  keymap,
  lineNumbers,
  WidgetType,
} from '@codemirror/view';
import { tags } from '@lezer/highlight';
import { csharpLanguage, renderRewrittenCSharpHtml } from './csharp-highlight';
import {
  buildGitHubIssueUrl,
  decodePlaygroundHash,
  DEFAULT_OPTIONS,
  encodePlaygroundHash,
  formatOptionFlags,
  formatTriageMarkdown,
  normalizeOptions,
  PRESETS,
  type PlaygroundOptions,
} from './playground-state.mjs';

interface OperatorInfo {
  name: string;
  description: string;
}

interface PlaygroundInfo {
  version: string;
  referenceCount: number;
  gatedOperators: OperatorInfo[];
}

interface DiagnosticItem {
  id: string;
  severity: 'error' | 'warning';
  message: string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
}

interface MutantItem {
  id: number;
  declaringType: string;
  methodName: string;
  category: string;
  symbol: string;
  replacement: string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  lineText: string;
  data: boolean;
  staticInit: boolean;
  idiom: string | null;
  lazyInit: boolean;
}

interface RecoveryLoss {
  reason: string;
  dropped: number;
  reverted: boolean;
  diagnostic: string;
}

interface RecoveryExclusion {
  reason: string;
  kind: string;
  count: number;
}

interface MutateResponse {
  mutatoVersion: string;
  elapsedMs: number;
  hasCompileErrors: boolean;
  diagnostics: DiagnosticItem[];
  mutants: MutantItem[];
  rewrittenCode: string;
  wasRewritten: boolean;
  recovery: {
    collected: number;
    kept: number;
    backstopDropped: number;
    losses: RecoveryLoss[];
    excluded: RecoveryExclusion[];
  };
  log: string[];
}

interface WidgetCallbacks {
  onSelect: (id: number) => void;
  onCycle: (spanMutants: MutantItem[], currentId: number) => void;
  onInspect: (id: number) => void;
  onClear: () => void;
}

interface DecorationPayload {
  code: string;
  mutants: MutantItem[];
  diagnostics: DiagnosticItem[];
  selectedMutantId: number | null;
  hoveredMutantId: number | null;
  callbacks: WidgetCallbacks;
}

const setDecorationsEffect = StateEffect.define<DecorationPayload>();

function clampOffset(doc: EditorState['doc'], line: number, col: number): number {
  const safeLine = Math.max(1, Math.min(line, doc.lines));
  const lineInfo = doc.line(safeLine);
  const safeCol = Math.max(0, Math.min(col - 1, lineInfo.length));
  return lineInfo.from + safeCol;
}

function sameSpan(a: MutantItem, b: MutantItem): boolean {
  return (
    a.startLine === b.startLine &&
    a.startColumn === b.startColumn &&
    a.endLine === b.endLine &&
    a.endColumn === b.endColumn
  );
}

/** Sort mutants covering a point innermost-span-first (matching mutato --gui's code view). */
function compareInnermost(a: MutantItem, b: MutantItem): number {
  const lineSpanA = a.endLine - a.startLine;
  const lineSpanB = b.endLine - b.startLine;
  if (lineSpanA !== lineSpanB) return lineSpanA - lineSpanB;

  const colSpanA = a.startLine === a.endLine ? a.endColumn - a.startColumn : 100000;
  const colSpanB = b.startLine === b.endLine ? b.endColumn - b.startColumn : 100000;
  if (colSpanA !== colSpanB) return colSpanA - colSpanB;

  if (a.startLine !== b.startLine) return b.startLine - a.startLine;
  if (a.startColumn !== b.startColumn) return b.startColumn - a.startColumn;
  return a.id - b.id;
}

function escapeHtml(s: string): string {
  return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

function extractSourceSlice(code: string, m: MutantItem): string {
  const lines = code.replace(/\r\n/g, '\n').split('\n');
  if (m.startLine < 1 || m.startLine > lines.length) return m.symbol ?? '';
  if (m.startLine === m.endLine) {
    const line = lines[m.startLine - 1];
    const startIdx = Math.max(0, m.startColumn - 1);
    const endIdx = Math.min(line.length, m.endColumn - 1);
    return endIdx > startIdx ? line.slice(startIdx, endIdx) : m.symbol ?? '';
  }
  const endLine = Math.min(lines.length, m.endLine);
  const parts: string[] = [];
  for (let ln = m.startLine; ln <= endLine; ln++) {
    const text = lines[ln - 1];
    if (ln === m.startLine) parts.push(text.slice(Math.max(0, m.startColumn - 1)));
    else if (ln === endLine) parts.push(text.slice(0, Math.max(0, m.endColumn - 1)));
    else parts.push(text);
  }
  return parts.join('\n').trim();
}

/** Splits a single-line mutant's source line into trimmed prefix, mutated span, and suffix. */
function splitLineParts(m: MutantItem, code: string): { before: string; original: string; after: string } {
  const line = m.lineText ?? '';
  if (m.startLine === m.endLine && m.startColumn > 0 && m.endColumn > m.startColumn && line.length > 0) {
    const startIdx = Math.max(0, m.startColumn - 1);
    const endIdx = Math.min(line.length, m.endColumn - 1);
    if (endIdx > startIdx) {
      const leadingTrim = line.length - line.trimStart().length;
      return {
        before: line.slice(Math.min(leadingTrim, startIdx), startIdx),
        original: line.slice(startIdx, endIdx),
        after: line.slice(endIdx),
      };
    }
  }
  const orig = extractSourceSlice(code, m);
  const compactOrig = orig.length > 96 ? `${orig.slice(0, 93)}…` : orig;
  return { before: '', original: compactOrig, after: '' };
}

/** Renders clean two-line `-` / `+` diff rows with red/green highlights and NO strikethrough. */
function renderMutantDiffHtml(code: string, m: MutantItem): string {
  const { before, original, after } = splitLineParts(m, code);
  const rep = m.replacement ?? '';
  const isRemoval = rep === '';
  const compactRep = rep.length > 96 ? `${rep.slice(0, 93)}…` : rep;
  const shownRep = isRemoval ? '/* removed */' : compactRep;

  const minusLine =
    `<div class="diff-line diff-line--del">` +
      `<span class="diff-sign" aria-hidden="true">-</span>` +
      `<code>` +
        `<span class="diff-ctx">${escapeHtml(before)}</span>` +
        `<span class="diff-del">${escapeHtml(original)}</span>` +
        `<span class="diff-ctx">${escapeHtml(after)}</span>` +
      `</code>` +
    `</div>`;

  const plusLine =
    `<div class="diff-line diff-line--ins">` +
      `<span class="diff-sign" aria-hidden="true">+</span>` +
      `<code>` +
        `<span class="diff-ctx">${escapeHtml(before)}</span>` +
        `<span class="diff-ins${isRemoval ? ' diff-ins--removed' : ''}">${escapeHtml(shownRep)}</span>` +
        `<span class="diff-ctx">${escapeHtml(after)}</span>` +
      `</code>` +
    `</div>`;

  return minusLine + plusLine;
}

/**
 * Inline widget that temporarily displays the selected mutant's replacement text right inside
 * the source code (without mutating the underlying editable document text).
 */
class MutantPreviewWidget extends WidgetType {
  constructor(
    readonly mutant: MutantItem,
    readonly spanMutants: MutantItem[],
    readonly callbacks: WidgetCallbacks,
  ) {
    super();
  }

  eq(other: MutantPreviewWidget): boolean {
    return (
      other.mutant.id === this.mutant.id &&
      other.mutant.replacement === this.mutant.replacement &&
      other.spanMutants.length === this.spanMutants.length
    );
  }

  toDOM(): HTMLElement {
    const span = document.createElement('span');
    const isRemoval = this.mutant.replacement === '';
    span.className = `cm-mutant-preview${isRemoval ? ' cm-mutant-preview--removed' : ''}`;
    span.textContent = isRemoval ? '/* removed */' : this.mutant.replacement;
    span.title =
      this.spanMutants.length > 1
        ? `Previewing #${this.mutant.id} (${this.mutant.symbol}) — click to cycle ${this.spanMutants.length} mutants on this span`
        : `Previewing #${this.mutant.id} (${this.mutant.symbol})`;
    span.addEventListener('mousedown', (e) => {
      e.preventDefault();
      e.stopPropagation();
    });
    span.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      if (this.spanMutants.length > 1) {
        this.callbacks.onCycle(this.spanMutants, this.mutant.id);
      }
    });
    return span;
  }

  ignoreEvent(): boolean {
    return true;
  }
}

/**
 * Block widget rendered directly beneath the selected mutant's source line (like mutato --gui
 * and the HTML report): shows the original line (red highlight, no strikethrough) followed by
 * every replacement targeting that span so users can click between them live.
 */
class MutantDiffBlockWidget extends WidgetType {
  constructor(
    readonly code: string,
    readonly selected: MutantItem,
    readonly spanMutants: MutantItem[],
    readonly callbacks: WidgetCallbacks,
  ) {
    super();
  }

  eq(other: MutantDiffBlockWidget): boolean {
    return (
      other.selected.id === this.selected.id &&
      other.code === this.code &&
      other.spanMutants.length === this.spanMutants.length &&
      other.spanMutants.every((m, idx) => m.id === this.spanMutants[idx]?.id)
    );
  }

  toDOM(): HTMLElement {
    const box = document.createElement('div');
    box.className = 'cm-inline-diff';
    box.setAttribute('role', 'region');
    box.setAttribute('aria-label', `Mutations at line ${this.selected.startLine}`);

    box.addEventListener('mousedown', (e) => {
      e.stopPropagation();
    });

    const head = document.createElement('div');
    head.className = 'cm-inline-diff__head';

    const title = document.createElement('span');
    title.className = 'cm-inline-diff__title';
    const countLabel =
      this.spanMutants.length > 1
        ? `${this.spanMutants.length} mutants on this span`
        : `1 mutant on this span`;
    title.innerHTML =
      `<strong>Previewing #${this.selected.id}</strong> · ${escapeHtml(countLabel)}`;

    const actions = document.createElement('div');
    actions.className = 'cm-inline-diff__actions';

    const inspectBtn = document.createElement('button');
    inspectBtn.type = 'button';
    inspectBtn.className = 'cm-inline-diff__btn';
    inspectBtn.textContent = 'Inspect C# →';
    inspectBtn.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      this.callbacks.onInspect(this.selected.id);
    });

    const resetBtn = document.createElement('button');
    resetBtn.type = 'button';
    resetBtn.className = 'cm-inline-diff__btn';
    resetBtn.textContent = 'Reset (Esc)';
    resetBtn.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      this.callbacks.onClear();
    });

    actions.append(inspectBtn, resetBtn);
    head.append(title, actions);
    box.appendChild(head);

    const { before, original, after } = splitLineParts(this.selected, this.code);

    // Original line row (red highlight, NO strikethrough)
    const origRow = document.createElement('div');
    origRow.className = 'cm-inline-diff__row cm-inline-diff__row--orig';
    origRow.innerHTML =
      `<span class="diff-sign" aria-hidden="true">-</span>` +
      `<code class="cm-inline-diff__code">` +
        `<span class="diff-ctx">${escapeHtml(before)}</span>` +
        `<span class="diff-del">${escapeHtml(original)}</span>` +
        `<span class="diff-ctx">${escapeHtml(after)}</span>` +
      `</code>` +
      `<span class="cm-inline-diff__meta">original</span>`;
    box.appendChild(origRow);

    // Clickable replacement rows for every mutant on this span
    for (const m of this.spanMutants) {
      const isActive = m.id === this.selected.id;
      const isRemoval = m.replacement === '';
      const compactRep = m.replacement.length > 96 ? `${m.replacement.slice(0, 93)}…` : m.replacement;
      const shownRep = isRemoval ? '/* removed */' : compactRep;

      const row = document.createElement('button');
      row.type = 'button';
      row.className = `cm-inline-diff__row cm-inline-diff__row--rep${isActive ? ' cm-inline-diff__row--active' : ''}`;
      row.setAttribute('aria-pressed', String(isActive));
      row.innerHTML =
        `<span class="diff-sign" aria-hidden="true">+</span>` +
        `<code class="cm-inline-diff__code">` +
          `<span class="diff-ctx">${escapeHtml(before)}</span>` +
          `<span class="diff-ins${isRemoval ? ' diff-ins--removed' : ''}">${escapeHtml(shownRep)}</span>` +
          `<span class="diff-ctx">${escapeHtml(after)}</span>` +
        `</code>` +
        `<span class="cm-inline-diff__meta">#${m.id} · ${escapeHtml(m.category)} · ${escapeHtml(m.symbol)}</span>`;
      row.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        this.callbacks.onSelect(m.id);
      });
      box.appendChild(row);
    }

    return box;
  }

  ignoreEvent(): boolean {
    return true;
  }
}

function buildDecorations(doc: EditorState['doc'], payload: DecorationPayload): DecorationSet {
  const ranges: Array<ReturnType<Decoration['range']>> = [];

  const selected =
    payload.selectedMutantId !== null
      ? payload.mutants.find((m) => m.id === payload.selectedMutantId) ?? null
      : null;

  let selFrom = -1;
  let selTo = -1;

  if (selected) {
    selFrom = clampOffset(doc, selected.startLine, selected.startColumn);
    selTo = Math.max(selFrom, clampOffset(doc, selected.endLine, selected.endColumn));
    const spanMutants = payload.mutants.filter((m) => sameSpan(m, selected));

    if (selTo > selFrom) {
      ranges.push(
        Decoration.replace({
          widget: new MutantPreviewWidget(selected, spanMutants, payload.callbacks),
        }).range(selFrom, selTo),
      );
    }

    const blockLine = Math.max(1, Math.min(selected.endLine, doc.lines));
    const blockPos = doc.line(blockLine).to;
    ranges.push(
      Decoration.widget({
        widget: new MutantDiffBlockWidget(payload.code, selected, spanMutants, payload.callbacks),
        block: true,
        side: 1,
      }).range(blockPos),
    );
  }

  for (const m of payload.mutants) {
    const from = clampOffset(doc, m.startLine, m.startColumn);
    const to = Math.max(from, clampOffset(doc, m.endLine, m.endColumn));
    if (to <= from) continue;
    // Skip marks that overlap the active inline replacement widget.
    if (selFrom >= 0 && from < selTo && to > selFrom) continue;

    const isHovered = payload.hoveredMutantId === m.id;
    ranges.push(
      Decoration.mark({
        class: isHovered ? 'cm-mutant-span cm-mutant-span--hover' : 'cm-mutant-span',
        attributes: { title: `#${m.id} ${m.category} (${m.symbol}) — click to preview` },
      }).range(from, to),
    );
  }

  for (const d of payload.diagnostics) {
    if (d.startLine <= 0) continue;
    const from = clampOffset(doc, d.startLine, d.startColumn);
    let to = clampOffset(doc, d.endLine, d.endColumn);
    if (to <= from) {
      const lineInfo = doc.line(Math.max(1, Math.min(d.startLine, doc.lines)));
      to = Math.min(lineInfo.to, from + 1);
    }
    if (to <= from) continue;
    if (selFrom >= 0 && from < selTo && to > selFrom) continue;
    ranges.push(
      Decoration.mark({
        class: d.severity === 'error' ? 'cm-diag-error' : 'cm-diag-warning',
        attributes: { title: `${d.id}: ${d.message}` },
      }).range(from, to),
    );
  }

  return Decoration.set(ranges, true);
}

const overlayField = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update(value, tr) {
    for (const effect of tr.effects) {
      if (effect.is(setDecorationsEffect)) {
        return buildDecorations(tr.state.doc, effect.value);
      }
    }
    return tr.docChanged ? Decoration.none : value;
  },
  provide: (f) => EditorView.decorations.from(f),
});

const mutatoHighlightStyle = HighlightStyle.define([
  { tag: tags.keyword, color: 'var(--tok-kw)', fontWeight: '600' },
  { tag: tags.atom, color: 'var(--tok-atom)', fontWeight: '600' },
  { tag: tags.typeName, color: 'var(--tok-type)' },
  { tag: tags.string, color: 'var(--tok-str)' },
  { tag: tags.number, color: 'var(--tok-num)' },
  { tag: tags.comment, color: 'var(--tok-com)', fontStyle: 'italic' },
  { tag: tags.meta, color: 'var(--tok-meta)' },
  { tag: tags.operator, color: 'var(--tok-op)' },
  { tag: tags.special(tags.variableName), color: 'var(--tok-mutato)', fontWeight: '600' },
]);

/**
 * Shortens `global::Mutato.MutantContext.` to `MutantContext.` with a top-of-file alias for readability,
 * unless the user's snippet already contains a `MutantContext` identifier (clash detection).
 */
function formatReadableRewritten(rewritten: string, originalCode: string, useAlias: boolean): string {
  const fullPrefix = 'global::Mutato.MutantContext.';
  if (!useAlias || !rewritten.includes(fullPrefix)) return rewritten;
  if (/\bMutantContext\b/.test(originalCode)) return rewritten;
  return `using MutantContext = global::Mutato.MutantContext;\n\n${rewritten.replaceAll(fullPrefix, 'MutantContext.')}`;
}

export async function mountPlayground() {
  const root = document.getElementById('pg-root');
  if (!root) return;

  // DOM references
  const statusPill = document.getElementById('pg-status') as HTMLElement;
  const statusText = document.getElementById('pg-status-text') as HTMLElement;
  const presetSelect = document.getElementById('pg-preset') as HTMLSelectElement;
  const optionsBtn = document.getElementById('pg-options-btn') as HTMLButtonElement;
  const optionsBadge = document.getElementById('pg-options-badge') as HTMLElement;
  const optionsDrawer = document.getElementById('pg-options-drawer') as HTMLElement;
  const gatedListEl = document.getElementById('pg-gated-list') as HTMLElement;
  const ignoreInput = document.getElementById('pg-ignore-methods') as HTMLInputElement;
  const resetOptionsBtn = document.getElementById('pg-reset-options') as HTMLButtonElement;

  const triageBtn = document.getElementById('pg-triage-btn') as HTMLButtonElement;
  const triagePanel = document.getElementById('pg-triage-panel') as HTMLElement;
  const triageTitleInput = document.getElementById('pg-triage-title') as HTMLInputElement;
  const triageExpectedInput = document.getElementById('pg-triage-expected') as HTMLTextAreaElement;
  const triageActualEl = document.getElementById('pg-triage-actual') as HTMLElement;
  const triageCopyLinkBtn = document.getElementById('pg-triage-copy-link') as HTMLButtonElement;
  const triageCopyMdBtn = document.getElementById('pg-triage-copy-md') as HTMLButtonElement;
  const triageIssueBtn = document.getElementById('pg-triage-issue-btn') as HTMLAnchorElement;
  const triageCloseBtn = document.getElementById('pg-triage-close') as HTMLButtonElement;

  const shareBtn = document.getElementById('pg-share-btn') as HTMLButtonElement;
  const copyCodeBtn = document.getElementById('pg-copy-code') as HTMLButtonElement;
  const editorHost = document.getElementById('pg-editor') as HTMLElement;
  const diagTray = document.getElementById('pg-diagnostics') as HTMLElement;
  const editorMeta = document.getElementById('pg-editor-meta') as HTMLElement;

  const tabMutants = document.getElementById('pg-tab-mutants') as HTMLButtonElement;
  const tabRewritten = document.getElementById('pg-tab-rewritten') as HTMLButtonElement;
  const tabMutantsCount = document.getElementById('pg-tab-mutants-count') as HTMLElement;

  const paneMutants = document.getElementById('pg-pane-mutants') as HTMLElement;
  const paneRewritten = document.getElementById('pg-pane-rewritten') as HTMLElement;

  const filterBar = document.getElementById('pg-category-filters') as HTMLElement;
  const noticesEl = document.getElementById('pg-notices') as HTMLElement;
  const mutantListEl = document.getElementById('pg-mutant-list') as HTMLElement;

  const rewrittenControls = document.getElementById('pg-rewritten-controls') as HTMLElement;
  const aliasContextCheck = document.getElementById('pg-alias-context') as HTMLInputElement;
  const copyRewrittenBtn = document.getElementById('pg-copy-rewritten') as HTMLButtonElement;
  const rewrittenBanner = document.getElementById('pg-rewritten-banner') as HTMLElement;
  const rewrittenCodeEl = document.getElementById('pg-rewritten-code') as HTMLElement;

  const coreOptInputs: Record<string, HTMLInputElement> = {
    backstop: document.getElementById('opt-backstop') as HTMLInputElement,
    guards: document.getElementById('opt-guards') as HTMLInputElement,
    awaitGuard: document.getElementById('opt-await-guard') as HTMLInputElement,
    typeInitBrackets: document.getElementById('opt-type-init-brackets') as HTMLInputElement,
    nullable: document.getElementById('opt-nullable') as HTMLInputElement,
    numericLiterals: document.getElementById('opt-numeric-literals') as HTMLInputElement,
    dataDetail: document.getElementById('opt-data-detail') as HTMLInputElement,
  };

  for (const preset of PRESETS) {
    const opt = document.createElement('option');
    opt.value = preset.id;
    opt.textContent = preset.label;
    presetSelect.appendChild(opt);
  }
  const customOpt = document.createElement('option');
  customOpt.value = '__custom__';
  customOpt.textContent = 'Custom snippet';
  presetSelect.appendChild(customOpt);

  // Restore state from URL hash or default preset
  const decoded = await decodePlaygroundHash(window.location.hash);
  let code = decoded ? decoded.code : PRESETS[0].code;
  let options: PlaygroundOptions = decoded ? normalizeOptions(decoded.options) : normalizeOptions(DEFAULT_OPTIONS);
  let activeView: 'mutants' | 'rewritten' = decoded ? decoded.view : 'mutants';
  let expectedNote = decoded ? decoded.expected : '';
  let issueTitle = decoded ? decoded.title : '';
  let selectedMutantId: number | null = decoded ? decoded.selectedMutantId : null;
  let hoveredMutantId: number | null = null;
  let aliasMutantContext = true;
  let activeCategory = 'ALL';
  let triageOpen = Boolean(decoded && (decoded.expected.trim().length > 0 || decoded.title.trim().length > 0));

  let wasmInfo: PlaygroundInfo | null = null;
  let lastResult: MutateResponse | null = null;
  let inputRevision = 0;
  let lastResultRevision = -1;
  let requestSeq = 0;
  let latestCompletedSeq = 0;
  const requestRevisions = new Map<number, number>();
  let issueLinkSeq = 0;
  let debounceTimer: number | null = null;
  let workerReady = false;

  function currentResult(): MutateResponse | null {
    return lastResultRevision === inputRevision ? lastResult : null;
  }

  function invalidateInputs(clearEditor = true) {
    inputRevision++;
    lastResult = null;
    lastResultRevision = -1;
    hoveredMutantId = null;
    if (selectedMutantId !== null) {
      selectedMutantId = null;
      highlightSelectedMutantCard(false);
    }
    if (clearEditor && editorViewRef) {
      editorViewRef.dispatch({
        effects: setDecorationsEffect.of({
          code,
          mutants: [],
          diagnostics: [],
          selectedMutantId: null,
          hoveredMutantId: null,
          callbacks: widgetCallbacks,
        }),
      });
    }
    if (triageOpen) {
      renderTriageActual();
      void updateIssueLink();
    }
  }

  const matchingPreset = PRESETS.find((p) => p.code.trim() === code.trim());
  presetSelect.value = matchingPreset ? matchingPreset.id : '__custom__';
  triageTitleInput.value = issueTitle;
  triageExpectedInput.value = expectedNote;

  let editorViewRef: EditorView | null = null;

  function selectMutant(id: number | null, opts: { scrollEditor?: boolean; scrollCard?: boolean } = {}) {
    const res = currentResult();
    if (id !== null && !res) return;
    selectedMutantId = id;
    syncEditorDecorations();
    highlightSelectedMutantCard(Boolean(opts.scrollCard));
    if (activeView === 'rewritten') {
      renderRewrittenView(false);
    }
    if (opts.scrollEditor && id !== null && res) {
      const m = res.mutants.find((x) => x.id === id);
      if (m) scrollEditorToLine(m.startLine);
    }
  }

  const widgetCallbacks: WidgetCallbacks = {
    onSelect: (id) => selectMutant(id, { scrollCard: true }),
    onCycle: (spanMutants, currentId) => {
      const idx = spanMutants.findIndex((m) => m.id === currentId);
      const next = spanMutants[(idx + 1) % spanMutants.length];
      if (next) selectMutant(next.id, { scrollCard: true });
    },
    onInspect: (id) => {
      selectMutant(id);
      setView('rewritten', true);
    },
    onClear: () => selectMutant(null),
  };

  function syncCoreOptionInputs() {
    coreOptInputs.backstop.checked = options.backstop;
    coreOptInputs.guards.checked = options.guards;
    coreOptInputs.awaitGuard.checked = options.awaitGuard;
    coreOptInputs.typeInitBrackets.checked = options.typeInitBrackets;
    coreOptInputs.nullable.checked = options.nullable;
    coreOptInputs.numericLiterals.checked = options.numericLiterals;
    coreOptInputs.dataDetail.checked = options.dataDetail;
    ignoreInput.value = options.ignoreMethods.join(', ');

    const checkboxes = gatedListEl.querySelectorAll<HTMLInputElement>('input[type="checkbox"]');
    for (const cb of checkboxes) {
      cb.checked = options.gated.includes(cb.value);
    }

    const flags = formatOptionFlags(options);
    if (flags.length > 0) {
      optionsBadge.textContent = String(flags.length);
      optionsBadge.hidden = false;
    } else {
      optionsBadge.hidden = true;
    }
  }

  function renderGatedOperators(operators: OperatorInfo[]) {
    gatedListEl.innerHTML = '';
    for (const op of operators) {
      const label = document.createElement('label');
      label.className = 'opt-check opt-check--gated';
      label.title = op.description;

      const input = document.createElement('input');
      input.type = 'checkbox';
      input.value = op.name;
      input.checked = options.gated.includes(op.name);
      input.addEventListener('change', () => {
        const set = new Set(options.gated);
        if (input.checked) set.add(op.name);
        else set.delete(op.name);
        options = { ...options, gated: [...set].sort() };
        syncCoreOptionInputs();
        invalidateInputs();
        scheduleMutate(60);
      });

      const body = document.createElement('span');
      body.className = 'opt-check__body';

      const nameEl = document.createElement('code');
      nameEl.className = 'opt-check__flag';
      nameEl.textContent = `--${op.name}`;

      const descEl = document.createElement('span');
      descEl.className = 'opt-check__desc';
      const firstSentence = op.description.split('. ')[0].replace(/^C#:\s*|^F# and C#:\s*/i, '');
      descEl.textContent = firstSentence;

      body.append(nameEl, descEl);
      label.append(input, body);
      gatedListEl.appendChild(label);
    }
  }

  // Initialize CodeMirror 6 editor
  const editorView = new EditorView({
    parent: editorHost,
    state: EditorState.create({
      doc: code,
      extensions: [
        lineNumbers(),
        highlightActiveLineGutter(),
        highlightActiveLine(),
        editorHistory(),
        bracketMatching(),
        indentOnInput(),
        csharpLanguage,
        syntaxHighlighting(mutatoHighlightStyle),
        keymap.of([indentWithTab, ...defaultKeymap, ...historyKeymap]),
        overlayField,
        EditorView.domEventHandlers({
          click(event, view) {
            const target = event.target as HTMLElement | null;
            if (target?.closest('.cm-inline-diff') || target?.closest('.cm-mutant-preview')) {
              return false;
            }
            const res = currentResult();
            if (!res || res.mutants.length === 0) return false;
            if (!view.state.selection.main.empty) return false;

            const pos = view.posAtCoords({ x: event.clientX, y: event.clientY });
            if (pos === null) return false;

            const lineInfo = view.state.doc.lineAt(pos);
            const line = lineInfo.number;
            const col = pos - lineInfo.from + 1;

            const hits = res.mutants
              .filter(
                (m) =>
                  (line > m.startLine || (line === m.startLine && col >= m.startColumn)) &&
                  (line < m.endLine || (line === m.endLine && col <= m.endColumn)),
              )
              .sort(compareInnermost);

            if (hits.length > 0) {
              selectMutant(hits[0].id, { scrollCard: true });
            } else if (selectedMutantId !== null) {
              selectMutant(null);
            }
            return false;
          },
        }),
        EditorView.updateListener.of((update) => {
          if (update.docChanged) {
            code = update.state.doc.toString();
            // overlayField clears itself on tr.docChanged; avoid dispatching synchronously inside an update.
            invalidateInputs(false);
            const match = PRESETS.find((p) => p.code.trim() === code.trim());
            presetSelect.value = match ? match.id : '__custom__';
            scheduleMutate(220);
          }
        }),
      ],
    }),
  });
  editorViewRef = editorView;

  function syncEditorDecorations() {
    const res = currentResult();
    if (!res) return;
    editorView.dispatch({
      effects: setDecorationsEffect.of({
        code,
        mutants: res.mutants,
        diagnostics: res.diagnostics,
        selectedMutantId,
        hoveredMutantId,
        callbacks: widgetCallbacks,
      }),
    });
  }

  function scrollEditorToLine(line: number) {
    const doc = editorView.state.doc;
    const safeLine = Math.max(1, Math.min(line, doc.lines));
    const from = doc.line(safeLine).from;
    editorView.dispatch({
      effects: EditorView.scrollIntoView(from, { y: 'center' }),
    });
  }

  function jumpEditorTo(line: number, col: number, endLine?: number, endCol?: number) {
    const doc = editorView.state.doc;
    const from = clampOffset(doc, line, col);
    const to = endLine && endCol ? Math.max(from, clampOffset(doc, endLine, endCol)) : from;
    editorView.dispatch({
      selection: { anchor: from, head: to },
      effects: EditorView.scrollIntoView(from, { y: 'center' }),
    });
  }

  function setStatus(state: 'loading' | 'busy' | 'ready' | 'error', text: string) {
    statusPill.dataset.state = state;
    statusText.textContent = text;
  }

  function setView(view: 'mutants' | 'rewritten', scrollToSelected = false) {
    activeView = view;
    const isMutants = view === 'mutants';
    tabMutants.setAttribute('aria-selected', String(isMutants));
    tabRewritten.setAttribute('aria-selected', String(!isMutants));
    tabMutants.classList.toggle('seg__btn--active', isMutants);
    tabRewritten.classList.toggle('seg__btn--active', !isMutants);
    paneMutants.hidden = !isMutants;
    paneRewritten.hidden = isMutants;
    rewrittenControls.hidden = isMutants;

    if (!isMutants) {
      renderRewrittenView(scrollToSelected);
    }
  }

  function setTriageOpen(open: boolean) {
    triageOpen = open;
    triagePanel.hidden = !open;
    triageBtn.setAttribute('aria-expanded', String(open));
    triageBtn.classList.toggle('tool-btn--active', open);
    if (open) {
      renderTriageActual();
      void updateIssueLink();
    }
  }

  function renderDiagnosticsTray(diags: DiagnosticItem[]) {
    if (diags.length === 0) {
      diagTray.hidden = true;
      diagTray.innerHTML = '';
      editorMeta.textContent = 'C# · .NET 10';
      return;
    }

    const errors = diags.filter((d) => d.severity === 'error');
    const warnings = diags.filter((d) => d.severity === 'warning');
    const parts: string[] = [];
    if (errors.length > 0) parts.push(`${errors.length} error${errors.length === 1 ? '' : 's'}`);
    if (warnings.length > 0) parts.push(`${warnings.length} warning${warnings.length === 1 ? '' : 's'}`);
    editorMeta.textContent = `C# · ${parts.join(', ')}`;

    diagTray.hidden = false;
    diagTray.innerHTML = '';
    for (const d of diags.slice(0, 12)) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `diag-row diag-row--${d.severity}`;
      btn.innerHTML =
        `<span class="diag-row__badge">${escapeHtml(d.id)}</span>` +
        `<span class="diag-row__loc">L${d.startLine}:${d.startColumn}</span>` +
        `<span class="diag-row__msg">${escapeHtml(d.message)}</span>`;
      btn.addEventListener('click', () => {
        selectMutant(null);
        jumpEditorTo(d.startLine, d.startColumn, d.endLine, d.endColumn);
        editorView.focus();
      });
      diagTray.appendChild(btn);
    }
  }

  function renderNotices(res: MutateResponse) {
    noticesEl.innerHTML = '';

    if (res.hasCompileErrors) {
      const errCount = res.diagnostics.filter((d) => d.severity === 'error').length;
      const box = document.createElement('div');
      box.className = 'pg-notice pg-notice--warn';
      box.innerHTML =
        `<strong>${errCount} compile error${errCount === 1 ? '' : 's'} in snippet.</strong> ` +
        `Mutato uses Roslyn’s semantic model, so fix compile errors for exact type-aware mutants (compile-error backstop is paused).`;
      noticesEl.appendChild(box);
    }

    if (res.recovery.backstopDropped > 0) {
      const firstDiag = res.recovery.losses[0]?.diagnostic ?? '';
      const box = document.createElement('div');
      box.className = 'pg-notice pg-notice--info';
      box.innerHTML =
        `<strong>Backstop dropped ${res.recovery.backstopDropped} uncompilable mutant${res.recovery.backstopDropped === 1 ? '' : 's'}</strong>` +
        (firstDiag ? ` — <code>${escapeHtml(firstDiag)}</code>` : '');
      noticesEl.appendChild(box);
    }

    if (res.recovery.excluded.length > 0) {
      const summary = res.recovery.excluded
        .map((e) => `${e.count} ${e.kind}${e.count === 1 ? '' : 's'} (${e.reason})`)
        .join(', ');
      const box = document.createElement('div');
      box.className = 'pg-notice pg-notice--muted';
      box.innerHTML = `<strong>Excluded on purpose:</strong> ${escapeHtml(summary)}`;
      noticesEl.appendChild(box);
    }
  }

  function renderCategoryFilters(mutants: MutantItem[]) {
    const counts = new Map<string, number>();
    for (const m of mutants) {
      counts.set(m.category, (counts.get(m.category) ?? 0) + 1);
    }
    if (activeCategory !== 'ALL' && !counts.has(activeCategory)) {
      activeCategory = 'ALL';
    }

    filterBar.innerHTML = '';
    if (mutants.length === 0) {
      filterBar.hidden = true;
      return;
    }

    filterBar.hidden = false;
    const entries: Array<[string, string, number]> = [
      ['ALL', 'All', mutants.length],
      ...[...counts.entries()].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0])).map(
        ([cat, count]) => [cat, cat, count] as [string, string, number],
      ),
    ];

    for (const [key, label, count] of entries) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `cat-chip${activeCategory === key ? ' cat-chip--active' : ''}`;
      btn.innerHTML = `<span>${escapeHtml(label)}</span><span class="cat-chip__count">${count}</span>`;
      btn.addEventListener('click', () => {
        activeCategory = key;
        renderCategoryFilters(mutants);
        renderMutantList(mutants);
      });
      filterBar.appendChild(btn);
    }
  }

  function highlightSelectedMutantCard(scrollIntoView = false) {
    const cards = mutantListEl.querySelectorAll<HTMLElement>('.mutant-card');
    for (const card of cards) {
      const id = Number(card.dataset.mutantId);
      const isSelected = id === selectedMutantId;
      card.classList.toggle('mutant-card--selected', isSelected);
      if (isSelected && scrollIntoView) {
        card.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
      }
    }
  }

  function renderMutantList(mutants: MutantItem[]) {
    mutantListEl.innerHTML = '';

    const filtered = activeCategory === 'ALL' ? mutants : mutants.filter((m) => m.category === activeCategory);

    if (filtered.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'pg-empty';
      empty.innerHTML =
        mutants.length === 0
          ? `<p class="pg-empty__title">No mutants injected</p><p class="pg-empty__sub">Try adding an expression, condition, loop, or return value — or turn on opt-in operators in <strong>Options</strong>.</p>`
          : `<p class="pg-empty__title">No mutants in this category</p>`;
      mutantListEl.appendChild(empty);
      return;
    }

    const frag = document.createDocumentFragment();
    for (const m of filtered) {
      const card = document.createElement('article');
      card.className = `mutant-card${selectedMutantId === m.id ? ' mutant-card--selected' : ''}`;
      card.dataset.mutantId = String(m.id);
      card.tabIndex = 0;

      const tagsHtml: string[] = [];
      if (m.staticInit) tagsHtml.push('<span class="m-tag m-tag--cold" title="Reached only from static initializers (routed cold)">static-init</span>');
      if (m.lazyInit) tagsHtml.push('<span class="m-tag m-tag--cold" title="Lazy static field initialization (routed cold)">lazy-init</span>');
      if (m.data) tagsHtml.push('<span class="m-tag m-tag--data" title="Per-element data table mutant">data</span>');
      if (m.idiom) tagsHtml.push(`<span class="m-tag m-tag--idiom">${escapeHtml(m.idiom.split(':')[0])}</span>`);

      const memberLabel = [m.declaringType, m.methodName].filter(Boolean).join('.');

      card.innerHTML =
        `<div class="mutant-card__top">` +
          `<div class="mutant-card__meta">` +
            `<span class="m-id">#${m.id}</span>` +
            `<span class="m-cat">${escapeHtml(m.category)}</span>` +
            `<span class="m-sym">${escapeHtml(m.symbol)}</span>` +
            `<span class="m-loc">L${m.startLine}:${m.startColumn}</span>` +
            (memberLabel ? `<span class="m-member" title="${escapeHtml(memberLabel)}">${escapeHtml(memberLabel)}</span>` : '') +
            tagsHtml.join('') +
          `</div>` +
          `<button type="button" class="m-inspect-btn" title="View mutant #${m.id} in the rewritten C#">Inspect C# →</button>` +
        `</div>` +
        `<div class="mutant-card__diff">${renderMutantDiffHtml(code, m)}</div>`;

      card.addEventListener('mouseenter', () => {
        hoveredMutantId = m.id;
        syncEditorDecorations();
      });
      card.addEventListener('mouseleave', () => {
        if (hoveredMutantId === m.id) {
          hoveredMutantId = null;
          syncEditorDecorations();
        }
      });
      card.addEventListener('click', (e) => {
        if ((e.target as HTMLElement).closest('.m-inspect-btn')) return;
        const nextId = selectedMutantId === m.id ? null : m.id;
        selectMutant(nextId, { scrollEditor: nextId !== null });
      });
      card.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' || e.key === ' ') {
          e.preventDefault();
          const nextId = selectedMutantId === m.id ? null : m.id;
          selectMutant(nextId, { scrollEditor: nextId !== null });
        }
      });

      const inspectBtn = card.querySelector('.m-inspect-btn') as HTMLButtonElement;
      inspectBtn.addEventListener('click', () => {
        selectMutant(m.id);
        setView('rewritten', true);
      });

      frag.appendChild(card);
    }

    mutantListEl.appendChild(frag);
  }

  function renderRewrittenView(scrollToSelected = false) {
    const res = currentResult();
    if (!res) return;

    const selected = selectedMutantId !== null ? res.mutants.find((m) => m.id === selectedMutantId) ?? null : null;
    if (selected) {
      rewrittenBanner.hidden = false;
      rewrittenBanner.innerHTML =
        `<span>Highlighting <strong>#${selected.id}</strong> (${escapeHtml(selected.category)}: <code>${escapeHtml(selected.symbol)}</code>)</span>` +
        `<button type="button" class="pg-link-btn" id="pg-clear-sel">Clear highlight</button>`;
      const clearBtn = document.getElementById('pg-clear-sel');
      clearBtn?.addEventListener('click', () => selectMutant(null));
    } else {
      rewrittenBanner.hidden = true;
      rewrittenBanner.innerHTML = '';
    }

    const fullText = formatReadableRewritten(res.rewrittenCode, code, aliasMutantContext);
    rewrittenCodeEl.innerHTML = renderRewrittenCSharpHtml(fullText, selectedMutantId);

    if (scrollToSelected && selectedMutantId !== null) {
      const target = rewrittenCodeEl.querySelector<HTMLElement>('[data-selected-mutant="true"]');
      target?.scrollIntoView({ block: 'center', behavior: 'smooth' });
    }
  }

  function renderTriageActual() {
    const res = currentResult();
    if (!res) {
      triageActualEl.innerHTML = `<p class="triage-muted">${workerReady ? 'Updating mutation result…' : 'Waiting for Mutato WASM…'}</p>`;
      return;
    }

    const flags = formatOptionFlags(options);
    const errors = res.diagnostics.filter((d) => d.severity === 'error');
    const mutants = res.mutants;

    const headerParts = [
      `<strong>${mutants.length} mutant${mutants.length === 1 ? '' : 's'}</strong>`,
      `Mutato ${escapeHtml(res.mutatoVersion)}`,
      flags.length > 0 ? `flags: <code>${escapeHtml(flags.join(' '))}</code>` : 'default options',
    ];
    if (res.recovery.backstopDropped > 0) {
      headerParts.push(`${res.recovery.backstopDropped} dropped by backstop`);
    }
    if (errors.length > 0) {
      headerParts.push(`${errors.length} compile error${errors.length === 1 ? '' : 's'}`);
    }

    let listHtml = '';
    if (mutants.length === 0) {
      listHtml = '<p class="triage-muted">No mutants were injected.</p>';
    } else {
      const items = mutants
        .slice(0, 30)
        .map((m) => {
          const rep = m.replacement === '' ? '<em>removed</em>' : `<code>${escapeHtml(m.replacement)}</code>`;
          return `<li><span class="triage-id">#${m.id}</span> <span class="triage-loc">L${m.startLine}</span> <span class="triage-cat">${escapeHtml(m.category)}</span> <code>${escapeHtml(m.symbol)}</code> → ${rep}</li>`;
        })
        .join('');
      const more = mutants.length > 30 ? `<li class="triage-muted">…and ${mutants.length - 30} more</li>` : '';
      listHtml = `<ul class="triage-list">${items}${more}</ul>`;
    }

    triageActualEl.innerHTML = `<div class="triage-summary">${headerParts.join(' · ')}</div>${listHtml}`;
  }

  function captureSnapshot() {
    return {
      code,
      options: normalizeOptions(options),
      view: activeView,
      expected: expectedNote,
      title: issueTitle,
      selectedMutantId,
      result: currentResult(),
    };
  }

  async function buildShareUrl(snapshot = captureSnapshot()): Promise<string> {
    const hash = await encodePlaygroundHash({
      code: snapshot.code,
      options: snapshot.options,
      view: snapshot.view,
      expected: snapshot.expected,
      title: snapshot.title,
      selectedMutantId: snapshot.selectedMutantId,
    });
    return `${window.location.origin}${window.location.pathname}${hash}`;
  }

  async function updateIssueLink() {
    const seq = ++issueLinkSeq;
    const snapshot = captureSnapshot();
    const shareUrl = await buildShareUrl(snapshot);
    if (seq !== issueLinkSeq) return;
    triageIssueBtn.href = buildGitHubIssueUrl({
      shareUrl,
      title: snapshot.title,
      expected: snapshot.expected,
      code: snapshot.code,
      options: snapshot.options,
      result: snapshot.result,
    });
  }

  function flashButton(btn: HTMLButtonElement, label: string) {
    const orig = btn.dataset.origLabel ?? btn.textContent ?? '';
    btn.dataset.origLabel = orig;
    btn.textContent = label;
    window.setTimeout(() => {
      btn.textContent = orig;
    }, 1600);
  }

  async function copyShareLink(btn: HTMLButtonElement) {
    const url = await buildShareUrl(captureSnapshot());
    window.history.replaceState(null, '', url);
    try {
      await navigator.clipboard.writeText(url);
      flashButton(btn, 'Copied link!');
    } catch {
      window.prompt('Copy playground link:', url);
    }
  }

  // Dedicated module Web Worker for .NET 10 WASM
  const worker = new Worker('/playground-wasm/worker.js', { type: 'module' });

  worker.addEventListener('message', (event) => {
    const msg = event.data;
    if (!msg || typeof msg !== 'object') return;

    if (msg.type === 'status') {
      setStatus('loading', msg.message);
      return;
    }

    if (msg.type === 'ready') {
      workerReady = true;
      wasmInfo = msg.info as PlaygroundInfo;
      renderGatedOperators(wasmInfo.gatedOperators);
      syncCoreOptionInputs();
      runMutateNow();
      return;
    }

    if (msg.type === 'result') {
      const rev = requestRevisions.get(msg.id);
      requestRevisions.delete(msg.id);
      if (msg.id < latestCompletedSeq || rev !== inputRevision) return;
      latestCompletedSeq = msg.id;
      const res = msg.result as MutateResponse;
      lastResult = res;
      lastResultRevision = rev;

      if (selectedMutantId !== null && !res.mutants.some((m) => m.id === selectedMutantId)) {
        selectedMutantId = null;
      }

      tabMutantsCount.textContent = String(res.mutants.length);
      setStatus(
        'ready',
        `Mutato ${res.mutatoVersion} · ${res.mutants.length} mutant${res.mutants.length === 1 ? '' : 's'} in ${res.elapsedMs} ms`,
      );

      syncEditorDecorations();
      renderDiagnosticsTray(res.diagnostics);
      renderNotices(res);
      renderCategoryFilters(res.mutants);
      renderMutantList(res.mutants);
      if (activeView === 'rewritten') {
        renderRewrittenView(false);
      }
      if (triageOpen) {
        renderTriageActual();
        void updateIssueLink();
      }
      return;
    }

    if (msg.type === 'error') {
      if (typeof msg.id === 'number') {
        const rev = requestRevisions.get(msg.id);
        requestRevisions.delete(msg.id);
        if (rev !== undefined && rev !== inputRevision) return;
      }
      setStatus('error', `WASM error: ${msg.message}`);
    }
  });

  worker.addEventListener('error', (err) => {
    setStatus('error', `Worker failed: ${err.message || 'could not start WASM runtime'}`);
  });

  function runMutateNow() {
    if (!workerReady) return;
    const id = ++requestSeq;
    requestRevisions.set(id, inputRevision);
    setStatus('busy', 'Mutating…');
    worker.postMessage({
      type: 'mutate',
      id,
      payload: {
        code,
        gated: options.gated,
        numericLiterals: options.numericLiterals,
        dataDetail: options.dataDetail,
        guards: options.guards,
        awaitGuard: options.awaitGuard,
        typeInitBrackets: options.typeInitBrackets,
        backstop: options.backstop,
        nullable: options.nullable,
        ignoreMethods: options.ignoreMethods,
      },
    });
  }

  function scheduleMutate(delayMs: number) {
    if (debounceTimer !== null) window.clearTimeout(debounceTimer);
    debounceTimer = window.setTimeout(() => {
      debounceTimer = null;
      runMutateNow();
    }, delayMs);
  }

  // Escape clears the active mutant preview cleanly
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && selectedMutantId !== null) {
      selectMutant(null);
    }
  });

  // Event wiring
  presetSelect.addEventListener('change', () => {
    const preset = PRESETS.find((p) => p.id === presetSelect.value);
    if (!preset) return;
    selectedMutantId = null;
    activeCategory = 'ALL';
    editorView.dispatch({
      changes: { from: 0, to: editorView.state.doc.length, insert: preset.code },
    });
  });

  optionsBtn.addEventListener('click', () => {
    const nextOpen = optionsDrawer.hidden;
    optionsDrawer.hidden = !nextOpen;
    optionsBtn.setAttribute('aria-expanded', String(nextOpen));
    optionsBtn.classList.toggle('tool-btn--active', nextOpen);
  });

  for (const [key, input] of Object.entries(coreOptInputs)) {
    input.addEventListener('change', () => {
      options = { ...options, [key]: input.checked };
      syncCoreOptionInputs();
      invalidateInputs();
      scheduleMutate(60);
    });
  }

  ignoreInput.addEventListener('input', () => {
    const list = ignoreInput.value
      .split(',')
      .map((s) => s.trim())
      .filter(Boolean);
    options = { ...options, ignoreMethods: list };
    syncCoreOptionInputs();
    invalidateInputs();
    scheduleMutate(250);
  });

  resetOptionsBtn.addEventListener('click', () => {
    options = normalizeOptions(DEFAULT_OPTIONS);
    syncCoreOptionInputs();
    invalidateInputs();
    scheduleMutate(60);
  });

  triageBtn.addEventListener('click', () => setTriageOpen(!triageOpen));
  triageCloseBtn.addEventListener('click', () => setTriageOpen(false));

  triageTitleInput.addEventListener('input', () => {
    issueTitle = triageTitleInput.value;
    void updateIssueLink();
  });

  triageExpectedInput.addEventListener('input', () => {
    expectedNote = triageExpectedInput.value;
    void updateIssueLink();
  });

  shareBtn.addEventListener('click', () => void copyShareLink(shareBtn));
  triageCopyLinkBtn.addEventListener('click', () => void copyShareLink(triageCopyLinkBtn));

  triageCopyMdBtn.addEventListener('click', async () => {
    const snapshot = captureSnapshot();
    const shareUrl = await buildShareUrl(snapshot);
    const md = formatTriageMarkdown({
      shareUrl,
      title: snapshot.title,
      expected: snapshot.expected,
      code: snapshot.code,
      options: snapshot.options,
      result: snapshot.result,
    });
    try {
      await navigator.clipboard.writeText(md);
      flashButton(triageCopyMdBtn, 'Copied Markdown!');
    } catch {
      window.prompt('Copy triage Markdown:', md);
    }
  });

  copyCodeBtn.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(code);
      flashButton(copyCodeBtn, 'Copied!');
    } catch {
      // ignore clipboard errors
    }
  });

  copyRewrittenBtn.addEventListener('click', async () => {
    const res = currentResult();
    if (!res) return;
    const text = formatReadableRewritten(res.rewrittenCode, code, aliasMutantContext);
    try {
      await navigator.clipboard.writeText(text);
      flashButton(copyRewrittenBtn, 'Copied C#!');
    } catch {
      // ignore clipboard errors
    }
  });

  aliasContextCheck.addEventListener('change', () => {
    aliasMutantContext = aliasContextCheck.checked;
    renderRewrittenView(false);
  });

  tabMutants.addEventListener('click', () => setView('mutants'));
  tabRewritten.addEventListener('click', () => setView('rewritten'));

  // Apply initial view & triage panel state
  syncCoreOptionInputs();
  setView(activeView, false);
  setTriageOpen(triageOpen);

  // Boot the .NET WASM runtime inside the worker
  setStatus('loading', 'Loading .NET WASM runtime…');
  worker.postMessage({ type: 'init' });
}

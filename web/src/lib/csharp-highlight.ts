// Lightweight C# tokenizer for both CodeMirror 6 (StreamLanguage) and the Rewritten C# HTML viewer.
// Keeps bundle size minimal while accurately highlighting C# 13 syntax, raw/verbatim strings,
// preprocessor directives, and Mutato's injected MutantContext schemata markers.

import { StreamLanguage } from '@codemirror/language';

const KEYWORDS = new Set([
  'abstract', 'as', 'async', 'await', 'base', 'bool', 'break', 'byte', 'case', 'catch', 'char',
  'checked', 'class', 'const', 'continue', 'decimal', 'default', 'delegate', 'do', 'double',
  'else', 'enum', 'event', 'explicit', 'extern', 'finally', 'fixed', 'float', 'for', 'foreach',
  'get', 'global', 'goto', 'if', 'implicit', 'in', 'init', 'int', 'interface', 'internal', 'is',
  'lock', 'long', 'namespace', 'new', 'nint', 'not', 'nuint', 'object', 'operator', 'or', 'out',
  'override', 'params', 'partial', 'private', 'protected', 'public', 'readonly', 'record', 'ref',
  'required', 'return', 'sbyte', 'scoped', 'sealed', 'set', 'short', 'sizeof', 'stackalloc',
  'static', 'string', 'struct', 'switch', 'this', 'throw', 'try', 'typeof', 'uint', 'ulong',
  'unchecked', 'unsafe', 'ushort', 'using', 'var', 'virtual', 'void', 'volatile', 'when',
  'where', 'while', 'with', 'yield', 'and', 'file',
]);

const ATOMS = new Set(['true', 'false', 'null']);

interface CsState {
  inBlockComment: boolean;
  inVerbatimString: boolean;
}

export const csharpLanguage = StreamLanguage.define<CsState>({
  startState: () => ({ inBlockComment: false, inVerbatimString: false }),
  token(stream, state) {
    if (state.inBlockComment) {
      if (stream.match(/.*?\*\//)) {
        state.inBlockComment = false;
      } else {
        stream.skipToEnd();
      }
      return 'comment';
    }

    if (state.inVerbatimString) {
      while (!stream.eol()) {
        if (stream.match('""')) continue;
        if (stream.next() === '"') {
          state.inVerbatimString = false;
          break;
        }
      }
      return 'string';
    }

    if (stream.eatSpace()) return null;

    if (stream.sol() && stream.match(/#\s*[a-zA-Z]+.*/)) {
      return 'meta';
    }

    if (stream.match('//')) {
      stream.skipToEnd();
      return 'comment';
    }

    if (stream.match('/*')) {
      if (!stream.match(/.*?\*\//)) {
        state.inBlockComment = true;
        stream.skipToEnd();
      }
      return 'comment';
    }

    // Verbatim or interpolated verbatim strings (@"...", $@"...", @$"...")
    if (stream.match(/(?:\$@|@\$|@)"/)) {
      while (!stream.eol()) {
        if (stream.match('""')) continue;
        if (stream.next() === '"') return 'string';
      }
      state.inVerbatimString = true;
      return 'string';
    }

    // Regular or interpolated strings
    if (stream.match(/\$?"/)) {
      let escaped = false;
      while (!stream.eol()) {
        const ch = stream.next();
        if (escaped) {
          escaped = false;
        } else if (ch === '\\') {
          escaped = true;
        } else if (ch === '"') {
          break;
        }
      }
      return 'string';
    }

    // Char literal
    if (stream.match(/'(?:\\.|[^'\\])'/)) {
      return 'string';
    }

    // Numbers (hex, binary, decimal with underscores & suffixes)
    if (stream.match(/0[xX][0-9a-fA-F_]+[uUlL]*/)) return 'number';
    if (stream.match(/0[bB][01_]+[uUlL]*/)) return 'number';
    if (stream.match(/\d[\d_]*(?:\.[\d_]+)?(?:[eE][+-]?[\d_]+)?[fFdDmMuUlL]*/)) return 'number';

    // Identifiers / keywords / PascalCase types
    if (stream.match(/@?[a-zA-Z_][a-zA-Z0-9_]*/)) {
      const word = stream.current();
      if (word.startsWith('@')) return 'variableName';
      if (ATOMS.has(word)) return 'atom';
      if (KEYWORDS.has(word)) return 'keyword';
      if (word === 'MutantContext') return 'special';
      if (/^[A-Z]/.test(word)) return 'typeName';
      return 'variableName';
    }

    if (stream.match(/=>|\?\?=?|&&|\|\||==|!=|<=|>=|\+\+|--|<<|>>|[+\-*/%&|^!~<>?:=]/)) {
      return 'operator';
    }

    stream.next();
    return null;
  },
});

function escapeHtml(s: string): string {
  return s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

const TOKEN_RE =
  /(\/\/[^\n]*|\/\*[\s\S]*?\*\/|(?:\$@|@\$|@)"(?:""|[^"])*"|\$?"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])'|^\s*#\s*[a-zA-Z]+[^\n]*|\b0[xX][0-9a-fA-F_]+[uUlL]*\b|\b0[bB][01_]+[uUlL]*\b|\b\d[\d_]*(?:\.[\d_]+)?(?:[eE][+-]?[\d_]+)?[fFdDmMuUlL]*\b|\b[a-zA-Z_][a-zA-Z0-9_]*\b)/gm;

/**
 * Renders C# source code as syntax-highlighted line rows with line numbers, highlighting
 * Mutato's schemata calls (`MutantContext.IsActive(...)`, `Guard(...)`) and emphasizing
 * lines that switch the currently selected mutant ID.
 */
export function renderRewrittenCSharpHtml(code: string, selectedMutantId: number | null): string {
  const lines = code.replace(/\r\n/g, '\n').split('\n');
  // Regex matching IsActive(id), ActiveId == id, case id:
  const activeRe =
    selectedMutantId !== null
      ? new RegExp(
          `(?:IsActive\\(\\s*${selectedMutantId}\\s*\\)|ActiveId\\s*==\\s*${selectedMutantId}\\b|\\bcase\\s+${selectedMutantId}\\s*:)`,
        )
      : null;

  const out: string[] = [];
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    const lineNo = i + 1;
    const isMutatoLine =
      line.includes('MutantContext.') ||
      line.includes('__mutato') ||
      line.includes('Mutato.Runtime');
    const isSelected = activeRe ? activeRe.test(line) : false;

    const cls = [
      'cs-line',
      isMutatoLine ? 'cs-line--mutato' : '',
      isSelected ? 'cs-line--selected' : '',
    ]
      .filter(Boolean)
      .join(' ');

    const highlighted = highlightLine(line, selectedMutantId);
    out.push(
      `<div class="${cls}" data-line="${lineNo}"${isSelected ? ' data-selected-mutant="true"' : ''}>` +
        `<span class="cs-ln" aria-hidden="true">${lineNo}</span>` +
        `<span class="cs-code">${highlighted || ' '}</span>` +
      `</div>`,
    );
  }
  return out.join('');
}

function highlightLine(line: string, selectedMutantId: number | null): string {
  let result = '';
  let lastIndex = 0;
  TOKEN_RE.lastIndex = 0;

  for (const match of line.matchAll(TOKEN_RE)) {
    const idx = match.index ?? 0;
    if (idx > lastIndex) {
      result += escapeHtml(line.slice(lastIndex, idx));
    }
    const tok = match[0];
    const esc = escapeHtml(tok);

    if (tok.startsWith('//') || tok.startsWith('/*')) {
      result += `<span class="tok-com">${esc}</span>`;
    } else if (tok.startsWith('"') || tok.startsWith('$"') || tok.startsWith('@"') || tok.startsWith('$@"') || tok.startsWith('@$"') || tok.startsWith("'")) {
      result += `<span class="tok-str">${esc}</span>`;
    } else if (/^\s*#/.test(tok)) {
      result += `<span class="tok-meta">${esc}</span>`;
    } else if (/^\d/.test(tok)) {
      const isSelectedNum = selectedMutantId !== null && tok === String(selectedMutantId);
      result += `<span class="${isSelectedNum ? 'tok-num tok-num--hit' : 'tok-num'}">${esc}</span>`;
    } else if (ATOMS.has(tok)) {
      result += `<span class="tok-atom">${esc}</span>`;
    } else if (KEYWORDS.has(tok)) {
      result += `<span class="tok-kw">${esc}</span>`;
    } else if (tok === 'MutantContext' || tok === 'IsActive' || tok === 'Guard' || tok === 'AwaitGuard' || tok === 'ActiveId') {
      result += `<span class="tok-mutato">${esc}</span>`;
    } else if (/^[A-Z]/.test(tok)) {
      result += `<span class="tok-type">${esc}</span>`;
    } else {
      result += esc;
    }

    lastIndex = idx + tok.length;
  }

  if (lastIndex < line.length) {
    result += escapeHtml(line.slice(lastIndex));
  }
  return result;
}

import { createHighlighterCore } from '@shikijs/core';
export { getTokenStyleObject, stringifyTokenStyle, createCssVariablesTheme, codeToHtml } from '@shikijs/core';
export { createJavaScriptRegexEngine } from '@shikijs/engine-javascript';
export const bundledLanguages = { csharp: () => import('@shikijs/langs/csharp') };
export function createOnigurumaEngine() { throw new Error('wasm engine not bundled'); }
export function createHighlighter({ engine }) { return createHighlighterCore({ themes: [], langs: [], engine }); }

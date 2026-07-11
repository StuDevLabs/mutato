// Alias shim: csharp-only "shiki" for single-file bundling of @pierre/diffs.
export { createHighlighter } from 'shiki/core';
export { createJavaScriptRegexEngine } from 'shiki/engine/javascript';
export { getTokenStyleObject, stringifyTokenStyle, createCssVariablesTheme } from 'shiki/core';
export const bundledLanguages = { csharp: () => import('@shikijs/langs/csharp') };
export function createOnigurumaEngine() { throw new Error('wasm engine not bundled'); }
export async function codeToHtml() { throw new Error('not used'); }

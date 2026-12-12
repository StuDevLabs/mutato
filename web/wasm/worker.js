// Dedicated module Web Worker that hosts the .NET 10 WASM runtime and Roslyn + Mutato rewriter
// off the main UI thread so compiling and rewriting snippets never stalls typing or scrolling.

import { dotnet } from './_framework/dotnet.js';

let exportsPromise = null;
let cachedInfo = null;

async function init() {
  if (exportsPromise) return exportsPromise;

  exportsPromise = (async () => {
    self.postMessage({ type: 'status', phase: 'runtime', message: 'Loading .NET WASM runtime…' });

    const [{ getAssemblyExports, getConfig }, refsResp] = await Promise.all([
      dotnet
        .withDiagnosticTracing(false)
        .create(),
      fetch('./bcl-refs.zip'),
    ]);

    if (!refsResp.ok) {
      throw new Error(`Failed to fetch .NET reference assemblies (HTTP ${refsResp.status})`);
    }

    self.postMessage({ type: 'status', phase: 'refs', message: 'Loading .NET 10 reference assemblies…' });

    const [refsBuf, assemblyExports] = await Promise.all([
      refsResp.arrayBuffer(),
      getAssemblyExports(getConfig().mainAssemblyName),
    ]);

    const playground = assemblyExports.Mutato.Playground.Wasm.PlaygroundExports;
    playground.LoadReferences(new Uint8Array(refsBuf));
    cachedInfo = JSON.parse(playground.GetInfo());

    self.postMessage({ type: 'ready', info: cachedInfo });
    return playground;
  })();

  try {
    return await exportsPromise;
  } catch (err) {
    exportsPromise = null;
    throw err;
  }
}

self.addEventListener('message', async (event) => {
  const msg = event.data;
  if (!msg || typeof msg !== 'object') return;

  if (msg.type === 'init') {
    try {
      await init();
    } catch (err) {
      self.postMessage({
        type: 'error',
        id: msg.id ?? null,
        message: err instanceof Error ? err.message : String(err),
      });
    }
    return;
  }

  if (msg.type === 'mutate') {
    try {
      const playground = await init();
      const raw = playground.Mutate(JSON.stringify(msg.payload));
      const result = JSON.parse(raw);
      self.postMessage({ type: 'result', id: msg.id, result });
    } catch (err) {
      self.postMessage({
        type: 'error',
        id: msg.id,
        message: err instanceof Error ? err.message : String(err),
      });
    }
  }
});

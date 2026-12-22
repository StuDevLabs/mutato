// Renders one view of the mascot playground to a PNG: the picture its "Copy picture" button makes.
// Needs the site running (`npm run dev`).
//
//   npm run mascot-shot -- '<playground link, or just its #hash>' [--out mascot.png] [--size 760]
//                          [--base http://localhost:4321] [--notes]
//
// The link may come from anywhere (the deployed site, another machine): only its hash is used, on
// the site at --base, so it shows the mascot as it is there. --notes prints the notes too.
// CHROME=/path/to/chrome picks the browser.

import { spawn } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { findChrome } from './find-chrome.mjs';

const { values, positionals } = parseArgs({
  allowPositionals: true,
  options: {
    out: { type: 'string', default: 'mascot.png' },
    size: { type: 'string', default: '760' },
    base: { type: 'string', default: 'http://localhost:4321' },
    notes: { type: 'boolean', default: false },
  },
});
const [link] = positionals;
const size = Number(values.size);
if (positionals.length !== 1 || !link.includes('#') || !(size > 0)) {
  console.error("usage: npm run mascot-shot -- '<playground link>' [--out file.png] [--size px] [--base url] [--notes]");
  process.exit(2);
}
const url = new URL('/mascot-playground/', values.base);
url.hash = link.slice(link.indexOf('#'));

const profile = mkdtempSync(join(tmpdir(), 'mascot-shot-'));
const chrome = spawn(
  findChrome(),
  [
    '--headless=new',
    '--remote-debugging-port=0',
    `--user-data-dir=${profile}`,
    '--no-first-run',
    '--enable-unsafe-swiftshader',
    'about:blank',
  ],
  // A desktop session bus can stall headless Chrome on its keyring.
  { stdio: ['ignore', 'ignore', 'pipe'], env: { ...process.env, DBUS_SESSION_BUS_ADDRESS: 'disabled:' } },
);

try {
  const debuggerUrl = await new Promise((done, fail) => {
    let said = '';
    chrome.stderr.on('data', (chunk) => {
      said += chunk;
      const found = /DevTools listening on (ws:\S+)/.exec(said);
      if (found) done(found[1]);
    });
    chrome.on('error', fail);
    chrome.on('exit', () => fail(new Error(`Chrome quit before it was ready:\n${said}`)));
  });
  const page = await openPage(debuggerUrl);
  // Room for the stage at `size` beside the controls, and under the nav.
  await page.send('Emulation.setDeviceMetricsOverride', { width: size + 600, height: size + 400, deviceScaleFactor: 2, mobile: false });
  await page.send('Page.enable');
  await page.send('Runtime.enable');
  const { errorText } = await page.send('Page.navigate', { url: url.href });
  if (errorText) throw new Error(`${url.origin} didn't answer (${errorText}). Is \`npm run dev\` running?`);
  await page.evaluate(`new Promise((done, fail) => {
    const giveUp = performance.now() + 30000;
    (function check() {
      if (window.mascotPlayground) done();
      else if (performance.now() > giveUp) fail(new Error('the playground never got ready: ' + document.title + ' / ' + document.querySelector('[data-mp=message]')?.textContent));
      else setTimeout(check, 50);
    })();
  })`);
  await page.evaluate(`new Promise((done) => {
    document.querySelector('[data-mp=stage]').style.setProperty('--size', '${size}px');
    requestAnimationFrame(() => requestAnimationFrame(done));
  })`);
  const picture = await page.evaluate('mascotPlayground.picture()');
  writeFileSync(values.out, Buffer.from(picture.split(',')[1], 'base64'));
  console.log(resolve(values.out));
  if (values.notes) console.log(await page.evaluate('mascotPlayground.notes()'));
  page.close();
} finally {
  const gone = new Promise((done) => (chrome.exitCode === null ? chrome.once('exit', done) : done()));
  chrome.kill();
  await gone;
  rmSync(profile, { recursive: true, force: true, maxRetries: 5 });
}

/** A new tab, driven over the DevTools protocol. */
async function openPage(debuggerUrl) {
  const socket = new WebSocket(debuggerUrl);
  await new Promise((done, fail) => {
    socket.onopen = done;
    socket.onerror = () => fail(new Error("couldn't connect to Chrome"));
  });
  const waiting = new Map();
  let id = 0;
  socket.onmessage = ({ data }) => {
    const { id: answered, result, error, method, params } = JSON.parse(data);
    if (method === 'Runtime.exceptionThrown') console.error(params.exceptionDetails.exception?.description);
    if (method === 'Runtime.consoleAPICalled' && params.type === 'error') console.error(...params.args.map((a) => a.description ?? a.value));
    if (!answered) return;
    const call = waiting.get(answered);
    waiting.delete(answered);
    if (error) call?.fail(new Error(error.message));
    else call?.done(result);
  };
  const call = (method, params, sessionId) =>
    new Promise((done, fail) => {
      waiting.set(++id, { done, fail });
      socket.send(JSON.stringify({ id, method, params, sessionId }));
    });
  const { targetId } = await call('Target.createTarget', { url: 'about:blank' });
  const { sessionId } = await call('Target.attachToTarget', { targetId, flatten: true });
  const send = (method, params) => call(method, params, sessionId);
  return {
    send,
    async evaluate(expression) {
      const { result, exceptionDetails } = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
      if (exceptionDetails) throw new Error(exceptionDetails.exception?.description ?? exceptionDetails.text);
      return result.value;
    },
    close: () => socket.close(),
  };
}
